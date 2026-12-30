using System.Security.Claims;
using Aiursoft.FMC.Authorization;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Models.AssetsViewModels;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Assets;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.FMC.Controllers;

[Authorize(Policy = AppPermissionNames.CanViewProjectFinance)]
[LimitPerMin]
public class AssetsController(
    TemplateDbContext db,
    AssetRegisterService assetService,
    IAuthorizationService authorizationService,
    FinanceMessageLocalizer messageLocalizer,
    IStringLocalizer<AssetsController> localizer) : Controller
{
    [HttpGet]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Project Operations",
        CascadedLinksIcon = "briefcase",
        CascadedLinksOrder = 1,
        LinkText = "Hardware & Fixed Assets",
        LinkOrder = 3)]
    public async Task<IActionResult> Index(
        AssetLifecycleState? state = null,
        CancellationToken cancellationToken = default)
    {
        var assets = await assetService.ListAssetsAsync(state, projectTagId: null, cancellationToken);
        var projects = await db.ProjectTags
            .Where(p => !p.IsArchived)
            .OrderBy(p => p.Code)
            .Select(p => new AssetProjectOption(p.Id, p.Code, p.Name))
            .ToListAsync(cancellationToken);
        var canViewPayroll = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanViewConfidentialPayroll)).Succeeded;
        var voucherQuery = db.Vouchers.AsQueryable();
        if (!canViewPayroll)
        {
            voucherQuery = voucherQuery.Where(v =>
                v.SourceType != VoucherSourceType.Payroll &&
                (v.ReversedVoucher == null || v.ReversedVoucher.SourceType != VoucherSourceType.Payroll) &&
                !v.Entries.Any(e => e.Account.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable)));
        }

        var recentVouchers = await voucherQuery
            .OrderByDescending(v => v.VoucherDate)
            .ThenByDescending(v => v.Id)
            .Take(50)
            .Select(v => new AssetVoucherOption(v.Id, v.WordNo, v.Summary))
            .ToListAsync(cancellationToken);

        var canManage = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAssets)).Succeeded;

        return this.StackView(new AssetIndexViewModel
        {
            Assets = assets,
            SelectedState = state,
            Projects = projects,
            RecentVouchers = recentVouchers,
            CanManageAssets = canManage
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageAssets)]
    public async Task<IActionResult> Register(RegisterAssetInput input, CancellationToken cancellationToken = default)
    {
        if (!ModelState.IsValid)
        {
            TempData["Error"] = localizer["Please provide valid hardware name, quantity, unit cost, and linked purchase voucher."].Value;
            return RedirectToAction(nameof(Index));
        }

        try
        {
            await assetService.RegisterInventoryItemAsync(
                new RegisterInventoryItemRequest(
                    input.Name,
                    input.SpecOrSerial,
                    input.Quantity,
                    input.UnitCost,
                    input.PurchaseVoucherId,
                    input.ProjectTagId),
                cancellationToken);
            TempData["Success"] = localizer["Hardware item registered into inventory."].Value;
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageAssets)]
    public async Task<IActionResult> DeliverToProject(
        int id,
        int projectTagId,
        DateOnly deliveryDate,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        try
        {
            var result = await assetService.DeliverToProjectAsync(id, projectTagId, deliveryDate, userId, cancellationToken);
            TempData["Success"] = localizer["Project delivery COGS draft voucher {0} created. Asset state updates to Delivered upon accountant posting.", result.GeneratedDraftVoucher?.WordNo ?? string.Empty].Value;
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageAssets)]
    public async Task<IActionResult> Capitalize(
        int id,
        int usefulLifeMonths,
        decimal residualValue,
        DateOnly inServiceDate,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        try
        {
            var result = await assetService.CapitalizeToFixedAssetAsync(id, usefulLifeMonths, residualValue, inServiceDate, userId, cancellationToken);
            TempData["Success"] = localizer["Fixed asset capitalization draft voucher {0} created. Asset state updates to Fixed Asset upon accountant posting.", result.GeneratedDraftVoucher?.WordNo ?? string.Empty].Value;
            if (result.Warnings is { Count: > 0 })
            {
                TempData["Warning"] = string.Join(" | ", result.Warnings.Select(messageLocalizer.Localize));
            }
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageAssets)]
    public async Task<IActionResult> Depreciate(
        int id,
        string period,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        try
        {
            var draft = await assetService.GenerateMonthlyDepreciationDraftAsync(id, period, userId, cancellationToken);
            TempData["Success"] = draft is not null
                ? localizer["Monthly depreciation draft voucher {0} created.", draft.WordNo].Value
                : localizer["No depreciation due for period {0} (depreciation starts the month following capitalization).", period].Value;
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageAssets)]
    public async Task<IActionResult> Dispose(
        int id,
        decimal disposalProceeds = 0m,
        decimal disposalVatAmount = 0m,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Challenge();
        }

        try
        {
            var result = await assetService.DisposeFixedAssetAsync(id, ChinaCalendar.Today(), userId, disposalProceeds, disposalVatAmount, cancellationToken);
            TempData["Success"] = localizer["Fixed asset liquidation draft voucher {0} created. State updates upon accountant posting.", result.GeneratedDraftVoucher?.WordNo ?? string.Empty].Value;
            if (result.Warnings is { Count: > 0 })
            {
                TempData["Warning"] = string.Join(" | ", result.Warnings.Select(messageLocalizer.Localize));
            }
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Index));
    }
}
