using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Payroll;
using Aiursoft.FMC.Services.Projects;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Tests;

[TestClass]
public class PayrollServiceTests
{
    [TestMethod]
    public async Task PayrollWorkflow_GeneratesBalancedSplitAccrualAndPayoutDrafts_AndIsolatesEmployeeSelfService()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(200000m, new DateOnly(2026, 12, 1));

        var pmService = new ProjectManagementService(h.Db, h.GlobalSettings);
        var payrollService = new PayrollService(h.Db, h.CoaSeeder, h.Vouchers);
        var projectA = await pmService.CreateProjectAsync(new UpsertProjectTagRequest(
            "PRJ-PAY-A", "Project Alpha", "#2563eb", ProjectStage.Won, "Client A", null, h.MakerUser.Id, 200000m, null));

        // Reject split ratios summing > 1.0
        var badSplitEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            payrollService.CreateSlipAsync(new CreatePayrollSlipRequest(
                "2026-12", h.MakerUser.Id, "Jimmy PM", 20000m, 2000m, 1000m, 1500m, 4000m, 1000m,
                $"[ {{\"projectTagId\":{projectA.Id},\"ratio\":1.2}} ]")));
        Assert.AreEqual("InvalidCapitalizationSplit", badSplitEx.Code);

        // Create two confidential slips: Jimmy (60% Project A, 40% Admin) + Accountant (100% Admin)
        var slip1 = await payrollService.CreateSlipAsync(new CreatePayrollSlipRequest(
            "2026-12", h.MakerUser.Id, "Jimmy PM", 20000m, 2000m, 1000m, 1500m, 4000m, 1000m,
            $"[ {{\"projectTagId\":{projectA.Id},\"ratio\":0.6}} ]"));
        var slip2 = await payrollService.CreateSlipAsync(new CreatePayrollSlipRequest(
            "2026-12", h.CheckerUser.Id, "Chief Accountant", 15000m, 1500m, 800m, 900m, 3000m, 800m,
            "[]"));

        Assert.AreEqual(15500m, slip1.NetSalary);
        Assert.AreEqual(11800m, slip2.NetSalary);

        // Self-service isolation: each user only ever sees their own slips
        var jimmySlips = await payrollService.ListMySlipsAsync(h.MakerUser.Id);
        Assert.HasCount(1, jimmySlips);
        Assert.AreEqual(slip1.Id, jimmySlips[0].Id);

        // Generate Template 3 Accrual Draft:
        // Employer cost Jimmy = 20,000 + 4,000 + 1,000 = 25,000 -> 60% = 15,000 to 4001 [Project A], 10,000 to 5602
        // Employer cost Accountant = 15,000 + 3,000 + 800 = 18,800 -> 100% to 5602
        // Total 2211 Credit = 43,800 (4001 Dr 15,000 + 5602 Dr 28,800)
        var accrualDraft = await payrollService.GenerateAccrualVoucherDraftAsync("2026-12", h.CheckerUser.Id);
        Assert.AreEqual(VoucherStatus.Draft, accrualDraft.Status);
        Assert.AreEqual(VoucherSourceType.Payroll, accrualDraft.SourceType);

        // Deleting an unposted payroll accrual draft releases PayrollSlip.VoucherId cleanly (zero FK crash)
        await h.Vouchers.DeleteDraftAsync(accrualDraft.Id);
        Assert.IsNull((await h.Db.PayrollSlips.SingleAsync(s => s.Id == slip1.Id)).VoucherId);

        // Re-generate and post accrual draft
        var accrualDraft2 = await payrollService.GenerateAccrualVoucherDraftAsync("2026-12", h.CheckerUser.Id);
        var postedAccrual = await h.Vouchers.PostVoucherAsync(accrualDraft2.Id, h.CheckerUser.Id);
        Assert.AreEqual(15000m, postedAccrual.Entries.Single(e => e.Account.Code == StandardAccountCodes.ProjectFulfillmentCost).Amount);
        Assert.AreEqual(28800m, postedAccrual.Entries.Single(e => e.Account.Code == StandardAccountCodes.AdministrativeExpenses).Amount);
        Assert.AreEqual(43800m, postedAccrual.Entries.Single(e => e.Account.Code == StandardAccountCodes.EmployeePayrollPayable).Amount);

        // Generate and post Template 3 Payout Draft: Dr 2211 35,000 / Cr 1002 27,300 + Cr 2221 2,400 + Cr 2241 5,300
        var payoutDraft = await payrollService.GeneratePayoutVoucherDraftAsync("2026-12", new DateOnly(2026, 12, 31), h.CheckerUser.Id);
        var postedPayout = await h.Vouchers.PostVoucherAsync(payoutDraft.Id, h.CheckerUser.Id);
        Assert.AreEqual(35000m, postedPayout.Entries.Single(e => e.Account.Code == StandardAccountCodes.EmployeePayrollPayable).Amount);
        Assert.AreEqual(27300m, postedPayout.Entries.Single(e => e.Account.Code == StandardAccountCodes.Bank).Amount);
        Assert.AreEqual(2400m, postedPayout.Entries.Single(e => e.Account.Code == StandardAccountCodes.TaxesPayable).Amount);
        Assert.AreEqual(5300m, postedPayout.Entries.Single(e => e.Account.Code == StandardAccountCodes.OtherPayables).Amount);
    }
}
