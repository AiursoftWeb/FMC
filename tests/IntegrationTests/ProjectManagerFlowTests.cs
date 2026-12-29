using System.Net;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Tests.IntegrationTests;

[TestClass]
public class ProjectManagerFlowTests : TestBase
{
    [TestMethod]
    public async Task FullProjectManagerWorkflow_EndToEndOverHttp()
    {
        // Unauthenticated users are redirected to login
        var anonResp = await Http.GetAsync("/Projects/Index");
        Assert.AreEqual(HttpStatusCode.Found, anonResp.StatusCode);

        // Sign in as regular user without finance permissions -> Forbidden (403)
        await RegisterAndLoginAsync();
        var forbiddenResp = await Http.GetAsync("/Projects/Index");
        Assert.AreEqual(HttpStatusCode.Found, forbiddenResp.StatusCode);
        AssertRedirect(forbiddenResp, "/Error/Code403", exact: false);

        // Sign in as Admin (has all permissions)
        await LoginAsAdmin();

        // Seed opening bank balance via service so outbound payments pass AllowNegativeBalance guard
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var coa = scope.ServiceProvider.GetRequiredService<ChartOfAccountsSeeder>();
            var vouchers = scope.ServiceProvider.GetRequiredService<VoucherService>();
            var admin = await db.Users.SingleAsync(u => u.UserName == "admin");
            var accounts = await coa.GetByCodesAsync([StandardAccountCodes.Bank, StandardAccountCodes.PaidInCapital]);
            var openDraft = await vouchers.CreateDraftAsync(
                new CreateVoucherDraftRequest(
                    new DateOnly(2026, 11, 1),
                    "Opening bank capital",
                    VoucherSourceType.Manual,
                    [
                        new(accounts[StandardAccountCodes.Bank].Id, EntryDirection.Debit, 300000m),
                        new(accounts[StandardAccountCodes.PaidInCapital].Id, EntryDirection.Credit, 300000m)
                    ]),
                admin.Id);
            await vouchers.PostVoucherAsync(openDraft.Voucher.Id, admin.Id);
        }

        // 1. Create a project tag over HTTP
        var createProjResp = await PostForm("/Projects/Create", new Dictionary<string, string>
        {
            ["Code"] = "PRJ-JIMMY-01",
            ["Name"] = "ERP Light Rollout",
            ["ColorHex"] = "#2563eb",
            ["Stage"] = ProjectStage.Won.ToString(),
            ["CustomerName"] = "Northwind Tech",
            ["ExternalContractNo"] = "NW-2026-09",
            ["ContractAmount"] = "120000",
            ["SpendingCap"] = "40000"
        });
        Assert.AreEqual(HttpStatusCode.Found, createProjResp.StatusCode);
        var dashboardUrl = createProjResp.Headers.Location!.OriginalString;
        Assert.Contains("/Projects/Dashboard/", dashboardUrl);
        var projectId = int.Parse(dashboardUrl.Split('/').Last());

        // 2. Add baseline budget line and lock baseline
        var addLineResp = await PostForm($"/Projects/AddBudgetLine/{projectId}", new Dictionary<string, string>
        {
            ["Category"] = BudgetCategory.Hardware.ToString(),
            ["ItemName"] = "Edge Server",
            ["PlannedQuantity"] = "2",
            ["PlannedUnitPrice"] = "15000"
        }, tokenUrl: dashboardUrl);
        Assert.AreEqual(HttpStatusCode.Found, addLineResp.StatusCode);

        var lockResp = await PostForm($"/Projects/LockBaseline/{projectId}", new Dictionary<string, string>(), tokenUrl: dashboardUrl);
        Assert.AreEqual(HttpStatusCode.Found, lockResp.StatusCode);

        // 3. Create project revenue voucher via Quick Template & Post it
        var createRevResp = await PostForm("/Vouchers/CreateFromTemplate", new Dictionary<string, string>
        {
            ["Template"] = VoucherTemplateKind.ProjectRevenueRecognition.ToString(),
            ["VoucherDate"] = "2026-12-01",
            ["Amount"] = "80000",
            ["Summary"] = "Phase 1 delivery milestone",
            ["ProjectTagId"] = projectId.ToString(),
            ["Counterparty"] = "Northwind Tech",
            ["InvoiceNo"] = "INV-NW-01",
            ["DueDate"] = "2026-12-10"
        });
        Assert.AreEqual(HttpStatusCode.Found, createRevResp.StatusCode);
        var voucherUrl = createRevResp.Headers.Location!.OriginalString;
        Assert.Contains("/Vouchers/Details/", voucherUrl);
        var voucherId = int.Parse(voucherUrl.Split('/').Last());

        var postResp = await PostForm($"/Vouchers/Post/{voucherId}", new Dictionary<string, string>(), tokenUrl: voucherUrl);
        Assert.AreEqual(HttpStatusCode.Found, postResp.StatusCode);

        // 4. Verify Portfolio, Project Dashboard, OpenBalances (Receivables), Vouchers, and Assets all render cleanly with real figures
        var portfolioHtml = await (await Http.GetAsync("/Projects/Index")).Content.ReadAsStringAsync();
        Assert.Contains("PRJ-JIMMY-01", portfolioHtml);
        Assert.Contains("80,000.00", portfolioHtml);

