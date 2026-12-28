using Aiursoft.FMC.Configuration;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.FileStorage;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Sqlite;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.FMC.Tests;

internal sealed class SqliteFinanceTestHarness : IAsyncDisposable
{
    public SqliteConnection Connection { get; }
    public SqliteContext Db { get; }
    public ChartOfAccountsSeeder CoaSeeder { get; }
    public GlobalSettingsService GlobalSettings { get; }
    public StorageService Storage { get; }
    public VoucherService Vouchers { get; }
    public TrialBalanceService TrialBalance { get; }
    public User MakerUser { get; private set; } = null!;
    public User CheckerUser { get; private set; } = null!;
    private readonly string _storageDir;
    private readonly MemoryCache _memoryCache;

    private SqliteFinanceTestHarness(SqliteConnection connection, SqliteContext db, string storageDir)
    {
        Connection = connection;
        Db = db;
        _storageDir = storageDir;
        _memoryCache = new MemoryCache(new MemoryCacheOptions());
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Path"] = storageDir
            })
            .Build();
        var rootProvider = new StorageRootPathProvider(config);
        var folders = new FeatureFoldersProvider(rootProvider);
        var lockProvider = new FileLockProvider(_memoryCache);
        var dataProtection = new EphemeralDataProtectionProvider();

        Storage = new StorageService(folders, lockProvider, dataProtection, config);
        GlobalSettings = new GlobalSettingsService(
            db,
            config,
            Storage,
            _memoryCache,
            dataProtection,
            NullLogger<GlobalSettingsService>.Instance);
        CoaSeeder = new ChartOfAccountsSeeder(db);
        Vouchers = new VoucherService(db, CoaSeeder, GlobalSettings, Storage);
        TrialBalance = new TrialBalanceService(db);
    }

    public static async Task<SqliteFinanceTestHarness> CreateAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite(connection)
            .Options;
        var db = new SqliteContext(options);
        await db.Database.EnsureCreatedAsync();

        var storageDir = Directory.CreateTempSubdirectory("FmcFinanceTests-").FullName;
        var harness = new SqliteFinanceTestHarness(connection, db, storageDir);
        await harness.GlobalSettings.SeedSettingsAsync();
        await harness.CoaSeeder.SeedAsync();

        harness.MakerUser = new User
        {
            Id = "user-pm-jimmy",
            UserName = "jimmy",
            NormalizedUserName = "JIMMY",
            Email = "jimmy@aiursoft.com",
            NormalizedEmail = "JIMMY@AIURSOFT.COM",
            DisplayName = "Jimmy PM"
        };
        harness.CheckerUser = new User
        {
            Id = "user-accountant",
            UserName = "accountant",
            NormalizedUserName = "ACCOUNTANT",
            Email = "accountant@aiursoft.com",
            NormalizedEmail = "ACCOUNTANT@AIURSOFT.COM",
            DisplayName = "Chief Accountant"
        };
        db.Users.AddRange(harness.MakerUser, harness.CheckerUser);
        await db.SaveChangesAsync();
        return harness;
    }

    public async Task SeedOpeningBankBalanceAsync(decimal amount, DateOnly date)
    {
        var accounts = await CoaSeeder.GetByCodesAsync([StandardAccountCodes.Bank, StandardAccountCodes.PaidInCapital]);
        var draft = await Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                date,
                "Opening capital injection",
                VoucherSourceType.Manual,
                [
                    new(accounts[StandardAccountCodes.Bank].Id, EntryDirection.Debit, amount),
                    new(accounts[StandardAccountCodes.PaidInCapital].Id, EntryDirection.Credit, amount)
                ]),
            CheckerUser.Id);
        await Vouchers.PostVoucherAsync(draft.Voucher.Id, CheckerUser.Id);
    }

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        await Connection.DisposeAsync();
        _memoryCache.Dispose();
        if (Directory.Exists(_storageDir))
        {
            Directory.Delete(_storageDir, recursive: true);
        }
    }
}

[TestClass]
public class VoucherServiceTests
{
    [TestMethod]
    public async Task Invariant1_BlocksUnbalancedSingleLineAndNonPositivePosting()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        var accounts = await h.CoaSeeder.GetByCodesAsync([StandardAccountCodes.Bank, StandardAccountCodes.PrimaryOperatingRevenue]);

