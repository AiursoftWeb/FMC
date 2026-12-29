using Aiursoft.FMC.Authorization;
using Aiursoft.FMC.Models.AccountsViewModels;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Aiursoft.FMC.Controllers;

[Authorize(Policy = AppPermissionNames.CanManageAccounts)]
[LimitPerMin]
public class AccountsController(
    AccountManagementService accountManagement,
    FinanceMessageLocalizer messageLocalizer,
    IStringLocalizer<AccountsController> localizer) : Controller
{
    [HttpGet]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Ledger & Vouchers",
        CascadedLinksIcon = "book-open",
        CascadedLinksOrder = 2,
        LinkText = "Chart of Accounts",
        LinkOrder = 3)]
    public async Task<IActionResult> Index(CancellationToken cancellationToken = default)
    {
        var accounts = await accountManagement.ListAccountsAsync(cancellationToken);
        return this.StackView(new AccountIndexViewModel { Accounts = accounts });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateAccountInput input, CancellationToken cancellationToken = default)
    {
        if (!ModelState.IsValid)
        {
            TempData["Error"] = localizer["Please enter a valid account code and name."].Value;
            return RedirectToAction(nameof(Index));
        }

        try
        {
            var created = await accountManagement.CreateAccountAsync(
                new CreateSubAccountRequest(
                    input.Code,
                    input.Name,
                    input.ParentId,
                    input.Category,
                    input.NormalBalance,
                    input.AllowNegativeBalance),
                cancellationToken);
            TempData["Success"] = localizer["Account {0} ({1}) created.", created.Code, created.Name].Value;
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleEnabled(int id, bool isEnabled, CancellationToken cancellationToken = default)
    {
        try
        {
            var account = await accountManagement.SetEnabledAsync(id, isEnabled, cancellationToken);
            TempData["Success"] = isEnabled
                ? localizer["Account {0} enabled.", account.Code].Value
                : localizer["Account {0} disabled.", account.Code].Value;
        }
        catch (AccountingInvariantException ex)
        {
            TempData["Error"] = messageLocalizer.Localize(ex);
        }

        return RedirectToAction(nameof(Index));
    }
}