        var dashHtml = await (await Http.GetAsync(dashboardUrl)).Content.ReadAsStringAsync();
        Assert.Contains("ERP Light Rollout", dashHtml);
        Assert.Contains("30,000.00", dashHtml); // Locked baseline (2 * 15,000)
        Assert.Contains("80,000.00", dashHtml); // Recognized revenue & AR

        var arHtml = await (await Http.GetAsync($"/OpenBalances/Index?kind={OpenBalanceKind.Receivables1122}&projectTagId={projectId}")).Content.ReadAsStringAsync();
        Assert.Contains("Northwind Tech", arHtml);
        Assert.Contains("INV-NW-01", arHtml);

        // 5. Register hardware & capitalize as fixed asset
        var hwBuyResp = await PostForm("/Vouchers/CreateFromTemplate", new Dictionary<string, string>
        {
            ["Template"] = VoucherTemplateKind.HardwarePurchaseToInventory.ToString(),
            ["VoucherDate"] = "2026-12-02",
            ["Amount"] = "16000",
            ["Summary"] = "Buy server into inventory",
            ["ProjectTagId"] = projectId.ToString(),
            ["Counterparty"] = "Dell China"
        });
        var hwVoucherId = int.Parse(hwBuyResp.Headers.Location!.OriginalString.Split('/').Last());
        await PostForm($"/Vouchers/Post/{hwVoucherId}", new Dictionary<string, string>(), tokenUrl: $"/Vouchers/Details/{hwVoucherId}");

        var regAssetResp = await PostForm("/Assets/Register", new Dictionary<string, string>
        {
            ["Name"] = "Edge Server",
            ["SpecOrSerial"] = "DELL-01",
            ["Quantity"] = "1",
            ["UnitCost"] = "16000",
            ["PurchaseVoucherId"] = hwVoucherId.ToString(),
            ["ProjectTagId"] = projectId.ToString()
        }, tokenUrl: "/Assets/Index");
        Assert.AreEqual(HttpStatusCode.Found, regAssetResp.StatusCode);

        var assetsHtml = await (await Http.GetAsync("/Assets/Index")).Content.ReadAsStringAsync();
        Assert.Contains("Edge Server", assetsHtml);
        Assert.Contains("DELL-01", assetsHtml);

        // 6. Verify Statutory Reports, Compliance Export (.xlsx & .zip), Executive Cash Runway, and Payroll Views render cleanly
        var tbResp = await Http.GetAsync("/Reports/TrialBalance?period=2026-12");
        tbResp.EnsureSuccessStatusCode();
        Assert.Contains("Trial Balance Verified", await tbResp.Content.ReadAsStringAsync());

        var isResp = await Http.GetAsync("/Reports/IncomeStatement?period=2026-12");
        isResp.EnsureSuccessStatusCode();
        Assert.Contains("80,000.00", await isResp.Content.ReadAsStringAsync());

        var bsResp = await Http.GetAsync("/Reports/BalanceSheet?period=2026-12");
        bsResp.EnsureSuccessStatusCode();
        Assert.Contains("Accounting Equation Verified", await bsResp.Content.ReadAsStringAsync());

        var journalResp = await Http.GetAsync("/Reports/Journal?startPeriod=2026-12&endPeriod=2026-12");
        journalResp.EnsureSuccessStatusCode();

        var xlsxResp = await Http.GetAsync("/Reports/ExportExcel?startPeriod=2026-12&endPeriod=2026-12");
        xlsxResp.EnsureSuccessStatusCode();
        Assert.AreEqual("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", xlsxResp.Content.Headers.ContentType?.MediaType);
        Assert.IsGreaterThan(0, (await xlsxResp.Content.ReadAsByteArrayAsync()).Length);

        var zipResp = await Http.GetAsync("/Reports/ExportAttachmentsZip?startPeriod=2026-12&endPeriod=2026-12");
        zipResp.EnsureSuccessStatusCode();
        Assert.AreEqual("application/zip", zipResp.Content.Headers.ContentType?.MediaType);

        var execResp = await Http.GetAsync("/Executive/Index?period=2026-12");
        execResp.EnsureSuccessStatusCode();
        Assert.Contains("Executive Decision", await execResp.Content.ReadAsStringAsync());

        var payrollAdminResp = await Http.GetAsync("/Payroll/Index?period=2026-12");
        payrollAdminResp.EnsureSuccessStatusCode();
        Assert.Contains("Confidential Payroll Slips", await payrollAdminResp.Content.ReadAsStringAsync());

        var mySlipsResp = await Http.GetAsync("/Payroll/MySlips");
        mySlipsResp.EnsureSuccessStatusCode();

        var accountsResp = await Http.GetAsync("/Accounts/Index");
        accountsResp.EnsureSuccessStatusCode();
        var accountsHtml = await accountsResp.Content.ReadAsStringAsync();
        Assert.Contains("222101", accountsHtml);
        Assert.Contains("222103", accountsHtml);
    }
}
