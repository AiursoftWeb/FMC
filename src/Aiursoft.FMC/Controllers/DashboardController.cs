using System.Security.Claims;
using Aiursoft.FMC.Authorization;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Models.DashboardViewModels;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.FMC.Services.Reports;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Controllers;

[LimitPerMin]
public class DashboardController(
    TemplateDbContext db,
    ProjectFinanceQueryService projectFinanceQuery,
    VoucherService voucherService,
    ExecutiveReportService executiveReportService,
    IAuthorizationService authorizationService) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Home",
        CascadedLinksIcon = "home",
        CascadedLinksOrder = 1,
        LinkText = "Index",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(CancellationToken cancellationToken = default)
    {
        var currentPeriod = ChinaCalendar.CurrentPeriod();
        if (User.Identity?.IsAuthenticated != true)
        {
            return this.StackView(new IndexViewModel
            {
                IsAuthenticated = false,
                CurrentPeriod = currentPeriod
            });
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var canViewProjectFinance = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewProjectFinance)).Succeeded;
        var canManageProjects = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageProjects)).Succeeded;
        var canCreateDrafts = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanCreateVoucherDrafts)).Succeeded;
        var canPostVouchers = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanPostVouchers)).Succeeded;
        var canViewReports = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewStatutoryReports)).Succeeded;
        var canViewExecutive = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewExecutiveDashboard)).Succeeded;
        var canUseAgent = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanUseFinanceAgent)).Succeeded;
        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;

        IReadOnlyList<ProjectPortfolioItem> highlightProjects = [];
        var totalActiveProjects = 0;
        var managedProjectsCount = 0;
        var pendingDraftCount = 0;
        var pendingAiDraftCount = 0;
        var totalOpenReceivable = 0m;
        var totalOverdueReceivable = 0m;
        IReadOnlyList<Voucher> recentDrafts = [];

        if (canViewProjectFinance)
        {
            var portfolio = await projectFinanceQuery.GetPortfolioAsync(
                currentUserId: userId,
                mineOnly: false,
                includeArchived: false,
                cancellationToken: cancellationToken);
            totalActiveProjects = portfolio.Count;
            managedProjectsCount = portfolio.Count(p => !string.IsNullOrWhiteSpace(userId) && string.Equals(p.ManagerUserId, userId, StringComparison.Ordinal));
            highlightProjects = portfolio
                .OrderByDescending(p => !string.IsNullOrWhiteSpace(userId) && string.Equals(p.ManagerUserId, userId, StringComparison.Ordinal))
                .ThenByDescending(p => p.AlertCount)
                .ThenByDescending(p => p.OverdueReceivable)
                .Take(6)
                .ToList();

            var openReceivables = await projectFinanceQuery.GetOpenBalancesAsync(
                OpenBalanceKind.Receivables1122,
                projectTagId: null,
                overdueOnly: false,
                cancellationToken: cancellationToken);
            totalOpenReceivable = openReceivables.Sum(r => r.OutstandingAmount);
            totalOverdueReceivable = openReceivables.Where(r => r.IsOverdue).Sum(r => r.OutstandingAmount);

            var draftQuery = db.Vouchers.Where(v => v.Status == VoucherStatus.Draft);
            if (!canViewPayroll)
            {
                draftQuery = draftQuery.Where(v =>
                    v.SourceType != VoucherSourceType.Payroll &&
                    (v.ReversedVoucher == null || v.ReversedVoucher.SourceType != VoucherSourceType.Payroll) &&
                    !v.Entries.Any(e => e.Account.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable)));
            }

            pendingDraftCount = await draftQuery.CountAsync(cancellationToken);
            pendingAiDraftCount = await draftQuery.CountAsync(v => v.SourceType == VoucherSourceType.AiDraft, cancellationToken);
            recentDrafts = await voucherService.ListVouchersAsync(
                status: VoucherStatus.Draft,
                includeConfidentialPayroll: canViewPayroll,
                take: 6,
                cancellationToken: cancellationToken);
        }

        ExecutiveDashboardReport? executiveSummary = null;
        if (canViewExecutive)
        {
            executiveSummary = await executiveReportService.GetExecutiveDashboardAsync(currentPeriod, cancellationToken);
        }

        return this.StackView(new IndexViewModel
        {
            IsAuthenticated = true,
            CurrentPeriod = currentPeriod,
            CanViewProjectFinance = canViewProjectFinance,
            CanManageProjects = canManageProjects,
            CanCreateVoucherDrafts = canCreateDrafts,
            CanPostVouchers = canPostVouchers,
            CanViewStatutoryReports = canViewReports,
            CanViewExecutiveDashboard = canViewExecutive,
            CanUseFinanceAgent = canUseAgent,
            TotalActiveProjects = totalActiveProjects,
            ManagedProjectsCount = managedProjectsCount,
            PendingDraftCount = pendingDraftCount,
            PendingAiDraftCount = pendingAiDraftCount,
            TotalOpenReceivable = totalOpenReceivable,
            TotalOverdueReceivable = totalOverdueReceivable,
            ExecutiveSummary = executiveSummary,
            HighlightProjects = highlightProjects,
            RecentDraftVouchers = recentDrafts
        });
    }
}
