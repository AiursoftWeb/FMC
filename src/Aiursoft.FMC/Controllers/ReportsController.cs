using System.Security.Claims;
using Aiursoft.FMC.Authorization;
using Aiursoft.FMC.Models.ReportsViewModels;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Reports;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Aiursoft.FMC.Controllers;

[Authorize]
[LimitPerMin]
public class ReportsController(
    TrialBalanceService trialBalanceService,
    StatutoryReportsService statutoryReports,
    PeriodClosingService periodClosing,
    ComplianceExportService complianceExport,
    IAuthorizationService authorizationService,
    FinanceMessageLocalizer messageLocalizer,
    IStringLocalizer<ReportsController> localizer) : Controller
{
    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanViewStatutoryReports)]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Reports & Compliance",
        CascadedLinksIcon = "file-spreadsheet",
        CascadedLinksOrder = 3,
        LinkText = "Trial Balance",
        LinkOrder = 1)]
    public async Task<IActionResult> TrialBalance(string? period = null, CancellationToken cancellationToken = default)
    {
        var normalized = SafeNormalizePeriod(period);
        var report = await trialBalanceService.GetTrialBalanceAsync(normalized, cancellationToken);
        var canExport = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanExportCompliancePackage)).Succeeded;
        var canDraft = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanCreateVoucherDrafts)).Succeeded;

        return this.StackView(new TrialBalanceViewModel
        {
            Report = report,
            CanExport = canExport,
            CanCreateClosingDraft = canDraft
        });
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanViewStatutoryReports)]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Reports & Compliance",
        CascadedLinksIcon = "file-spreadsheet",
        CascadedLinksOrder = 3,
        LinkText = "Income Statement",
        LinkOrder = 2)]
    public async Task<IActionResult> IncomeStatement(string? period = null, CancellationToken cancellationToken = default)
    {
        var normalized = SafeNormalizePeriod(period);
        var report = await statutoryReports.GetIncomeStatementAsync(normalized, cancellationToken);
        var canExport = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanExportCompliancePackage)).Succeeded;
        var canDraft = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanCreateVoucherDrafts)).Succeeded;

        return this.StackView(new IncomeStatementViewModel
        {
            Report = report,
            CanExport = canExport,
            CanCreateClosingDraft = canDraft
        });
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanViewStatutoryReports)]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Reports & Compliance",
        CascadedLinksIcon = "file-spreadsheet",
        CascadedLinksOrder = 3,
        LinkText = "Balance Sheet",
        LinkOrder = 3)]
    public async Task<IActionResult> BalanceSheet(string? period = null, CancellationToken cancellationToken = default)
    {
        var normalized = SafeNormalizePeriod(period);
        var report = await statutoryReports.GetBalanceSheetAsync(normalized, cancellationToken);
        var canExport = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanExportCompliancePackage)).Succeeded;

        return this.StackView(new BalanceSheetViewModel
        {
            Report = report,
            CanExport = canExport
        });
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanViewStatutoryReports)]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Reports & Compliance",
        CascadedLinksIcon = "file-spreadsheet",
        CascadedLinksOrder = 3,
        LinkText = "Voucher Journal",
        LinkOrder = 4)]
    public async Task<IActionResult> Journal(
        string? startPeriod = null,
        string? endPeriod = null,
        CancellationToken cancellationToken = default)
    {
        var end = SafeNormalizePeriod(endPeriod);
        var start = string.IsNullOrWhiteSpace(startPeriod) ? end : SafeNormalizePeriod(startPeriod);
        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;
        var canExport = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanExportCompliancePackage)).Succeeded;

        var lines = await statutoryReports.GetVoucherJournalAsync(start, end, canViewPayroll, cancellationToken: cancellationToken);
        return this.StackView(new VoucherJournalViewModel
        {
            StartPeriod = start,
            EndPeriod = end,
            Lines = lines,
            TotalDebit = lines.Sum(l => l.DebitAmount),
            TotalCredit = lines.Sum(l => l.CreditAmount),
            CanExport = canExport
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanCreateVoucherDrafts)]
    public async Task<IActionResult> GenerateProfitClosingDraft(string period, CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        var normalized = SafeNormalizePeriod(period);
        try
        {
            var draft = await periodClosing.GenerateProfitClosingDraftAsync(normalized, userId, cancellationToken);
            if (draft is null)
            {
                TempData["Success"] = localizer["No unclosed profit or loss balances remain in period {0}.", normalized].Value;
                return RedirectToAction(nameof(IncomeStatement), new { period = normalized });
            }

            TempData["Success"] = localizer["Period-end P&L closing draft {0} created. Review and post in Vouchers.", draft.WordNo].Value;
            return RedirectToAction("Details", "Vouchers", new { id = draft.Id });
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
            return RedirectToAction(nameof(IncomeStatement), new { period = normalized });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanCreateVoucherDrafts)]
    public async Task<IActionResult> GenerateYearEndDistributionDraft(int year, CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        var decPeriod = $"{year:D4}-12";
        try
        {
            var draft = await periodClosing.GenerateYearEndProfitDistributionDraftAsync(year, userId, cancellationToken);
            if (draft is null)
            {
                TempData["Success"] = localizer["Account 3103 has zero balance to distribute for year {0}.", year].Value;
                return RedirectToAction(nameof(IncomeStatement), new { period = decPeriod });
            }

            TempData["Success"] = localizer["Year-end profit distribution draft {0} created.", draft.WordNo].Value;
            return RedirectToAction("Details", "Vouchers", new { id = draft.Id });
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
            return RedirectToAction(nameof(IncomeStatement), new { period = decPeriod });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanCreateVoucherDrafts)]
    public async Task<IActionResult> CarryForwardProjectCogs(int projectTagId, CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        try
        {
            var draft = await periodClosing.GenerateProjectCogsCarryForwardDraftAsync(projectTagId, ChinaCalendar.Today(), userId, cancellationToken);
            if (draft is null)
            {
                TempData["Success"] = localizer["This project has no remaining WIP balance on 4001 to carry forward."].Value;
                return RedirectToAction("Dashboard", "Projects", new { id = projectTagId });
            }

            TempData["Success"] = localizer["WIP-to-COGS carry-forward draft {0} created.", draft.WordNo].Value;
            return RedirectToAction("Details", "Vouchers", new { id = draft.Id });
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
            return RedirectToAction("Dashboard", "Projects", new { id = projectTagId });
        }
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanExportCompliancePackage)]
    public async Task<IActionResult> ExportExcel(
        string? startPeriod = null,
        string? endPeriod = null,
        CancellationToken cancellationToken = default)
    {
        var end = SafeNormalizePeriod(endPeriod);
        var start = string.IsNullOrWhiteSpace(startPeriod) ? end : SafeNormalizePeriod(startPeriod);
        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;

        var bytes = await complianceExport.ExportComplianceWorkbookAsync(start, end, canViewPayroll, cancellationToken);
        var fileName = start == end ? $"FMC-Compliance-{end}.xlsx" : $"FMC-Compliance-{start}_to_{end}.xlsx";
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanExportCompliancePackage)]
    public async Task<IActionResult> ExportAttachmentsZip(
        string? startPeriod = null,
        string? endPeriod = null,
        CancellationToken cancellationToken = default)
    {
        var end = SafeNormalizePeriod(endPeriod);
        var start = string.IsNullOrWhiteSpace(startPeriod) ? end : SafeNormalizePeriod(startPeriod);
        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;

        var bytes = await complianceExport.ExportAttachmentsArchiveAsync(start, end, canViewPayroll, cancellationToken);
        var fileName = start == end ? $"FMC-Attachments-{end}.zip" : $"FMC-Attachments-{start}_to_{end}.zip";
        return File(bytes, "application/zip", fileName);
    }

    private static string SafeNormalizePeriod(string? period)
    {
        try
        {
            return StatutoryReportsService.NormalizePeriod(period);
        }
        catch (AccountingInvariantException)
        {
            return ChinaCalendar.CurrentPeriod();
        }
    }
}