        // Zero or negative entry rejected immediately on draft creation
        var nonPosEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.CreateDraftAsync(
                new CreateVoucherDraftRequest(
                    new DateOnly(2026, 12, 10),
                    "Invalid zero line",
                    VoucherSourceType.Manual,
                    [new(accounts[StandardAccountCodes.Bank].Id, EntryDirection.Debit, 0m)]),
                h.MakerUser.Id));
        Assert.AreEqual("NonPositiveEntryAmount", nonPosEx.Code);

        // Unbalanced draft cannot be posted
        var unbalanced = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 10),
                "Unbalanced draft",
                VoucherSourceType.Manual,
                [
                    new(accounts[StandardAccountCodes.Bank].Id, EntryDirection.Debit, 1000m),
                    new(accounts[StandardAccountCodes.PrimaryOperatingRevenue].Id, EntryDirection.Credit, 900m)
                ]),
            h.MakerUser.Id);

        var postEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.PostVoucherAsync(unbalanced.Voucher.Id, h.CheckerUser.Id));
        Assert.AreEqual("UnbalancedVoucher", postEx.Code);

        // Single-line draft cannot be posted
        var singleLine = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 10),
                "Single line",
                VoucherSourceType.Manual,
                [new(accounts[StandardAccountCodes.Bank].Id, EntryDirection.Debit, 500m)]),
            h.MakerUser.Id);

        var singleEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.PostVoucherAsync(singleLine.Voucher.Id, h.CheckerUser.Id));
        Assert.AreEqual("InsufficientEntries", singleEx.Code);
    }

    [TestMethod]
    public async Task Invariant2_PostedVoucherIsImmutableAndReversalNetsBalancesToZero()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        var draft = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.ProjectRevenueRecognition,
                new DateOnly(2026, 12, 5),
                12000m,
                "Milestone 1 revenue",
                Counterparty: "Acme Corp",
                InvoiceNo: "INV-2026-001"),
            h.MakerUser.Id);
        var posted = await h.Vouchers.PostVoucherAsync(draft.Voucher.Id, h.CheckerUser.Id);

        // Editing or deleting posted voucher is strictly blocked
        var editEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.UpdateDraftAsync(posted.Id,
                new UpdateVoucherDraftRequest(posted.VoucherDate, "Tampered",
                    posted.Entries.Select(e => new VoucherEntryDraftInput(e.AccountId, e.Direction, e.Amount)).ToList())));
        Assert.AreEqual("PostedVoucherImmutable", editEx.Code);

        var delEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.DeleteDraftAsync(posted.Id));
        Assert.AreEqual("PostedVoucherImmutable", delEx.Code);

        // Reversal creates paired opposing voucher and nets trial balance cleanly to zero
        var reversal = await h.Vouchers.ReverseVoucherAsync(
            posted.Id,
            new DateOnly(2026, 12, 6),
            "Wrong customer billed",
            h.CheckerUser.Id);

        Assert.AreEqual(VoucherSourceType.Reversal, reversal.SourceType);
        Assert.AreEqual(VoucherStatus.Posted, reversal.Status);
        Assert.AreEqual(posted.Id, reversal.ReversedVoucherId);

        var tb = await h.TrialBalance.GetTrialBalanceAsync("2026-12");
        Assert.IsTrue(tb.IsBalanced);
        Assert.AreEqual(0m, tb.TotalEndingDebit);
        Assert.AreEqual(0m, tb.TotalEndingCredit);

        // Cannot reverse the same voucher twice
        var secondRevEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.ReverseVoucherAsync(posted.Id, new DateOnly(2026, 12, 7), "Duplicate reversal", h.CheckerUser.Id));
        Assert.AreEqual("VoucherAlreadyReversed", secondRevEx.Code);
    }

    [TestMethod]
    public async Task Invariant3_ClosedPeriodBlocksCreatePostAndReversal()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(50000m, new DateOnly(2026, 11, 1));
        var draftInNov = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.PreSalesReimbursement, new DateOnly(2026, 11, 15), 800m, "Client dinner"),
            h.MakerUser.Id);
        var postedInNov = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.PreSalesReimbursement, new DateOnly(2026, 11, 16), 300m, "Taxi"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(postedInNov.Voucher.Id, h.CheckerUser.Id);

        await h.Vouchers.ClosePeriodAsync("2026-11", h.CheckerUser.Id);

        var createEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.CreateFromTemplateAsync(
                new VoucherTemplateRequest(VoucherTemplateKind.PreSalesReimbursement, new DateOnly(2026, 11, 20), 200m, "Late entry"),
                h.MakerUser.Id));
        Assert.AreEqual("PeriodClosed", createEx.Code);

        var postEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.PostVoucherAsync(draftInNov.Voucher.Id, h.CheckerUser.Id));
        Assert.AreEqual("PeriodClosed", postEx.Code);

        var revEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.ReverseVoucherAsync(postedInNov.Voucher.Id, new DateOnly(2026, 11, 25), "Cannot reverse into closed period", h.CheckerUser.Id));
        Assert.AreEqual("PeriodClosed", revEx.Code);
    }

    [TestMethod]
    public async Task Invariant4_BlocksNegativeInventoryAndOverDepreciationOnAccounts()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        var accounts = await h.CoaSeeder.GetByCodesAsync([
            StandardAccountCodes.Inventory,
            StandardAccountCodes.PrimaryOperatingCost,
            StandardAccountCodes.FixedAssets,
            StandardAccountCodes.AccumulatedDepreciation,
            StandardAccountCodes.AdministrativeExpenses,
            StandardAccountCodes.Bank
        ]);
        await h.SeedOpeningBankBalanceAsync(100000m, new DateOnly(2026, 12, 1));

        // Attempt to deduct inventory without any stock on hand
        var negativeInv = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 2),
                "Negative inventory attempt",
                VoucherSourceType.Manual,
                [
                    new(accounts[StandardAccountCodes.PrimaryOperatingCost].Id, EntryDirection.Debit, 5000m),
                    new(accounts[StandardAccountCodes.Inventory].Id, EntryDirection.Credit, 5000m)
                ]),
            h.MakerUser.Id);

        var invEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.PostVoucherAsync(negativeInv.Voucher.Id, h.CheckerUser.Id));
        Assert.AreEqual("NegativeBalanceForbidden", invEx.Code);

        // Capitalize 10,000 fixed asset then try to depreciate 12,000 -> blocked
        var cap = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 2),
                "Buy server directly into fixed assets",
                VoucherSourceType.Manual,
                [
                    new(accounts[StandardAccountCodes.FixedAssets].Id, EntryDirection.Debit, 10000m),
                    new(accounts[StandardAccountCodes.Bank].Id, EntryDirection.Credit, 10000m)
                ]),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(cap.Voucher.Id, h.CheckerUser.Id);

        var overDep = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 31),
                "Excessive depreciation",
                VoucherSourceType.Depreciation,
                [
                    new(accounts[StandardAccountCodes.AdministrativeExpenses].Id, EntryDirection.Debit, 12000m),
                    new(accounts[StandardAccountCodes.AccumulatedDepreciation].Id, EntryDirection.Credit, 12000m)
                ]),
            h.MakerUser.Id);

        var depEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.PostVoucherAsync(overDep.Voucher.Id, h.CheckerUser.Id));
        Assert.AreEqual("OverDepreciationForbidden", depEx.Code);
    }

    [TestMethod]
    public async Task MakerCheckerSeparationAndDuplicateInvoiceOrAttachmentDetectionWork()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(50000m, new DateOnly(2026, 12, 1));
        await h.GlobalSettings.UpdateSettingAsync(SettingsMap.EnforceMakerCheckerSeparation, "True");

        var first = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.PreSalesReimbursement,
                new DateOnly(2026, 12, 10),
                1200m,
                "Flight ticket",
                Counterparty: "Air China",
                InvoiceNo: "FP-998877"),
            h.MakerUser.Id);

        // Same user cannot post when Maker-Checker separation is enabled
        var sodEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.PostVoucherAsync(first.Voucher.Id, h.MakerUser.Id));
        Assert.AreEqual("MakerCheckerViolation", sodEx.Code);

        // Attach invoice PDF bytes to first draft under its dedicated Vault subfolder
        var sampleBytes = "PDF-INVOICE-CONTENT-UNIQUE-998877"u8.ToArray();
        string path1;
        await using (var ms = new MemoryStream(sampleBytes))
        {
            path1 = await h.Storage.SaveFromStream($"{VoucherService.GetVoucherVaultSubfolder(first.Voucher.Id)}/fp1.pdf", ms, isVault: true);
        }
        var (_, attWarnings1) = await h.Vouchers.AttachFileToDraftAsync(first.Voucher.Id, "fp1.pdf", path1, AttachmentKind.Invoice);
        Assert.IsEmpty(attWarnings1);

        // Different user posts cleanly
        await h.Vouchers.PostVoucherAsync(first.Voucher.Id, h.CheckerUser.Id);

        // Second draft with same InvoiceNo triggers DuplicateInvoiceNo warning (does not hard-block)
        var duplicate = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.PreSalesReimbursement,
                new DateOnly(2026, 12, 12),
                1200m,
                "Duplicate flight ticket",
                Counterparty: "Air China",
                InvoiceNo: "FP-998877"),
            h.MakerUser.Id);
        Assert.IsTrue(duplicate.Warnings.Any(w => w.Code == "DuplicateInvoiceNo"));

        // IDOR check: attempting to attach first voucher's Vault file path onto second voucher is strictly blocked
        var idorEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.AttachFileToDraftAsync(duplicate.Voucher.Id, "stolen.pdf", path1, AttachmentKind.Invoice));
        Assert.AreEqual("InvalidAttachmentPath", idorEx.Code);

        // Attaching identical file bytes in second voucher's own subfolder triggers DuplicateAttachment SHA-256 warning
        string path2;
        await using (var ms = new MemoryStream(sampleBytes))
        {
            path2 = await h.Storage.SaveFromStream($"{VoucherService.GetVoucherVaultSubfolder(duplicate.Voucher.Id)}/fp2.pdf", ms, isVault: true);
        }
        var (_, attWarnings2) = await h.Vouchers.AttachFileToDraftAsync(duplicate.Voucher.Id, "fp2.pdf", path2, AttachmentKind.Invoice);
        Assert.IsTrue(attWarnings2.Any(w => w.Code == "DuplicateAttachment"));

        // ExpenseAccountCode in PreSalesReimbursement cannot target non-expense accounts like 2211
        var badAccEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.CreateFromTemplateAsync(
                new VoucherTemplateRequest(
                    VoucherTemplateKind.PreSalesReimbursement,
                    new DateOnly(2026, 12, 13),
                    500m,
                    "Attempted payroll account abuse",
                    ExpenseAccountCode: StandardAccountCodes.EmployeePayrollPayable),
                h.MakerUser.Id));
        Assert.AreEqual("InvalidExpenseAccount", badAccEx.Code);
    }

    [TestMethod]
    public async Task Reversal_EnforcesInvariant4_BlockingNegativeInventoryBalance()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(100000m, new DateOnly(2026, 12, 1));
        var accounts = await h.CoaSeeder.GetByCodesAsync([StandardAccountCodes.PrimaryOperatingCost, StandardAccountCodes.Inventory]);

        // Purchase 10,000 inventory
        var buy = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.HardwarePurchaseToInventory, new DateOnly(2026, 12, 2), 10000m, "Buy hardware"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(buy.Voucher.Id, h.CheckerUser.Id);

        // Deliver 8,000 from inventory to COGS (2,000 inventory remains)
        var deliver = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 3),
                "Deliver hardware",
                VoucherSourceType.Manual,
                [
                    new(accounts[StandardAccountCodes.PrimaryOperatingCost].Id, EntryDirection.Debit, 8000m),
                    new(accounts[StandardAccountCodes.Inventory].Id, EntryDirection.Credit, 8000m)
                ]),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(deliver.Voucher.Id, h.CheckerUser.Id);

        // Reversing the 10,000 purchase would drive inventory to -8,000 -> must be blocked
        var revEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.ReverseVoucherAsync(buy.Voucher.Id, new DateOnly(2026, 12, 4), "Cannot leave negative inventory", h.CheckerUser.Id));
        Assert.AreEqual("NegativeBalanceForbidden", revEx.Code);
    }
}
