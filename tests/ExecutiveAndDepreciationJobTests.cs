using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Assets;
using Aiursoft.FMC.Services.BackgroundJobs;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.FMC.Services.Reports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.FMC.Tests;

[TestClass]
public class ExecutiveAndDepreciationJobTests
{
    [TestMethod]
    public async Task ExecutiveDashboard_ComputesCashRunwayAndUnallocatedOverheadAccurately()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(120000m, new DateOnly(2026, 9, 1));

        var pmService = new ProjectManagementService(h.Db, h.GlobalSettings);
        var queryService = new ProjectFinanceQueryService(h.Db, pmService);
        var statutory = new StatutoryReportsService(h.Db);
        var executive = new ExecutiveReportService(h.Db, statutory, queryService);

        // Burn 10,000 in Oct, 20,000 in Nov, 30,000 in Dec (unallocated overhead) -> 60,000 total burn / 3 = 20,000/mo avg net burn
        // Remaining cash = 120,000 - 60,000 = 60,000 -> Runway = 3.0 months
        foreach (var (date, amount) in new[]
                 {
                     (new DateOnly(2026, 10, 10), 10000m),
                     (new DateOnly(2026, 11, 10), 20000m),
                     (new DateOnly(2026, 12, 10), 30000m)
                 })
        {
            var draft = await h.Vouchers.CreateFromTemplateAsync(
                new VoucherTemplateRequest(
                    VoucherTemplateKind.PreSalesReimbursement,
                    date,
                    amount,
                    "Office overhead",
                    ExpenseAccountCode: StandardAccountCodes.AdministrativeExpenses),
                h.MakerUser.Id);
            await h.Vouchers.PostVoucherAsync(draft.Voucher.Id, h.CheckerUser.Id);
        }

        var report = await executive.GetExecutiveDashboardAsync("2026-12");
        Assert.AreEqual(60000m, report.AvailableCash);
        Assert.AreEqual(20000m, report.Trailing3MonthAverageNetBurn);
        Assert.IsFalse(report.IsCashFlowPositive);
        Assert.AreEqual(3.0m, report.CashRunwayMonths);
        Assert.AreEqual(60000m, report.UnallocatedOverhead);
        Assert.HasCount(3, report.TrailingMonths);
    }

    [TestMethod]
    public async Task MonthlyDepreciationJob_GeneratesIdempotentDraftsWithoutAutoPosting()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        var today = ChinaCalendar.Today();
        var priorMonthDate = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        await h.SeedOpeningBankBalanceAsync(100000m, priorMonthDate);

        var assetService = new AssetRegisterService(h.Db, h.CoaSeeder, h.Vouchers);
        var buy = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.HardwarePurchaseToInventory, priorMonthDate, 12000m, "Buy MacBook"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(buy.Voucher.Id, h.CheckerUser.Id);

        var asset = await assetService.RegisterInventoryItemAsync(new RegisterInventoryItemRequest("MacBook Pro", "SN-MBP", 1, 12000m, buy.Voucher.Id));
        var cap = await assetService.CapitalizeToFixedAssetAsync(asset.Id, 12, 0m, priorMonthDate, h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(cap.GeneratedDraftVoucher!.Id, h.CheckerUser.Id);

        var job = new MonthlyDepreciationJob(h.Db, assetService, NullLogger<MonthlyDepreciationJob>.Instance);

        // First run generates exactly one Draft depreciation voucher
        await job.ExecuteAsync();
        var depVouchersAfterRun1 = await h.Db.Vouchers.Where(v => v.SourceType == VoucherSourceType.Depreciation).ToListAsync();
        Assert.HasCount(1, depVouchersAfterRun1);
        Assert.AreEqual(VoucherStatus.Draft, depVouchersAfterRun1[0].Status);

        // Second run in the same period is strictly idempotent (zero duplicates)
        await job.ExecuteAsync();
        var depVouchersAfterRun2 = await h.Db.Vouchers.Where(v => v.SourceType == VoucherSourceType.Depreciation).ToListAsync();
        Assert.HasCount(1, depVouchersAfterRun2);
    }
}
