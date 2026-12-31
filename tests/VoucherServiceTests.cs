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
                    posted.Entries.Select(e => new VoucherEntryDraftInput(e.AccountId, e.Direction, e.Amount)).ToList()),
                h.MakerUser.Id));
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
    public async Task Invariant3_ClosedPeriodRequiresNoDrafts_PreservesAuditOnReopen_AndBlocksWriteOps()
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

        // Cannot close period while unposted drafts exist
        var closeBlocked = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.ClosePeriodAsync("2026-11", h.CheckerUser.Id));
        Assert.AreEqual("UnpostedDraftsExist", closeBlocked.Code);

        // Delete draft, then close period cleanly
        await h.Vouchers.DeleteDraftAsync(draftInNov.Voucher.Id);
        var closedLock = await h.Vouchers.ClosePeriodAsync("2026-11", h.CheckerUser.Id);
        Assert.IsTrue(closedLock.IsClosed);
        Assert.AreEqual(h.CheckerUser.Id, closedLock.ClosedByUserId);

        // Closed period blocks creating drafts and reversals
        var createEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.CreateFromTemplateAsync(
                new VoucherTemplateRequest(VoucherTemplateKind.PreSalesReimbursement, new DateOnly(2026, 11, 20), 200m, "Late entry"),
                h.MakerUser.Id));
        Assert.AreEqual("PeriodClosed", createEx.Code);

        var revEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.ReverseVoucherAsync(postedInNov.Voucher.Id, new DateOnly(2026, 11, 25), "Cannot reverse into closed period", h.CheckerUser.Id));
        Assert.AreEqual("PeriodClosed", revEx.Code);

        // Reopening without a reason is blocked; with a reason it preserves historical ClosedByUserId/ClosedAtUtc and records full reopen audit
        var noReasonEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.ReopenPeriodAsync("2026-11", "", h.CheckerUser.Id));
        Assert.AreEqual("ReopenReasonRequired", noReasonEx.Code);

        var reopened = await h.Vouchers.ReopenPeriodAsync("2026-11", "Late audit adjustment", h.MakerUser.Id);
        Assert.IsNotNull(reopened);
        Assert.IsFalse(reopened.IsClosed);
        Assert.AreEqual(h.CheckerUser.Id, reopened.ClosedByUserId);
        Assert.IsNotNull(reopened.ClosedAtUtc);
        Assert.AreEqual(h.MakerUser.Id, reopened.ReopenedByUserId);
        Assert.IsNotNull(reopened.ReopenedAtUtc);
        Assert.AreEqual("Late audit adjustment", reopened.ReopenReason);

        // Reversal date earlier than original voucher date is strictly blocked
        var backdateRevEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.ReverseVoucherAsync(postedInNov.Voucher.Id, new DateOnly(2026, 11, 10), "Backdated reversal", h.CheckerUser.Id));
        Assert.AreEqual("ReversalDateBeforeOriginal", backdateRevEx.Code);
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

    [TestMethod]
    public async Task StatutoryCompliance_SequentialWordNoOnPost_TaxpayerVatSplit_PrepaidRentAndYearEndPnlReset()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(200000m, new DateOnly(2026, 11, 1));

        // 1. Drafts use temporary prefix and deleting drafts causes zero gaps in statutory sequential WordNo
        var discarded = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.PreSalesReimbursement, new DateOnly(2026, 12, 1), 100m, "Will be deleted"),
            h.MakerUser.Id);
        Assert.StartsWith("草-", discarded.Voucher.WordNo);
        await h.Vouchers.DeleteDraftAsync(discarded.Voucher.Id);

        var firstDec = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.PrepaidRentUpfront, new DateOnly(2026, 12, 2), 12000m, "1-year office rent"),
            h.MakerUser.Id);
        // <= 1 year prepaid rent uses current asset 1123, NOT 1801
        Assert.IsTrue(firstDec.Voucher.Entries.Any(e => e.Account.Code == StandardAccountCodes.Prepayments && e.Direction == EntryDirection.Debit));
        var posted1 = await h.Vouchers.PostVoucherAsync(firstDec.Voucher.Id, h.CheckerUser.Id);
        Assert.AreEqual("记-202612-0001", posted1.WordNo);

        // > 1 year prepaid rent uses 1801 Long-Term Deferred Expenses
        var longTerm = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.PrepaidRentUpfront, new DateOnly(2026, 12, 3), 36000m, "3-year lease", IsLongTermOverOneYear: true),
            h.MakerUser.Id);
        Assert.IsTrue(longTerm.Voucher.Entries.Any(e => e.Account.Code == StandardAccountCodes.LongTermDeferredExpenses && e.Direction == EntryDirection.Debit));
        var posted2 = await h.Vouchers.PostVoucherAsync(longTerm.Voucher.Id, h.CheckerUser.Id);
        Assert.AreEqual("记-202612-0002", posted2.WordNo);

        // 2. TaxpayerStatus: General taxpayer splits input VAT ONLY when IsInputVatDeductible == true (protects catering/hospitality)
        await h.GlobalSettings.UpdateSettingAsync(SettingsMap.TaxpayerStatus, "General");
        var genNonDeductible = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.PreSalesReimbursement, new DateOnly(2026, 12, 4), 1000m, "Client dinner", TaxAmount: 60m, IsInputVatDeductible: false),
            h.MakerUser.Id);
        Assert.AreEqual(1060m, genNonDeductible.Voucher.Entries.Single(e => e.Account.Code == StandardAccountCodes.SellingExpenses).Amount);
        Assert.IsFalse(genNonDeductible.Voucher.Entries.Any(e => e.Account.Code == StandardAccountCodes.TaxesPayable));

        var genBuy = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.HardwarePurchaseToInventory, new DateOnly(2026, 12, 4), 10000m, "General VAT buy", TaxAmount: 1300m, IsInputVatDeductible: true),
            h.MakerUser.Id);
        Assert.AreEqual(10000m, genBuy.Voucher.Entries.Single(e => e.Account.Code == StandardAccountCodes.Inventory).Amount);
        Assert.AreEqual(1300m, genBuy.Voucher.Entries.Single(e => e.Account.Code == StandardAccountCodes.VatInputTax && e.Direction == EntryDirection.Debit).Amount);
        Assert.AreEqual(11300m, genBuy.Voucher.Entries.Single(e => e.Account.Code == StandardAccountCodes.Bank).Amount);

        await h.GlobalSettings.UpdateSettingAsync(SettingsMap.TaxpayerStatus, "SmallScale");
        var smallBuy = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.HardwarePurchaseToInventory, new DateOnly(2026, 12, 5), 10000m, "SmallScale VAT buy", TaxAmount: 1300m, IsInputVatDeductible: true),
            h.MakerUser.Id);
        Assert.AreEqual(11300m, smallBuy.Voucher.Entries.Single(e => e.Account.Code == StandardAccountCodes.Inventory).Amount);
        Assert.IsFalse(smallBuy.Voucher.Entries.Any(e => e.Account.Code.StartsWith(StandardAccountCodes.TaxesPayable, StringComparison.Ordinal)));

        // 3. Cross-year TrialBalance resets P&L (5xxx) opening to 0 AND rolls unclosed prior-year P&L into 3103 so IsBalanced stays true!
        var rev2026 = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.ProjectRevenueRecognition, new DateOnly(2026, 12, 10), 50000m, "2026 revenue"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(rev2026.Voucher.Id, h.CheckerUser.Id);

        var tb2027Jan = await h.TrialBalance.GetTrialBalanceAsync("2027-01");
        Assert.IsTrue(tb2027Jan.IsBalanced);
        var revRow2027 = tb2027Jan.Rows.FirstOrDefault(r => r.AccountCode == StandardAccountCodes.PrimaryOperatingRevenue);
        Assert.IsNull(revRow2027); // Zero opening & zero period movement -> not carried across year
        var profitRollupRow = tb2027Jan.Rows.Single(r => r.AccountCode == StandardAccountCodes.CurrentYearProfit);
        Assert.AreEqual(50000m, profitRollupRow.OpeningBalance);

        // 4. Small-Scale Taxpayer revenue VAT routes to top-level 2221 (not 222102 Output VAT); General Taxpayer routes to 222102
        await h.GlobalSettings.UpdateSettingAsync(SettingsMap.TaxpayerStatus, "SmallScale");
        var smallRev = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.ProjectRevenueRecognition, new DateOnly(2026, 12, 11), 10000m, "Small-scale rev", TaxAmount: 300m),
            h.MakerUser.Id);
        Assert.IsTrue(smallRev.Voucher.Entries.Any(e => e.Account.Code == StandardAccountCodes.TaxesPayable && e.Amount == 300m));
        Assert.IsFalse(smallRev.Voucher.Entries.Any(e => e.Account.Code == StandardAccountCodes.VatOutputTax));

        await h.GlobalSettings.UpdateSettingAsync(SettingsMap.TaxpayerStatus, "General");
        var genRev = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.ProjectRevenueRecognition, new DateOnly(2026, 12, 11), 10000m, "General rev", TaxAmount: 600m),
            h.MakerUser.Id);
        Assert.IsTrue(genRev.Voucher.Entries.Any(e => e.Account.Code == StandardAccountCodes.VatOutputTax && e.Amount == 600m));

        // 5. Sub-account 221101 still strictly isolated by Invariant 7
        var acctMgr = new AccountManagementService(h.Db);
        var payrollParent = await h.Db.Accounts.SingleAsync(a => a.Code == StandardAccountCodes.EmployeePayrollPayable);
        var payrollSub = await acctMgr.CreateAccountAsync(new CreateSubAccountRequest(
            "221101", "应付职工薪酬—工资", payrollParent.Id, AccountCategory.Liability, EntryDirection.Credit, AllowNegativeBalance: false));
        var adminAcc = await h.Db.Accounts.SingleAsync(a => a.Code == StandardAccountCodes.AdministrativeExpenses);
        var subPayrollVoucher = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 12),
                "Sub-account payroll",
                VoucherSourceType.Manual,
                [
                    new(adminAcc.Id, EntryDirection.Debit, 5000m),
                    new(payrollSub.Id, EntryDirection.Credit, 5000m)
                ]),
            h.CheckerUser.Id);
        Assert.IsTrue(VoucherService.IsConfidentialPayrollVoucher(subPayrollVoucher.Voucher));
        var visibleWithoutPayrollPerm = await h.Vouchers.ListVouchersAsync(includeConfidentialPayroll: false);
        Assert.IsFalse(visibleWithoutPayrollPerm.Any(v => v.Id == subPayrollVoucher.Voucher.Id));

        // 6. Cannot close 2026-12 while earlier active period 2026-11 is still open; after closing 2026-11, closing 2026-12 requires P&L closed first
        await h.Vouchers.DeleteDraftAsync(genNonDeductible.Voucher.Id);
        await h.Vouchers.DeleteDraftAsync(genBuy.Voucher.Id);
        await h.Vouchers.DeleteDraftAsync(smallBuy.Voucher.Id);
        await h.Vouchers.DeleteDraftAsync(smallRev.Voucher.Id);
        await h.Vouchers.DeleteDraftAsync(genRev.Voucher.Id);
        await h.Vouchers.DeleteDraftAsync(subPayrollVoucher.Voucher.Id);
        var skipPeriodEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.ClosePeriodAsync("2026-12", h.CheckerUser.Id));
        Assert.AreEqual("PriorPeriodNotClosed", skipPeriodEx.Code);

        await h.Vouchers.ClosePeriodAsync("2026-11", h.CheckerUser.Id);
        var unclosedPnlEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.ClosePeriodAsync("2026-12", h.CheckerUser.Id));
        Assert.AreEqual("YearEndPnlNotClosed", unclosedPnlEx.Code);
    }

    [TestMethod]
    public async Task EmployeeAdvanceCounterpartySeparation_SettlementTemplate_AndChinaEInvoiceXmlParserWork()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(50000m, new DateOnly(2026, 12, 1));

        // 1. Employee-paid business meal: Debit 560101 records restaurant merchant; Credit 2241 MUST record the reimbursing employee (Jimmy PM), NOT the restaurant!
        var mealDraft = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.PreSalesReimbursement,
                new DateOnly(2026, 12, 10),
                500m,
                "Client dinner with Mr. Zhang",
                Counterparty: "Beijing Roast Duck Restaurant",
                InvoiceNo: "24169847260583729155",
                PaidByEmployeeAdvance: true,
                ExpenseAccountCode: StandardAccountCodes.SellingEntertainmentExpenses),
            h.MakerUser.Id);
        var postedMeal = await h.Vouchers.PostVoucherAsync(mealDraft.Voucher.Id, h.CheckerUser.Id);

        var debitLine = postedMeal.Entries.Single(e => e.Direction == EntryDirection.Debit);
        var creditLine = postedMeal.Entries.Single(e => e.Direction == EntryDirection.Credit);
        Assert.AreEqual(StandardAccountCodes.SellingEntertainmentExpenses, debitLine.Account.Code);
        Assert.AreEqual("Beijing Roast Duck Restaurant", debitLine.Counterparty);
        Assert.AreEqual(StandardAccountCodes.OtherPayables, creditLine.Account.Code);
        Assert.AreEqual("Jimmy PM", creditLine.Counterparty);

        // 2. Template 10 settles 2241 payable directly to the employee
        var settleDraft = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.EmployeeReimbursementSettlement,
                new DateOnly(2026, 12, 15),
                500m,
                "Reimburse Jimmy for client dinner",
                EmployeeReimbursementPayee: "Jimmy PM"),
            h.CheckerUser.Id);
        await h.Vouchers.PostVoucherAsync(settleDraft.Voucher.Id, h.CheckerUser.Id);

        var tb = await h.TrialBalance.GetTrialBalanceAsync("2026-12");
        Assert.AreEqual(0m, tb.Rows.Single(r => r.AccountCode == StandardAccountCodes.OtherPayables).EndingBalance);

        // 3. Deterministic China digital e-invoice XML parser (and XXE rejection)
        const string sampleXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <EInvoice>
              <Header><EIid>24169847260583729155</EIid></Header>
              <EInvoiceData>
                <SellerInformation><SellerName>全聚德烤鸭店</SellerName></SellerInformation>
                <BuyerInformation><BuyerName>Aiursoft Ltd</BuyerName></BuyerInformation>
                <BasicInformation>
                  <TotalAmWithoutTax>471.70</TotalAmWithoutTax>
                  <TotalTaxAm>28.30</TotalTaxAm>
                  <TotalTax-includedAmount>500.00</TotalTax-includedAmount>
                  <IssueTime>2026-12-10 19:30:00</IssueTime>
                </BasicInformation>
                <IssuItemInformation><ItemName>*餐饮服务*餐费</ItemName></IssuItemInformation>
              </EInvoiceData>
            </EInvoice>
            """;
        await using (var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sampleXml)))
        {
            var parsed = ChinaEInvoiceXmlParser.TryParseStream(ms);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("24169847260583729155", parsed.InvoiceNo);
            Assert.AreEqual(new DateOnly(2026, 12, 10), parsed.IssueDate);
            Assert.AreEqual("全聚德烤鸭店", parsed.SellerName);
            Assert.AreEqual(471.70m, parsed.AmountWithoutTax);
            Assert.AreEqual(28.30m, parsed.TaxAmount);
            Assert.AreEqual(500.00m, parsed.TotalAmountWithTax);
        }

        const string cnDateXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <EInvoice><Header><EIid>2601050001</EIid></Header><EInvoiceData><BasicInformation><IssueTime>2026年1月5日</IssueTime><TotalTax-includedAmount>88.00</TotalTax-includedAmount></BasicInformation></EInvoiceData></EInvoice>
            """;
        await using (var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(cnDateXml)))
        {
            var parsedCn = ChinaEInvoiceXmlParser.TryParseStream(ms);
            Assert.IsNotNull(parsedCn);
            Assert.AreEqual(new DateOnly(2026, 1, 5), parsedCn.IssueDate);
        }

        const string xxeXml = """<?xml version="1.0"?><!DOCTYPE foo [<!ENTITY xxe SYSTEM "file:///etc/passwd">]><EInvoice><EIid>&xxe;</EIid></EInvoice>""";
        await using (var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xxeXml)))
        {
            Assert.IsNull(ChinaEInvoiceXmlParser.TryParseStream(ms));
        }

        // 4. Staged user Vault file migrates cleanly into voucher subfolder & rejects cross-user theft
        var draft2 = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.PreSalesReimbursement, new DateOnly(2026, 12, 18), 200m, "Taxi"),
            h.MakerUser.Id);
        string stagedPath;
        await using (var ms = new MemoryStream("%PDF-1.4\nTAXI-RECEIPT"u8.ToArray()))
        {
            stagedPath = await h.Storage.SaveFromStream($"{VoucherService.GetAgentStagingVaultSubfolder(h.MakerUser.Id)}/taxi.pdf", ms, isVault: true);
        }

        // Other user cannot steal MakerUser's staged attachment
        var crossUserEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.AttachStagedUserFileToDraftAsync(draft2.Voucher.Id, h.CheckerUser.Id, stagedPath, "taxi.pdf", AttachmentKind.Invoice));
        Assert.AreEqual("InvalidAttachmentPath", crossUserEx.Code);

        var (migrated, _) = await h.Vouchers.AttachStagedUserFileToDraftAsync(
            draft2.Voucher.Id, h.MakerUser.Id, stagedPath, "taxi.pdf", AttachmentKind.Invoice);
        Assert.StartsWith(VoucherService.GetVoucherVaultSubfolder(draft2.Voucher.Id) + "/", migrated.StoragePath);
    }

    [TestMethod]
    public async Task MakerCheckerBypassGuards_ResetCreatorOnEdit_AndBlockManualEditOfDepreciationDrafts()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(50000m, new DateOnly(2026, 12, 1));
        await h.GlobalSettings.UpdateSettingAsync(SettingsMap.EnforceMakerCheckerSeparation, "True");

        // 1. User A (MakerUser) creates draft -> User B (CheckerUser) edits draft -> User B CANNOT self-post -> User A (now distinct from last editor) CAN post
        var draft = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.PreSalesReimbursement, new DateOnly(2026, 12, 10), 400m, "Initial taxi"),
            h.MakerUser.Id);

        var editedEntries = draft.Voucher.Entries
            .Select(e => new VoucherEntryDraftInput(e.AccountId, e.Direction, 450m, e.ProjectTagId, e.Counterparty, e.DueDate, e.InvoiceNo, e.Memo))
            .ToList();
        var updated = await h.Vouchers.UpdateDraftAsync(
            draft.Voucher.Id,
            new UpdateVoucherDraftRequest(new DateOnly(2026, 12, 10), "Checker modified amount", editedEntries),
            h.CheckerUser.Id);
        Assert.AreEqual(h.CheckerUser.Id, updated.Voucher.CreatedByUserId);

        var selfPostEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.PostVoucherAsync(draft.Voucher.Id, h.CheckerUser.Id));
        Assert.AreEqual("MakerCheckerViolation", selfPostEx.Code);

        var postedByOther = await h.Vouchers.PostVoucherAsync(draft.Voucher.Id, h.MakerUser.Id);
        Assert.AreEqual(VoucherStatus.Posted, postedByOther.Status);
        Assert.AreEqual(h.MakerUser.Id, postedByOther.PostedByUserId);

        // 2. System-generated Depreciation drafts cannot be edited manually (prevents Maker-Checker exemption abuse & asset sync corruption)
        var accounts = await h.CoaSeeder.GetByCodesAsync([StandardAccountCodes.AdministrativeExpenses, StandardAccountCodes.AccumulatedDepreciation]);
        var depDraft = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 31),
                "Monthly depreciation draft",
                VoucherSourceType.Depreciation,
                [
                    new(accounts[StandardAccountCodes.AdministrativeExpenses].Id, EntryDirection.Debit, 500m),
                    new(accounts[StandardAccountCodes.AccumulatedDepreciation].Id, EntryDirection.Credit, 500m)
                ]),
            h.CheckerUser.Id);

        var depEditEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.UpdateDraftAsync(
                depDraft.Voucher.Id,
                new UpdateVoucherDraftRequest(
                    new DateOnly(2026, 12, 31),
                    "Tampered depreciation",
                    [
                        new(accounts[StandardAccountCodes.AdministrativeExpenses].Id, EntryDirection.Debit, 999m),
                        new(accounts[StandardAccountCodes.AccumulatedDepreciation].Id, EntryDirection.Credit, 999m)
                    ]),
                h.MakerUser.Id));
        Assert.AreEqual("SystemDraftImmutable", depEditEx.Code);
    }
}
