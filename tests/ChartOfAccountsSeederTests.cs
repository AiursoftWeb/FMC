using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Tests;

[TestClass]
public class ChartOfAccountsSeederTests
{
    private SqliteConnection _connection = null!;
    private SqliteContext _db = null!;

    [TestInitialize]
    public async Task Init()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite(_connection)
            .Options;
        _db = new SqliteContext(options);
        await _db.Database.EnsureCreatedAsync();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [TestMethod]
    public async Task SeedAsync_IsIdempotent_AndSeeds37SmallEnterpriseAccountsWithTaxAndEntertainmentSubAccounts()
    {
        var seeder = new ChartOfAccountsSeeder(_db);

        var firstAdded = await seeder.SeedAsync();
        var secondAdded = await seeder.SeedAsync();

        Assert.AreEqual(37, firstAdded);
        Assert.AreEqual(0, secondAdded);

        var accounts = await _db.Accounts.OrderBy(a => a.Code).ToListAsync();
        Assert.HasCount(37, accounts);

        // Statutory accounts & 2221 tax + 5601/5602 business entertainment sub-accounts linked via ParentId
        var taxParent = accounts.Single(a => a.Code == StandardAccountCodes.TaxesPayable);
        Assert.AreEqual(taxParent.Id, accounts.Single(a => a.Code == StandardAccountCodes.VatInputTax).ParentId);
        Assert.AreEqual(taxParent.Id, accounts.Single(a => a.Code == StandardAccountCodes.VatOutputTax).ParentId);
        Assert.AreEqual(taxParent.Id, accounts.Single(a => a.Code == StandardAccountCodes.PersonalIncomeTaxPayable).ParentId);
        Assert.AreEqual(taxParent.Id, accounts.Single(a => a.Code == StandardAccountCodes.CorporateIncomeTaxPayable).ParentId);
        Assert.AreEqual(accounts.Single(a => a.Code == StandardAccountCodes.SellingExpenses).Id,
            accounts.Single(a => a.Code == StandardAccountCodes.SellingEntertainmentExpenses).ParentId);
        Assert.AreEqual(accounts.Single(a => a.Code == StandardAccountCodes.AdministrativeExpenses).Id,
            accounts.Single(a => a.Code == StandardAccountCodes.AdministrativeEntertainmentExpenses).ParentId);

        // Custom sub-account management enforces parent prefix and protects system presets
        var mgr = new AccountManagementService(_db);
        var customSub = await mgr.CreateAccountAsync(new CreateSubAccountRequest(
            "222105", "应交税费—待转销项税额", taxParent.Id, AccountCategory.Liability, EntryDirection.Credit, AllowNegativeBalance: true));
        Assert.AreEqual(taxParent.Id, customSub.ParentId);
        Assert.IsFalse(customSub.IsSystemPreset);

        var prefixEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            mgr.CreateAccountAsync(new CreateSubAccountRequest(
                "999901", "Bad prefix", taxParent.Id, AccountCategory.Liability, EntryDirection.Credit, true)));
        Assert.AreEqual("SubAccountCodePrefixMismatch", prefixEx.Code);

        var disablePresetEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            mgr.SetEnabledAsync(taxParent.Id, false));
        Assert.AreEqual("CannotDisablePresetAccount", disablePresetEx.Code);

        // Current receivables/payables/prepayments allow contra/reclassification; cash/inventory/fixed assets remain guarded
        Assert.IsTrue(accounts.Single(a => a.Code == StandardAccountCodes.AccountsReceivable).AllowNegativeBalance);
        Assert.IsTrue(accounts.Single(a => a.Code == StandardAccountCodes.Prepayments).AllowNegativeBalance);
        Assert.IsTrue(accounts.Single(a => a.Code == StandardAccountCodes.AccountsPayable).AllowNegativeBalance);
        Assert.IsFalse(accounts.Single(a => a.Code == StandardAccountCodes.Inventory).AllowNegativeBalance);
        Assert.IsFalse(accounts.Single(a => a.Code == StandardAccountCodes.Bank).AllowNegativeBalance);
    }

    [TestMethod]
    public async Task SqliteSchema_EnforcesUniqueConstraintsOnCoreEntities()
    {
        var seeder = new ChartOfAccountsSeeder(_db);
        await seeder.SeedAsync();

        _db.Accounts.Add(new Account
        {
            Code = StandardAccountCodes.Bank,
            Name = "Duplicate Bank",
            Category = AccountCategory.Asset,
            NormalBalance = EntryDirection.Debit,
            ParentId = null
        });

        await Assert.ThrowsExactlyAsync<DbUpdateException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();

        _db.ProjectTags.Add(new ProjectTag
        {
            Code = "PRJ-001",
            Name = "Project One",
            ManagerUserId = null
        });
        await _db.SaveChangesAsync();

        _db.ProjectTags.Add(new ProjectTag
        {
            Code = "PRJ-001",
            Name = "Duplicate Code",
            ManagerUserId = null
        });
        await Assert.ThrowsExactlyAsync<DbUpdateException>(() => _db.SaveChangesAsync());
        _db.ChangeTracker.Clear();

        _db.AccountingPeriodLocks.Add(new AccountingPeriodLock
        {
            Period = "2026-12",
            IsClosed = true,
            ClosedByUserId = null,
            ReopenedByUserId = null
        });
        await _db.SaveChangesAsync();

        _db.AccountingPeriodLocks.Add(new AccountingPeriodLock
        {
            Period = "2026-12",
            IsClosed = false,
            ClosedByUserId = null,
            ReopenedByUserId = null
        });
        await Assert.ThrowsExactlyAsync<DbUpdateException>(() => _db.SaveChangesAsync());
    }
}
