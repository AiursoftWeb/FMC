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
    public async Task SeedAsync_IsIdempotent_AndSeeds31SmallEnterpriseAccountsWithCompliantGuards()
    {
        var seeder = new ChartOfAccountsSeeder(_db);

        var firstAdded = await seeder.SeedAsync();
        var secondAdded = await seeder.SeedAsync();

        Assert.AreEqual(31, firstAdded);
        Assert.AreEqual(0, secondAdded);

        var accounts = await _db.Accounts.OrderBy(a => a.Code).ToListAsync();
        Assert.HasCount(31, accounts);

        // Statutory accounts added per Small Enterprise Accounting Standards
        Assert.IsTrue(accounts.Any(a => a.Code == StandardAccountCodes.FixedAssetLiquidation));
        Assert.IsTrue(accounts.Any(a => a.Code == StandardAccountCodes.NonOperatingIncome));
        Assert.IsTrue(accounts.Any(a => a.Code == StandardAccountCodes.TaxesAndSurcharges));
        Assert.IsTrue(accounts.Any(a => a.Code == StandardAccountCodes.NonOperatingExpenses));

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
            ClosedByUserId = null
        });
        await _db.SaveChangesAsync();

        _db.AccountingPeriodLocks.Add(new AccountingPeriodLock
        {
            Period = "2026-12",
            IsClosed = false,
            ClosedByUserId = null
        });
        await Assert.ThrowsExactlyAsync<DbUpdateException>(() => _db.SaveChangesAsync());
    }
}
