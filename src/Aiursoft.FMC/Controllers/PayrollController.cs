using System.Security.Claims;
using Aiursoft.FMC.Authorization;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Models.PayrollViewModels;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Payroll;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.FMC.Controllers;

[Authorize]
[LimitPerMin]
public class PayrollController(
    TemplateDbContext db,
    PayrollService payrollService,
    IAuthorizationService authorizationService,
    FinanceMessageLocalizer messageLocalizer,
    IStringLocalizer<PayrollController> localizer) : Controller
{
    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanViewConfidentialPayroll)]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Payroll",
        CascadedLinksIcon = "shield",
        CascadedLinksOrder = 5,
        LinkText = "Manage Payroll Slips",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(string? period = null, CancellationToken cancellationToken = default)
    {
        string normalized;
        try
        {
            normalized = StatutoryReportsService.NormalizePeriod(period);
        }
        catch (AccountingInvariantException)
        {
            normalized = ChinaCalendar.CurrentPeriod();
        }

        var slips = await payrollService.ListAllSlipsAsync(normalized, cancellationToken);
        var users = await db.Users
            .OrderBy(u => u.DisplayName)
            .Select(u => new PayrollUserOption(u.Id, u.DisplayName, u.Email))
            .ToListAsync(cancellationToken);
        var projects = await db.ProjectTags
            .Where(p => !p.IsArchived)
            .OrderBy(p => p.Code)
            .Select(p => new PayrollProjectOption(p.Id, p.Code, p.Name))
            .ToListAsync(cancellationToken);
        var canManage = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManagePayroll)).Succeeded;

        return this.StackView(new ManagePayrollViewModel
        {
            SelectedPeriod = normalized,
            Slips = slips,
            Users = users,
            Projects = projects,
            HasUnbookedSlips = slips.Any(s => s.VoucherId == null),
            CanManagePayroll = canManage
        });
    }

    [HttpGet]
    [RenderInNavBar(
        NavGroupName = "Personal",
        NavGroupOrder = 9998,
        CascadedLinksGroupName = "Payroll",
        CascadedLinksIcon = "wallet",
        CascadedLinksOrder = 2,
        LinkText = "My Payroll Slips",
        LinkOrder = 1)]
    public async Task<IActionResult> MySlips(CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        // Strict self-service isolation: returns only slips assigned to the signed-in user
        var mySlips = await payrollService.ListMySlipsAsync(userId, cancellationToken);
        return this.StackView(new MyPayrollViewModel { Slips = mySlips });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManagePayroll)]
    public async Task<IActionResult> CreateSlip(CreatePayrollSlipInput input, CancellationToken cancellationToken = default)
    {
        if (!ModelState.IsValid)
        {
            TempData["Error"] = localizer["Please provide valid employee name and salary amounts."].Value;
            return RedirectToAction(nameof(Index), new { period = input.AccountingPeriod });
        }

        try
        {
            await payrollService.CreateSlipAsync(
                new CreatePayrollSlipRequest(
                    input.AccountingPeriod,
                    input.EmployeeUserId,
                    input.EmployeeName,
                    input.GrossSalary,
                    input.SocialSecurityPersonal,
                    input.HousingFundPersonal,
                    input.IncomeTax,
                    input.CompanySocialSecurity,
                    input.CompanyHousingFund,
                    input.CapitalizationSplitJson),
                cancellationToken);
            TempData["Success"] = localizer["Confidential payroll slip saved."].Value;
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Index), new { period = input.AccountingPeriod });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManagePayroll)]
    public async Task<IActionResult> GenerateAccrualVoucher(string period, CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        try
        {
            var draft = await payrollService.GenerateAccrualVoucherDraftAsync(period, userId, cancellationToken);
            TempData["Success"] = localizer["Capitalized payroll accrual draft {0} created. Review and post in Vouchers.", draft.WordNo].Value;
            return RedirectToAction("Details", "Vouchers", new { id = draft.Id });
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
            return RedirectToAction(nameof(Index), new { period });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManagePayroll)]
    public async Task<IActionResult> GeneratePayoutVoucher(string period, DateOnly? payDate, CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        try
        {
            var draft = await payrollService.GeneratePayoutVoucherDraftAsync(period, payDate ?? ChinaCalendar.Today(), userId, cancellationToken);
            TempData["Success"] = localizer["Payroll disbursement draft {0} created. Review and post in Vouchers.", draft.WordNo].Value;
            return RedirectToAction("Details", "Vouchers", new { id = draft.Id });
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
            return RedirectToAction(nameof(Index), new { period });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManagePayroll)]
    public async Task<IActionResult> GenerateBenefitsRemittance(string period, DateOnly? payDate, CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        try
        {
            var draft = await payrollService.GenerateBenefitsRemittanceDraftAsync(period, payDate ?? ChinaCalendar.Today(), userId, cancellationToken);
            TempData["Success"] = localizer["Social security & housing fund remittance draft {0} created.", draft.WordNo].Value;
            return RedirectToAction("Details", "Vouchers", new { id = draft.Id });
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
            return RedirectToAction(nameof(Index), new { period });
        }
    }
}
