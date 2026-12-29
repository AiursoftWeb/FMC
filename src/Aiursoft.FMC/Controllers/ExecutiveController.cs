using Aiursoft.FMC.Authorization;
using Aiursoft.FMC.Models.ExecutiveViewModels;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Reports;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.FMC.Controllers;

[Authorize(Policy = AppPermissionNames.CanViewExecutiveDashboard)]
[LimitPerMin]
public class ExecutiveController(ExecutiveReportService executiveReports) : Controller
{
    [HttpGet]
    [RenderInNavBar(
        NavGroupName = "Finance",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Executive Decision",
        CascadedLinksIcon = "trending-up",
        CascadedLinksOrder = 4,
        LinkText = "Cash Runway & Executive",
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

        var report = await executiveReports.GetExecutiveDashboardAsync(normalized, cancellationToken);
        return this.StackView(new ExecutiveIndexViewModel { Report = report });
    }
}
