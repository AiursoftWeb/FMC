using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.FMC.Services.Reports;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.FMC.Models.DashboardViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "Dashboard";
    }

    public bool IsAuthenticated { get; init; }
    public string CurrentPeriod { get; init; } = string.Empty;
    public bool CanViewProjectFinance { get; init; }
    public bool CanManageProjects { get; init; }
    public bool CanCreateVoucherDrafts { get; init; }
    public bool CanPostVouchers { get; init; }
    public bool CanViewStatutoryReports { get; init; }
    public bool CanViewExecutiveDashboard { get; init; }
    public bool CanUseFinanceAgent { get; init; }

    public int TotalActiveProjects { get; init; }
    public int ManagedProjectsCount { get; init; }
    public int PendingDraftCount { get; init; }
    public int PendingAiDraftCount { get; init; }
    public decimal TotalOverdueReceivable { get; init; }
    public decimal TotalOpenReceivable { get; init; }

    public ExecutiveDashboardReport? ExecutiveSummary { get; init; }
    public IReadOnlyList<ProjectPortfolioItem> HighlightProjects { get; init; } = [];
    public IReadOnlyList<Voucher> RecentDraftVouchers { get; init; } = [];
}
