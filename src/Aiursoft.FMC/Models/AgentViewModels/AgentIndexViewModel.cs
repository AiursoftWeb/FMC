using Aiursoft.UiStack.Layout;

namespace Aiursoft.FMC.Models.AgentViewModels;

public class AgentIndexViewModel : UiStackLayoutViewModel
{
    public AgentIndexViewModel()
    {
        PageTitle = "Finance AI Assistant";
    }

    public bool Configured { get; init; }
}
