using Aiursoft.FMC.Services.Reports;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.FMC.Models.ExecutiveViewModels;

public class ExecutiveIndexViewModel : UiStackLayoutViewModel
{
    public ExecutiveIndexViewModel()
    {
        PageTitle = "Cash Runway & Executive";
    }

    public required ExecutiveDashboardReport Report { get; init; }
}
