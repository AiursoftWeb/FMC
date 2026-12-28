using Aiursoft.FMC.Authorization;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Models.OpenBalancesViewModels;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Controllers;

[Authorize(Policy = AppPermissionNames.CanViewProjectFinance)]
[LimitPerMin]
public class OpenBalancesController(
    TemplateDbContext db,
    ProjectFinanceQueryService financeQuery,
    IAuthorizationService authorizationService) : Controller
{
    [HttpGet]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Project Operations",
        CascadedLinksIcon = "briefcase",
        CascadedLinksOrder = 1,
        LinkText = "Receivables & Payables",
        LinkOrder = 2)]
    public async Task<IActionResult> Index(
        OpenBalanceKind kind = OpenBalanceKind.Receivables1122,
        int? projectTagId = null,
        bool overdueOnly = false,
        CancellationToken cancellationToken = default)
    {
        var items = await financeQuery.GetOpenBalancesAsync(kind, projectTagId, overdueOnly, cancellationToken);
        var projects = await db.ProjectTags
            .Where(p => !p.IsArchived)
            .OrderBy(p => p.Code)
            .Select(p => new ProjectOption(p.Id, p.Code, p.Name))
            .ToListAsync(cancellationToken);

        var canCreateDrafts = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanCreateVoucherDrafts)).Succeeded;

        return this.StackView(new OpenBalancesIndexViewModel
        {
            ActiveKind = kind,
            SelectedProjectTagId = projectTagId,
            OverdueOnly = overdueOnly,
            Items = items,
            Projects = projects,
            TotalOutstanding = items.Sum(x => x.OutstandingAmount),
            TotalOverdue = items.Where(x => x.IsOverdue).Sum(x => x.OutstandingAmount),
            CanCreateVoucherDrafts = canCreateDrafts
        });
    }
}
