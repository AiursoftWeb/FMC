using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Assets;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;

namespace Aiursoft.FMC.Tests;

[TestClass]
public class ProjectFinanceQueryServiceTests
{
    [TestMethod]
    public async Task SingleLedgerDrivesProjectDashboard_OpenBalances_BudgetVariance_AndIsolatesPayroll()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(500000m, new DateOnly(2026, 11, 1));

        var pmService = new ProjectManagementService(h.Db);
        var queryService = new ProjectFinanceQueryService(h.Db, pmService);
        var assetService = new AssetRegisterService(h.Db, h.CoaSeeder, h.Vouchers);

        var project = await pmService.CreateProjectAsync(new UpsertProjectTagRequest(
            Code: "PRJ-CLOUD-01",
            Name: "Cloud Migration Phase 1",
            ColorHex: "#2563eb",
            Stage: ProjectStage.Won,
            CustomerName: "Contoso Ltd",
            ExternalContractNo: "SC-2026-888",
            ManagerUserId: h.MakerUser.Id,
            ContractAmount: 100000m,
            SpendingCap: 55000m));

        // 1. Three-layer budget: baseline -> lock -> forward revision
        var hwLine = await pmService.AddBudgetLineAsync(new CreateBudgetLineRequest(
            project.Id, BudgetCategory.Hardware, "GPU Server", 2m, 20000m));
        _ = await pmService.AddBudgetLineAsync(new CreateBudgetLineRequest(
            project.Id, BudgetCategory.Travel, "On-site Travel", 1m, 10000m));
        var lockedCount = await pmService.LockBaselineAsync(project.Id);
        Assert.AreEqual(2, lockedCount);

