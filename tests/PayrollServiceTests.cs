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

        // Employees must NOT see unposted/unissued draft payroll slips
        Assert.IsEmpty(await payrollService.ListMySlipsAsync(h.MakerUser.Id));

        // Cannot generate payout before accrual is created and posted
        var notAccruedEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            payrollService.GeneratePayoutVoucherDraftAsync("2026-12", new DateOnly(2026, 12, 31), h.CheckerUser.Id));
        Assert.AreEqual("PayrollNotAccruedOrPosted", notAccruedEx.Code);

        // Generate Template 3 Accrual Draft:
        // Employer cost Jimmy = 20,000 + 4,000 + 1,000 = 25,000 -> 60% = 15,000 to 4001 [Project A], 10,000 to 5602
        // Employer cost Accountant = 15,000 + 3,000 + 800 = 18,800 -> 100% to 5602
        // Total 2211 Credit = 43,800 (4001 Dr 15,000 + 5602 Dr 28,800)
        var accrualDraft = await payrollService.GenerateAccrualVoucherDraftAsync("2026-12", h.CheckerUser.Id);
        Assert.AreEqual(VoucherStatus.Draft, accrualDraft.Status);
        Assert.AreEqual(VoucherSourceType.Payroll, accrualDraft.SourceType);

        // Still hidden from employee while accrual voucher is only Draft
        Assert.IsEmpty(await payrollService.ListMySlipsAsync(h.MakerUser.Id));

        // Deleting an unposted payroll accrual draft releases PayrollSlip.VoucherId cleanly (zero FK crash)
        await h.Vouchers.DeleteDraftAsync(accrualDraft.Id);
        Assert.IsNull((await h.Db.PayrollSlips.SingleAsync(s => s.Id == slip1.Id)).VoucherId);

        // Re-generate and post accrual draft -> now officially issued and visible ONLY to own employee
        var accrualDraft2 = await payrollService.GenerateAccrualVoucherDraftAsync("2026-12", h.CheckerUser.Id);
        var postedAccrual = await h.Vouchers.PostVoucherAsync(accrualDraft2.Id, h.CheckerUser.Id);
        Assert.AreEqual(15000m, postedAccrual.Entries.Single(e => e.Account.Code == StandardAccountCodes.ProjectFulfillmentCost).Amount);
        Assert.AreEqual(28800m, postedAccrual.Entries.Single(e => e.Account.Code == StandardAccountCodes.AdministrativeExpenses).Amount);
        Assert.AreEqual(43800m, postedAccrual.Entries.Single(e => e.Account.Code == StandardAccountCodes.EmployeePayrollPayable).Amount);

        var jimmySlips = await payrollService.ListMySlipsAsync(h.MakerUser.Id);
        Assert.HasCount(1, jimmySlips);
        Assert.AreEqual(slip1.Id, jimmySlips[0].Id);

        // Generate and post Template 3 Payout Draft: Dr 2211 35,000 / Cr 1002 27,300 + Cr 222103 2,400 + Cr 2241 5,300
        var payoutDraft = await payrollService.GeneratePayoutVoucherDraftAsync("2026-12", new DateOnly(2026, 12, 31), h.CheckerUser.Id);
        var postedPayout = await h.Vouchers.PostVoucherAsync(payoutDraft.Id, h.CheckerUser.Id);
        Assert.AreEqual(35000m, postedPayout.Entries.Single(e => e.Account.Code == StandardAccountCodes.EmployeePayrollPayable).Amount);
        Assert.AreEqual(27300m, postedPayout.Entries.Single(e => e.Account.Code == StandardAccountCodes.Bank).Amount);
        Assert.AreEqual(2400m, postedPayout.Entries.Single(e => e.Account.Code == StandardAccountCodes.PersonalIncomeTaxPayable).Amount);
        Assert.AreEqual(5300m, postedPayout.Entries.Single(e => e.Account.Code == StandardAccountCodes.OtherPayables).Amount);

        // Duplicate payout in the same period is strictly blocked
        var dupPayoutEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            payrollService.GeneratePayoutVoucherDraftAsync("2026-12", new DateOnly(2026, 12, 31), h.CheckerUser.Id));
        Assert.AreEqual("DuplicatePayrollPayout", dupPayoutEx.Code);

        // Generate and post Employer + Employee Social Security & Housing Fund Remittance Draft:
        // Dr 2211 8,800 (4k+1k+3k+0.8k) + Dr 2241 5,300 (2k+1k+1.5k+0.8k) / Cr 1002 14,100 -> 2211 balance clears cleanly to 0!
        var benefitsDraft = await payrollService.GenerateBenefitsRemittanceDraftAsync("2026-12", new DateOnly(2026, 12, 31), h.CheckerUser.Id);
        await h.Vouchers.PostVoucherAsync(benefitsDraft.Id, h.CheckerUser.Id);
        var tb = await h.TrialBalance.GetTrialBalanceAsync("2026-12");
        Assert.AreEqual(0m, tb.Rows.Single(r => r.AccountCode == StandardAccountCodes.EmployeePayrollPayable).EndingBalance);

        // Duplicate remittance blocked when no additional slips exist
        var dupBenefitsEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            payrollService.GenerateBenefitsRemittanceDraftAsync("2026-12", new DateOnly(2026, 12, 31), h.CheckerUser.Id));
        Assert.AreEqual("DuplicateBenefitsRemittance", dupBenefitsEx.Code);

        // Mid-month supplemental slip: adding a 3rd slip in 2026-12 allows incremental accrual, payout, and benefits remittance!
        await payrollService.CreateSlipAsync(new CreatePayrollSlipRequest(
            "2026-12", null, "Late Hire Bob", 10000m, 1000m, 500m, 300m, 2000m, 500m, "[]"));
        var suppAccrual = await payrollService.GenerateAccrualVoucherDraftAsync("2026-12", h.CheckerUser.Id);
        await h.Vouchers.PostVoucherAsync(suppAccrual.Id, h.CheckerUser.Id);

        var suppPayout = await payrollService.GeneratePayoutVoucherDraftAsync("2026-12", new DateOnly(2026, 12, 31), h.CheckerUser.Id);
        Assert.AreEqual(10000m, suppPayout.Entries.Single(e => e.Account.Code == StandardAccountCodes.EmployeePayrollPayable).Amount);
        await h.Vouchers.PostVoucherAsync(suppPayout.Id, h.CheckerUser.Id);

        var suppBenefits = await payrollService.GenerateBenefitsRemittanceDraftAsync("2026-12", new DateOnly(2026, 12, 31), h.CheckerUser.Id);
        Assert.AreEqual(2500m, suppBenefits.Entries.Single(e => e.Account.Code == StandardAccountCodes.EmployeePayrollPayable).Amount);
        await h.Vouchers.PostVoucherAsync(suppBenefits.Id, h.CheckerUser.Id);

        var tbAfterSupp = await h.TrialBalance.GetTrialBalanceAsync("2026-12");
        Assert.AreEqual(0m, tbAfterSupp.Rows.Single(r => r.AccountCode == StandardAccountCodes.EmployeePayrollPayable).EndingBalance);

        // Reversing payroll accrual (on a fresh period) cleanly unbinds PayrollSlip.VoucherId & IssuedAtUtc so payroll can be re-accrued
        var janSlip = await payrollService.CreateSlipAsync(new CreatePayrollSlipRequest(
            "2027-01", h.MakerUser.Id, "Jimmy PM", 10000m, 0m, 0m, 0m, 0m, 0m, "[]"));
        var janAccrual = await payrollService.GenerateAccrualVoucherDraftAsync("2027-01", h.CheckerUser.Id);
        await h.Vouchers.PostVoucherAsync(janAccrual.Id, h.CheckerUser.Id);
        await h.Vouchers.ReverseVoucherAsync(janAccrual.Id, new DateOnly(2027, 1, 31), "Wrong salary amount", h.CheckerUser.Id);
        var unboundSlip = await h.Db.PayrollSlips.SingleAsync(s => s.Id == janSlip.Id);
        Assert.IsNull(unboundSlip.VoucherId);
        Assert.IsNull(unboundSlip.IssuedAtUtc);
    }

    [TestMethod]
    public async Task CapitalizationSplitRounding_BalancesStrictlyToExactCreditTotal_AndRejectsClosedPeriodSlip()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        var pmService = new ProjectManagementService(h.Db, h.GlobalSettings);
        var payrollService = new PayrollService(h.Db, h.CoaSeeder, h.Vouchers);

        var p1 = await pmService.CreateProjectAsync(new UpsertProjectTagRequest("PRJ-R1", "Round 1", null, ProjectStage.Won, null, null, h.MakerUser.Id, null, null));
        var p2 = await pmService.CreateProjectAsync(new UpsertProjectTagRequest("PRJ-R2", "Round 2", null, ProjectStage.Won, null, null, h.MakerUser.Id, null, null));
        var p3 = await pmService.CreateProjectAsync(new UpsertProjectTagRequest("PRJ-R3", "Round 3", null, ProjectStage.Won, null, null, h.MakerUser.Id, null, null));

        // Case 1: 100.01m split 0.5 / 0.5 (raw rounding 50.01 + 50.01 = 100.02 -> negative remainder -0.01 must be reconciled!)
        await payrollService.CreateSlipAsync(new CreatePayrollSlipRequest(
            "2026-10", null, "Emp Half", 100.01m, 0m, 0m, 0m, 0m, 0m,
            $"[{{\"projectTagId\":{p1.Id},\"ratio\":0.5}},{{\"projectTagId\":{p2.Id},\"ratio\":0.5}}]"));
        var draft1 = await payrollService.GenerateAccrualVoucherDraftAsync("2026-10", h.CheckerUser.Id);
        Assert.AreEqual(100.01m, draft1.Entries.Where(e => e.Direction == EntryDirection.Debit).Sum(e => e.Amount));
        Assert.AreEqual(100.01m, draft1.Entries.Where(e => e.Direction == EntryDirection.Credit).Sum(e => e.Amount));
        Assert.IsTrue(draft1.Entries.All(e => e.Amount > 0m));
        var posted1 = await h.Vouchers.PostVoucherAsync(draft1.Id, h.CheckerUser.Id);
        Assert.AreEqual(VoucherStatus.Posted, posted1.Status);

        // Case 2: 100.01m split 0.3334 / 0.3333 / 0.3333 (raw rounding 33.34 + 33.33 + 33.33 = 100.00 -> positive remainder +0.01)
        await payrollService.CreateSlipAsync(new CreatePayrollSlipRequest(
            "2026-11", null, "Emp Thirds", 100.01m, 0m, 0m, 0m, 0m, 0m,
            $"[{{\"projectTagId\":{p1.Id},\"ratio\":0.3334}},{{\"projectTagId\":{p2.Id},\"ratio\":0.3333}},{{\"projectTagId\":{p3.Id},\"ratio\":0.3333}}]"));
        var draft2 = await payrollService.GenerateAccrualVoucherDraftAsync("2026-11", h.CheckerUser.Id);
        Assert.AreEqual(100.01m, draft2.Entries.Where(e => e.Direction == EntryDirection.Debit).Sum(e => e.Amount));
        Assert.AreEqual(100.01m, draft2.Entries.Where(e => e.Direction == EntryDirection.Credit).Sum(e => e.Amount));
        Assert.IsTrue(draft2.Entries.All(e => e.Amount > 0m));
        var posted2 = await h.Vouchers.PostVoucherAsync(draft2.Id, h.CheckerUser.Id);
        Assert.AreEqual(VoucherStatus.Posted, posted2.Status);

        // Case 3: Creating a payroll slip in a closed period is blocked early before inserting an orphan slip
        await h.Vouchers.ClosePeriodAsync("2026-10", h.CheckerUser.Id);
        var closedEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            payrollService.CreateSlipAsync(new CreatePayrollSlipRequest("2026-10", null, "Orphan Emp", 5000m, 0m, 0m, 0m, 0m, 0m, "[]")));
        Assert.AreEqual("PeriodClosed", closedEx.Code);
    }
}
