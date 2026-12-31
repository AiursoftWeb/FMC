using System.Security.Claims;
using Aiursoft.FMC.Authorization;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Models.ProjectsViewModels;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.FMC.Controllers;

[Authorize]
[LimitPerMin]
public class ProjectsController(
    TemplateDbContext db,
    ProjectManagementService projectManagement,
    ProjectFinanceQueryService projectFinanceQuery,
    IAuthorizationService authorizationService,
    FinanceMessageLocalizer messageLocalizer,
    IStringLocalizer<ProjectsController> localizer) : Controller
{
    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanViewProjectFinance)]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Project Operations",
        CascadedLinksIcon = "briefcase",
        CascadedLinksOrder = 1,
        LinkText = "Project Portfolio",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(
        bool mineOnly = false,
        ProjectStage? stage = null,
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var items = await projectFinanceQuery.GetPortfolioAsync(
            currentUserId: userId,
            mineOnly: mineOnly,
            stage: stage,
            search: search,
            cancellationToken: cancellationToken);

        var canManage = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageProjects)).Succeeded;
        var canDraft = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanCreateVoucherDrafts)).Succeeded;

        return this.StackView(new PortfolioViewModel
        {
            Projects = items,
            MineOnly = mineOnly,
            SelectedStage = stage,
            Search = search,
            CanManageProjects = canManage,
            CanCreateVoucherDrafts = canDraft
        });
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanViewProjectFinance)]
    public async Task<IActionResult> Dashboard(int id, CancellationToken cancellationToken = default)
    {
        try
        {
            var dashboard = await projectFinanceQuery.GetProjectDashboardAsync(id, cancellationToken);
            var canManage = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageProjects)).Succeeded;
            var canDraft = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanCreateVoucherDrafts)).Succeeded;
            var canPost = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanPostVouchers)).Succeeded;

            ViewData["AssistantProjectTagId"] = dashboard.ProjectTagId;
            ViewData["AssistantProjectTitle"] = $"{dashboard.Code} — {dashboard.Name}";

            return this.StackView(new ProjectDashboardViewModel
            {
                Dashboard = dashboard,
                CanManageProjects = canManage,
                CanCreateVoucherDrafts = canDraft,
                CanPostVouchers = canPost
            });
        }
        catch (AccountingInvariantException ex) when (ex.Code == "ProjectNotFound")
        {
            return NotFound();
        }
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanManageProjects)]
    public async Task<IActionResult> Create(CancellationToken cancellationToken = default)
    {
        var model = new UpsertProjectViewModel
        {
            ManagerUserId = User.FindFirstValue(ClaimTypes.NameIdentifier),
            AvailableManagers = await LoadManagersAsync(cancellationToken)
        };
        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageProjects)]
    public async Task<IActionResult> Create(UpsertProjectViewModel model, CancellationToken cancellationToken = default)
    {
        if (!ModelState.IsValid)
        {
            model.AvailableManagers = await LoadManagersAsync(cancellationToken);
            return this.StackView(model);
        }

        try
        {
            var created = await projectManagement.CreateProjectAsync(new UpsertProjectTagRequest(
                model.Code,
                model.Name,
                model.ColorHex,
                model.Stage,
                model.CustomerName,
                model.ExternalContractNo,
                model.ManagerUserId,
                model.ContractAmount,
                model.SpendingCap), cancellationToken);

            TempData["Success"] = localizer["Project created successfully."].Value;
            return RedirectToAction(nameof(Dashboard), new { id = created.Id });
        }
        catch (AccountingInvariantException ex)
        {
            ModelState.AddModelError(string.Empty, messageLocalizer.Localize(ex));
            model.AvailableManagers = await LoadManagersAsync(cancellationToken);
            return this.StackView(model);
        }
    }

    [HttpGet]
    [Authorize(Policy = AppPermissionNames.CanManageProjects)]
    public async Task<IActionResult> Edit(int id, CancellationToken cancellationToken = default)
    {
        var tag = await db.ProjectTags.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (tag is null)
        {
            return NotFound();
        }

        return this.StackView(new UpsertProjectViewModel
        {
            Id = tag.Id,
            Code = tag.Code,
            Name = tag.Name,
            ColorHex = tag.ColorHex,
            Stage = tag.Stage,
            CustomerName = tag.CustomerName,
            ExternalContractNo = tag.ExternalContractNo,
            ManagerUserId = tag.ManagerUserId,
            ContractAmount = tag.ContractAmount,
            SpendingCap = tag.SpendingCap,
            AvailableManagers = await LoadManagersAsync(cancellationToken)
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageProjects)]
    public async Task<IActionResult> Edit(int id, UpsertProjectViewModel model, CancellationToken cancellationToken = default)
    {
        model.Id = id;
        if (!ModelState.IsValid)
        {
            model.AvailableManagers = await LoadManagersAsync(cancellationToken);
            return this.StackView(model);
        }

        try
        {
            await projectManagement.UpdateProjectAsync(id, new UpsertProjectTagRequest(
                model.Code,
                model.Name,
                model.ColorHex,
                model.Stage,
                model.CustomerName,
                model.ExternalContractNo,
                model.ManagerUserId,
                model.ContractAmount,
                model.SpendingCap), cancellationToken);

            TempData["Success"] = localizer["Project updated successfully."].Value;
            return RedirectToAction(nameof(Dashboard), new { id });
        }
        catch (AccountingInvariantException ex)
        {
            ModelState.AddModelError(string.Empty, messageLocalizer.Localize(ex));
            model.AvailableManagers = await LoadManagersAsync(cancellationToken);
            return this.StackView(model);
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageProjects)]
    public async Task<IActionResult> AddBudgetLine(
        int id,
        AddBudgetLineInput input,
        CancellationToken cancellationToken = default)
    {
        if (!ModelState.IsValid)
        {
            TempData["Error"] = localizer["Please enter a valid item name, positive quantity, and positive unit price."].Value;
            return RedirectToAction(nameof(Dashboard), new { id });
        }

        try
        {
            await projectManagement.AddBudgetLineAsync(
                new CreateBudgetLineRequest(id, input.Category, input.ItemName, input.PlannedQuantity, input.PlannedUnitPrice),
                cancellationToken);
            TempData["Success"] = localizer["Baseline budget line added."].Value;
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Dashboard), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageProjects)]
    public async Task<IActionResult> LockBaseline(int id, CancellationToken cancellationToken = default)
    {
        var count = await projectManagement.LockBaselineAsync(id, cancellationToken);
        TempData["Success"] = count > 0
            ? localizer["Locked {0} baseline budget line(s). Baseline numbers are now immutable.", count].Value
            : localizer["All budget lines are already locked."].Value;
        return RedirectToAction(nameof(Dashboard), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageProjects)]
    public async Task<IActionResult> AddBudgetRevision(
        int id,
        AddBudgetRevisionInput input,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        if (!ModelState.IsValid)
        {
            TempData["Error"] = localizer["Please provide a valid revision reason and amount."].Value;
            return RedirectToAction(nameof(Dashboard), new { id });
        }

        try
        {
            await projectManagement.AddBudgetRevisionAsync(
                new CreateBudgetRevisionRequest(
                    input.BudgetLineId,
                    input.EffectiveDate,
                    input.DeltaAmount,
                    input.NewForecastUnitPrice,
                    input.Reason),
                userId,
                expectedProjectTagId: id,
                cancellationToken: cancellationToken);
            TempData["Success"] = localizer["Forward-looking budget forecast revision appended."].Value;
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Dashboard), new { id });
    }

    private async Task<IReadOnlyList<UserOption>> LoadManagersAsync(CancellationToken cancellationToken)
    {
        return await db.Users
            .OrderBy(u => u.DisplayName)
            .Select(u => new UserOption(u.Id, u.DisplayName, u.Email))
            .ToListAsync(cancellationToken);
    }
}
