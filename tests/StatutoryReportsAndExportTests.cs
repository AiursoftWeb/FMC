using System.IO.Compression;
using System.Xml.Linq;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.FMC.Services.Reports;

namespace Aiursoft.FMC.Tests;

[TestClass]
public class StatutoryReportsAndExportTests
{
    [TestMethod]
    public async Task StatutoryStatementsBalance_ProfitClosingAndWipCarryForwardWork_AndComplianceExportsAreValid()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(300000m, new DateOnly(2026, 11, 1));

        var pmService = new ProjectManagementService(h.Db, h.GlobalSettings);
        var statutory = new StatutoryReportsService(h.Db);
        var closing = new PeriodClosingService(h.Db, h.CoaSeeder, h.Vouchers);
        var exporter = new ComplianceExportService(h.Db, h.TrialBalance, statutory, h.Storage);

        var project = await pmService.CreateProjectAsync(new UpsertProjectTagRequest(
            "PRJ-STAT-01", "Statutory Audit Project", "#2563eb", ProjectStage.Won, "Audit Corp", "SC-01", h.MakerUser.Id, 100000m, null));

        // 1. Book WIP project cost (4001: 30,000) via SupplierInvoiceOffset
        var wipDraft = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.SupplierInvoiceOffset,
                new DateOnly(2026, 12, 5),
                30000m,
                "=SUM(A1:A2) Vendor delivery", // Formula-like summary to verify XLSX formula injection sanitization
                ProjectTagId: project.Id,
                Counterparty: "Vendor A",
                InvoiceNo: "INV-V-01"),
            h.MakerUser.Id);

        // Attach a PDF invoice to verify ZIP archive layout YYYY-MM/<WordNo>/<FileName>
        var pdfBytes = "%PDF-1.4\nSAMPLE-INVOICE"u8.ToArray();
        string pdfPath;
        await using (var ms = new MemoryStream(pdfBytes))
        {
            pdfPath = await h.Storage.SaveFromStream($"{VoucherService.GetVoucherVaultSubfolder(wipDraft.Voucher.Id)}/vendor-inv.pdf", ms, isVault: true);
        }
        await h.Vouchers.AttachFileToDraftAsync(wipDraft.Voucher.Id, "vendor-inv.pdf", pdfPath, AttachmentKind.Invoice);
        var postedWip = await h.Vouchers.PostVoucherAsync(wipDraft.Voucher.Id, h.CheckerUser.Id);

        // 2. Carry forward 4001 WIP -> 5401 COGS
        var cogsDraft = await closing.GenerateProjectCogsCarryForwardDraftAsync(project.Id, new DateOnly(2026, 12, 20), h.CheckerUser.Id);
        Assert.IsNotNull(cogsDraft);
        await h.Vouchers.PostVoucherAsync(cogsDraft.Id, h.CheckerUser.Id);

        // 3. Recognize revenue (5001: 80,000) & selling expense (5601: 5,000)
        var revDraft = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.ProjectRevenueRecognition,
                new DateOnly(2026, 12, 22),
                80000m,
                "Project delivery revenue",
                ProjectTagId: project.Id,
                Counterparty: "Audit Corp",
                InvoiceNo: "AR-STAT-01"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(revDraft.Voucher.Id, h.CheckerUser.Id);

        var expDraft = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.PreSalesReimbursement,
                new DateOnly(2026, 12, 25),
                5000m,
                "Client travel",
                ProjectTagId: project.Id),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(expDraft.Voucher.Id, h.CheckerUser.Id);

        // 4. Add a confidential payroll voucher with attachment to ensure non-payroll exports exclude it
        var accounts = await h.CoaSeeder.GetByCodesAsync([StandardAccountCodes.AdministrativeExpenses, StandardAccountCodes.EmployeePayrollPayable]);
        var payrollDraft = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 26),
                "Confidential Dec Payroll",
                VoucherSourceType.Payroll,
                [
                    new(accounts[StandardAccountCodes.AdministrativeExpenses].Id, EntryDirection.Debit, 10000m),
                    new(accounts[StandardAccountCodes.EmployeePayrollPayable].Id, EntryDirection.Credit, 10000m)
                ]),
            h.CheckerUser.Id);
        string payAttPath;
        await using (var ms = new MemoryStream("SECRET-PAYROLL"u8.ToArray()))
        {
            payAttPath = await h.Storage.SaveFromStream($"{VoucherService.GetVoucherVaultSubfolder(payrollDraft.Voucher.Id)}/payroll.pdf", ms, isVault: true);
        }
        await h.Vouchers.AttachFileToDraftAsync(payrollDraft.Voucher.Id, "payroll.pdf", payAttPath, AttachmentKind.Other);
        await h.Vouchers.PostVoucherAsync(payrollDraft.Voucher.Id, h.CheckerUser.Id);

        // Verify Income Statement (80,000 rev - 30,000 COGS - 5,000 selling - 10,000 admin = 35,000 net profit)
        var income = await statutory.GetIncomeStatementAsync("2026-12");
        Assert.AreEqual(80000m, income.PeriodOperatingRevenue);
        Assert.AreEqual(35000m, income.PeriodNetProfit);
        Assert.AreEqual(35000m, income.YtdNetProfit);

        // Verify Balance Sheet holds Assets == Liabilities + Equity BEFORE closing P&L
        var bsBefore = await statutory.GetBalanceSheetAsync("2026-12");
        Assert.IsTrue(bsBefore.IsBalanced);
        Assert.AreEqual(bsBefore.TotalAssets, bsBefore.TotalLiabilitiesAndEquity);
        Assert.AreEqual(335000m, bsBefore.TotalEquity); // 300k capital + 35k unclosed net profit

        // Verify P&L Closing Draft moves 35,000 net profit cleanly into 3103 本年利润 and Balance Sheet stays balanced
        var closeDraft = await closing.GenerateProfitClosingDraftAsync("2026-12", h.CheckerUser.Id);
        Assert.IsNotNull(closeDraft);
        await h.Vouchers.PostVoucherAsync(closeDraft.Id, h.CheckerUser.Id);

        // CRITICAL: After P&L closing, Income Statement MUST STILL show pre-closing figures (never zeroed out!)
        var incomeAfterClose = await statutory.GetIncomeStatementAsync("2026-12");
        Assert.AreEqual(80000m, incomeAfterClose.PeriodOperatingRevenue);
        Assert.AreEqual(35000m, incomeAfterClose.PeriodNetProfit);
        Assert.AreEqual(35000m, incomeAfterClose.YtdNetProfit);

        // Year-end profit distribution 3103 -> 3104 keeps Balance Sheet strictly balanced
        var yearEndDraft = await closing.GenerateYearEndProfitDistributionDraftAsync(2026, h.CheckerUser.Id);
        Assert.IsNotNull(yearEndDraft);
        await h.Vouchers.PostVoucherAsync(yearEndDraft.Id, h.CheckerUser.Id);

        var bsAfter = await statutory.GetBalanceSheetAsync("2026-12");
        Assert.IsTrue(bsAfter.IsBalanced);
        Assert.AreEqual(335000m, bsAfter.TotalEquity);

        // Verify AR/Unearned reclassification: customer overpayment on 1122 reclassifies to 2203 (liability) instead of negative AR
        var overpay = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.CustomerCollection, new DateOnly(2026, 12, 28), 10000m, "Customer upfront overpayment", Counterparty: "Prepay Customer"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(overpay.Voucher.Id, h.CheckerUser.Id);

        // Verify empty-counterparty 1123 (prepaid rent) does NOT net against empty-counterparty 2202
        var prepaidRent = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(VoucherTemplateKind.PrepaidRentUpfront, new DateOnly(2026, 12, 29), 6000m, "Prepaid rent no counterparty"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(prepaidRent.Voucher.Id, h.CheckerUser.Id);

        var bsReclass = await statutory.GetBalanceSheetAsync("2026-12");
        Assert.IsTrue(bsReclass.IsBalanced);
        Assert.AreEqual(80000m, bsReclass.AssetLines.Single(l => l.Code == "1122").EndingBalance);
        Assert.AreEqual(6000m, bsReclass.AssetLines.Single(l => l.Code == "1123").EndingBalance);
        Assert.AreEqual(30000m, bsReclass.LiabilityLines.Single(l => l.Code == "2202").EndingBalance);
        Assert.AreEqual(10000m, bsReclass.LiabilityLines.Single(l => l.Code == "2203").EndingBalance);

        // Verify Excel (.xlsx) workbook structure, 4 worksheets, formula injection neutralization, and redacted payroll reconciliation
        var xlsxBytes = await exporter.ExportComplianceWorkbookAsync("2026-12", "2026-12", includeConfidentialPayroll: false);
        using (var xlsxStream = new MemoryStream(xlsxBytes))
        using (var xlsxZip = new ZipArchive(xlsxStream, ZipArchiveMode.Read))
        {
            Assert.IsNotNull(xlsxZip.GetEntry("xl/workbook.xml"));
            Assert.IsNotNull(xlsxZip.GetEntry("xl/worksheets/sheet1.xml"));
            Assert.IsNotNull(xlsxZip.GetEntry("xl/worksheets/sheet2.xml"));
            Assert.IsNotNull(xlsxZip.GetEntry("xl/worksheets/sheet3.xml"));
            Assert.IsNotNull(xlsxZip.GetEntry("xl/worksheets/sheet4.xml"));

            using var sheet1Reader = new StreamReader(xlsxZip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            var sheet1Xml = XDocument.Parse(await sheet1Reader.ReadToEndAsync());
            var textValues = sheet1Xml.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value).ToList();
            Assert.IsTrue(textValues.Contains("'=SUM(A1:A2) Vendor delivery"));
            Assert.IsFalse(textValues.Any(v => v.Contains("Confidential Dec Payroll", StringComparison.Ordinal)));
            Assert.IsTrue(textValues.Contains("Aggregated Payroll Entry (Confidential)"));
        }

        // Verify Attachments (.zip) layout YYYY-MM/<WordNo>/<OriginalFileName> and confidential payroll exclusion
        var zipBytes = await exporter.ExportAttachmentsArchiveAsync("2026-12", "2026-12", includeConfidentialPayroll: false);
        using var zipStream = new MemoryStream(zipBytes);
        using var attZip = new ZipArchive(zipStream, ZipArchiveMode.Read);
        var entryNames = attZip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains($"2026-12/{postedWip.WordNo}/vendor-inv.pdf", entryNames);
        Assert.IsFalse(entryNames.Any(n => n.EndsWith("payroll.pdf", StringComparison.OrdinalIgnoreCase)));
    }
}
