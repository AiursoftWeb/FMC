using System.ComponentModel.DataAnnotations;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.FMC.Models.ProjectsViewModels;

public class PortfolioViewModel : UiStackLayoutViewModel
{
    public PortfolioViewModel()
    {
        PageTitle = "Project Portfolio";
    }

    public IReadOnlyList<ProjectPortfolioItem> Projects { get; init; } = [];
    public bool MineOnly { get; init; }
    public ProjectStage? SelectedStage { get; init; }
    public string? Search { get; init; }
    public bool CanManageProjects { get; init; }
    public bool CanCreateVoucherDrafts { get; init; }
}

public class ProjectDashboardViewModel : UiStackLayoutViewModel
{
    public ProjectDashboardViewModel()
    {
        PageTitle = "Project Finance Dashboard";
    }

    public required ProjectFinanceDashboardReport Dashboard { get; init; }
    public bool CanManageProjects { get; init; }
    public bool CanCreateVoucherDrafts { get; init; }
    public bool CanPostVouchers { get; init; }
}

public class UpsertProjectViewModel : UiStackLayoutViewModel
{
    public UpsertProjectViewModel()
    {
        PageTitle = "Project Details";
    }

    public int? Id { get; set; }

    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(64)]
    [Display(Name = "Project Code")]
    public string Code { get; set; } = string.Empty;

    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(200)]
    [Display(Name = "Project Name")]
    public string Name { get; set; } = string.Empty;

    [MaxLength(16)]
    [Display(Name = "Card Color")]
    public string ColorHex { get; set; } = "#3b7ddd";

    [Display(Name = "Stage")]
    public ProjectStage Stage { get; set; } = ProjectStage.Lead;

    [MaxLength(200)]
    [Display(Name = "Customer Name")]
    public string? CustomerName { get; set; }

    [MaxLength(128)]
    [Display(Name = "External Contract No.")]
    public string? ExternalContractNo { get; set; }

    [Display(Name = "Project Manager")]
    public string? ManagerUserId { get; set; }

    [Range(0, 999999999999.99, ErrorMessage = "The {0} field must be non-negative.")]
    [Display(Name = "Contract Amount (CNY)")]
    public decimal? ContractAmount { get; set; }

    [Range(0, 999999999999.99, ErrorMessage = "The {0} field must be non-negative.")]
    [Display(Name = "Spending Cap Alert Threshold (CNY)")]
    public decimal? SpendingCap { get; set; }

    public IReadOnlyList<UserOption> AvailableManagers { get; set; } = [];
}

public sealed record UserOption(string Id, string DisplayName, string? Email);

public class AddBudgetLineInput
{
    [Required]
    public BudgetCategory Category { get; set; } = BudgetCategory.Hardware;

    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(200)]
    [Display(Name = "Item Name")]
    public string ItemName { get; set; } = string.Empty;

    [Range(0.0001, 999999999)]
    public decimal PlannedQuantity { get; set; } = 1m;

    [Range(0.01, 999999999999.99)]
    public decimal PlannedUnitPrice { get; set; }
}

public class AddBudgetRevisionInput
{
    [Required]
    public int BudgetLineId { get; set; }

    [Required]
    public DateOnly EffectiveDate { get; set; } = ChinaCalendar.Today();

    public decimal DeltaAmount { get; set; }

    public decimal? NewForecastUnitPrice { get; set; }

    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(500)]
    public string Reason { get; set; } = string.Empty;
}
