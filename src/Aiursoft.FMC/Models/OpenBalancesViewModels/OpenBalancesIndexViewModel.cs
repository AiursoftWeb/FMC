using Aiursoft.FMC.Services.Projects;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.FMC.Models.OpenBalancesViewModels;

public class OpenBalancesIndexViewModel : UiStackLayoutViewModel
{
    public OpenBalancesIndexViewModel()
    {
        PageTitle = "Receivables & Payables";
    }

    public OpenBalanceKind ActiveKind { get; init; } = OpenBalanceKind.Receivables1122;
    public int? SelectedProjectTagId { get; init; }
    public bool OverdueOnly { get; init; }
    public IReadOnlyList<OpenBalanceItem> Items { get; init; } = [];
    public IReadOnlyList<ProjectOption> Projects { get; init; } = [];
    public decimal TotalOutstanding { get; init; }
    public decimal TotalOverdue { get; init; }
    public bool CanCreateVoucherDrafts { get; init; }
}

public sealed record ProjectOption(int Id, string Code, string Name);