        // Editing locked baseline must be rejected
        var lockEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            pmService.UpdateUnlockedBudgetLineAsync(hwLine.Id, BudgetCategory.Hardware, "GPU Server", 2m, 25000m));
        Assert.AreEqual("BudgetBaselineLocked", lockEx.Code);

        // Append forecast revision (+5,000, new unit price 22,500)
        await pmService.AddBudgetRevisionAsync(
            new CreateBudgetRevisionRequest(hwLine.Id, new DateOnly(2026, 12, 1), 5000m, 22500m, "GPU market surge"),
            h.MakerUser.Id);

        // 2. Revenue recognition with overdue receivable (DueDate in the past)
        var pastDue = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-15);
        var revDraft = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.ProjectRevenueRecognition,
                new DateOnly(2026, 11, 20),
                60000m,
                "Phase 1 delivery revenue",
                ProjectTagId: project.Id,
                Counterparty: "Contoso Ltd",
                DueDate: pastDue,
                InvoiceNo: "AR-INV-01"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(revDraft.Voucher.Id, h.CheckerUser.Id);

        // Partial customer collection (25,000 collected, 35,000 overdue receivable remains)
        var colDraft = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.CustomerCollection,
                new DateOnly(2026, 11, 28),
                25000m,
                "Partial customer collection",
                ProjectTagId: project.Id,
                Counterparty: "Contoso Ltd",
                InvoiceNo: "AR-INV-01"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(colDraft.Voucher.Id, h.CheckerUser.Id);

        // 3. Supplier prepayment (1123: 15,000) -> Invoice offset (4001: 48,000 = 10,000 offset + 38,000 payable) -> Partial final pay (18,000)
        var prepay = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.SupplierPrepayment,
                new DateOnly(2026, 12, 1),
                15000m,
                "Supplier deposit",
                ProjectTagId: project.Id,
                Counterparty: "SuperMicro Vendor",
                InvoiceNo: "PO-SUP-01"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(prepay.Voucher.Id, h.CheckerUser.Id);

        var offset = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.SupplierInvoiceOffset,
                new DateOnly(2026, 12, 5),
                48000m,
                "Supplier hardware delivery invoice",
                ProjectTagId: project.Id,
                Counterparty: "SuperMicro Vendor",
                DueDate: DateOnly.FromDateTime(DateTime.UtcNow).AddDays(10),
                InvoiceNo: "PO-SUP-01",
                PrepaymentOffsetAmount: 10000m),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(offset.Voucher.Id, h.CheckerUser.Id);

        var finalPay = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.SupplierFinalPayment,
                new DateOnly(2026, 12, 8),
                18000m,
                "Supplier installment payment",
                ProjectTagId: project.Id,
                Counterparty: "SuperMicro Vendor",
                InvoiceNo: "PO-SUP-01"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(finalPay.Voucher.Id, h.CheckerUser.Id);

        // 4. Register hardware with actual unit cost 25,000 (>5% above forecast 22,500) to trigger Template 8 variance alert
        await assetService.RegisterInventoryItemAsync(new RegisterInventoryItemRequest(
            Name: "GPU Server",
            SpecOrSerial: "SN-GPU-01",
            Quantity: 2,
            UnitCost: 25000m,
            PurchaseVoucherId: offset.Voucher.Id,
            ProjectTagId: project.Id));

        // 5. Add a pending draft travel expense (10,000) that pushes posted + draft (48k + 10k = 58k) past SpendingCap (55k)
        // Must NOT hard-block creation!
        var pendingTravel = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.PreSalesReimbursement,
                new DateOnly(2026, 12, 12),
                10000m,
                "Pending travel draft",
                ProjectTagId: project.Id,
                ExpenseAccountCode: StandardAccountCodes.SellingExpenses),
            h.MakerUser.Id);
        Assert.AreEqual(VoucherStatus.Draft, pendingTravel.Voucher.Status);

        // 6. Seed confidential payroll slip and 2211 entry tagged with project to prove Invariant 7 isolation
        var accounts = await h.CoaSeeder.GetByCodesAsync([StandardAccountCodes.ProjectFulfillmentCost, StandardAccountCodes.EmployeePayrollPayable]);
        var payrollVoucher = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 15),
                "Dec confidential payroll",
                VoucherSourceType.Payroll,
                [
                    new(accounts[StandardAccountCodes.ProjectFulfillmentCost].Id, EntryDirection.Debit, 12000m, project.Id, Memo: "Aggregated project labor"),
                    new(accounts[StandardAccountCodes.EmployeePayrollPayable].Id, EntryDirection.Credit, 12000m, project.Id, Counterparty: "Alice Secret Salary")
                ]),
            h.CheckerUser.Id);
        await h.Vouchers.PostVoucherAsync(payrollVoucher.Voucher.Id, h.CheckerUser.Id);

        // Verify dashboard derived strictly from the single ledger
        var dashboard = await queryService.GetProjectDashboardAsync(project.Id);
        Assert.AreEqual(50000m, dashboard.BudgetBaseline);
        Assert.AreEqual(5000m, dashboard.BudgetRevisionDelta);
        Assert.AreEqual(55000m, dashboard.BudgetForecast);
        Assert.AreEqual(60000m, dashboard.RecognizedRevenue);
        Assert.AreEqual(60000m, dashboard.InvoicedTotal);       // Must NOT drop when customer pays 25,000!
        Assert.AreEqual(35000m, dashboard.OutstandingReceivable);
        Assert.AreEqual(35000m, dashboard.OverdueReceivable);
        Assert.AreEqual(25000m, dashboard.CashReceived);
        Assert.AreEqual(5000m, dashboard.PrepaymentOpen);       // 15,000 - 10,000
        Assert.AreEqual(20000m, dashboard.OutstandingPayable);  // 38,000 - 18,000
        Assert.AreEqual(33000m, dashboard.CashPaid);            // 15,000 + 18,000
        Assert.AreEqual(60000m, dashboard.ActualCost);          // 48,000 + 12,000 aggregated labor (draft 10k excluded from ActualCost)
        Assert.AreEqual(10000m, dashboard.PendingDraftCost);
        Assert.AreEqual(0m, dashboard.GrossMargin);             // 60,000 - 60,000
        Assert.AreEqual(-8000m, dashboard.CashNetFlow);         // 25,000 - 33,000

        // Verify anomalies: SpendingCapExceeded (60k > 55k), BudgetForecastOverrun (60k > 55k by 9.09%), HardwareUnitPriceVariance (25k vs 22.5k = 11.11%)
        Assert.IsTrue(dashboard.Anomalies.Any(a => a.Code == "SpendingCapExceeded"));
        Assert.IsTrue(dashboard.Anomalies.Any(a => a.Code == "BudgetForecastOverrun"));
        Assert.IsTrue(dashboard.Anomalies.Any(a => a.Code == "HardwareUnitPriceVariance"));

        // Verify Invariant 7: NO 2211 entry, NO payroll VoucherId, and NO individual salary counterparty leaked in any project trace
        var allTraces = dashboard.RevenueAndReceivableTraces
            .Concat(dashboard.ProcurementAndPayableTraces)
            .Concat(dashboard.CostAndExpenseTraces)
            .Concat(dashboard.DraftPreviewTraces)
            .ToList();
        Assert.IsFalse(allTraces.Any(t => t.AccountCode == StandardAccountCodes.EmployeePayrollPayable));
        Assert.IsFalse(allTraces.Any(t => string.Equals(t.Counterparty, "Alice Secret Salary", StringComparison.Ordinal)));
        Assert.IsFalse(allTraces.Any(t => t.VoucherId == payrollVoucher.Voucher.Id));
        Assert.IsTrue(dashboard.CostAndExpenseTraces.Any(t => t.IsAggregatedPayroll && t.VoucherId == 0 && t.Amount == 12000m));

        // Reversing a payroll voucher must NEVER leak the reversal into project traces and must reduce aggregated labor net to 0
        var payrollReversal = await h.Vouchers.ReverseVoucherAsync(
            payrollVoucher.Voucher.Id,
            new DateOnly(2026, 12, 16),
            "Correct payroll allocation",
            h.CheckerUser.Id);
        var afterPayrollRev = await queryService.GetProjectDashboardAsync(project.Id);
        Assert.IsFalse(afterPayrollRev.CostAndExpenseTraces.Any(t => t.VoucherId == payrollReversal.Id));
        Assert.IsFalse(afterPayrollRev.CostAndExpenseTraces.Any(t => t.IsAggregatedPayroll));
        Assert.AreEqual(48000m, afterPayrollRev.ActualCost);

        // Verify reversed cash receipt does NOT inflate CashReceived or CashPaid
        var mistakenReceipt = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.CustomerCollection, new DateOnly(2026, 12, 16), 5000m, "Mistaken receipt", ProjectTagId: project.Id, Counterparty: "Contoso Ltd", InvoiceNo: "AR-INV-01"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(mistakenReceipt.Voucher.Id, h.CheckerUser.Id);
        await h.Vouchers.ReverseVoucherAsync(mistakenReceipt.Voucher.Id, new DateOnly(2026, 12, 17), "Wrong bank amount", h.CheckerUser.Id);

        var afterReversal = await queryService.GetProjectDashboardAsync(project.Id);
        Assert.AreEqual(25000m, afterReversal.CashReceived);
        Assert.AreEqual(33000m, afterReversal.CashPaid);

        // Verify cross-project budget revision protection and ColorHex validation
        var secondProject = await pmService.CreateProjectAsync(new UpsertProjectTagRequest(
            "PRJ-OTHER", "Other Project", "#zzz123", ProjectStage.Lead, null, null, null, null, null));
        Assert.AreEqual("#3b7ddd", secondProject.ColorHex);
        var mismatchEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            pmService.AddBudgetRevisionAsync(
                new CreateBudgetRevisionRequest(hwLine.Id, new DateOnly(2026, 12, 18), -1000m, null, "Cross-project tamper"),
                h.MakerUser.Id,
                expectedProjectTagId: secondProject.Id));
        Assert.AreEqual("BudgetLineProjectMismatch", mismatchEx.Code);

        // Verify OpenBalances (1122 / 2202 / 1123)
        var overdueReceivables = await queryService.GetOpenBalancesAsync(OpenBalanceKind.Receivables1122, project.Id, overdueOnly: true);
        Assert.HasCount(1, overdueReceivables);
        Assert.AreEqual(35000m, overdueReceivables[0].OutstandingAmount);
        Assert.IsTrue(overdueReceivables[0].IsOverdue);

        var openPayables = await queryService.GetOpenBalancesAsync(OpenBalanceKind.Payables2202, project.Id);
        Assert.HasCount(1, openPayables);
        Assert.AreEqual(20000m, openPayables[0].OutstandingAmount);

        var openPrepayments = await queryService.GetOpenBalancesAsync(OpenBalanceKind.Prepayments1123, project.Id);
        Assert.HasCount(1, openPrepayments);
        Assert.AreEqual(5000m, openPrepayments[0].OutstandingAmount);

        // Verify Portfolio filter "Mine Only"
        var minePortfolio = await queryService.GetPortfolioAsync(currentUserId: h.MakerUser.Id, mineOnly: true);
        Assert.HasCount(1, minePortfolio);
        Assert.AreEqual(project.Code, minePortfolio[0].Code);
        Assert.IsGreaterThan(0, minePortfolio[0].AlertCount);

        var othersPortfolio = await queryService.GetPortfolioAsync(currentUserId: h.CheckerUser.Id, mineOnly: true);
        Assert.IsEmpty(othersPortfolio);
    }

    [TestMethod]
    public async Task CreateProjectAsync_AutoGeneratesSequentialCodeWhenOmitted_AndPreservesCodeOnBlankUpdate()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        var pmService = new ProjectManagementService(h.Db);
        var year = ChinaCalendar.Today().Year;

        var first = await pmService.CreateProjectAsync(new UpsertProjectTagRequest(
            Code: null, Name: "Auto Project One", ColorHex: null, Stage: ProjectStage.Lead,
            CustomerName: "Client A", ExternalContractNo: null, ManagerUserId: h.MakerUser.Id, ContractAmount: 50000m, SpendingCap: null));
        var second = await pmService.CreateProjectAsync(new UpsertProjectTagRequest(
            Code: "   ", Name: "Auto Project Two", ColorHex: null, Stage: ProjectStage.Won,
            CustomerName: "Client B", ExternalContractNo: null, ManagerUserId: h.MakerUser.Id, ContractAmount: 80000m, SpendingCap: null));

        Assert.AreEqual($"PRJ-{year:D4}-0001", first.Code);
        Assert.AreEqual($"PRJ-{year:D4}-0002", second.Code);

        // Updating with blank code preserves existing code instead of clearing it
        var updated = await pmService.UpdateProjectAsync(first.Id, new UpsertProjectTagRequest(
            Code: "", Name: "Auto Project One Renamed", ColorHex: "#10b981", Stage: ProjectStage.Won,
            CustomerName: "Client A", ExternalContractNo: "EXT-01", ManagerUserId: h.MakerUser.Id, ContractAmount: 60000m, SpendingCap: 40000m));
        Assert.AreEqual($"PRJ-{year:D4}-0001", updated.Code);
        Assert.AreEqual("Auto Project One Renamed", updated.Name);
    }
}
