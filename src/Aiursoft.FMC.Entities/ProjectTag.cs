using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Aiursoft.FMC.Entities;

[ExcludeFromCodeCoverage]
public class ProjectTag
{
    [Key]
    public int Id { get; init; }

    [MaxLength(64)]
    public required string Code { get; set; }

    [MaxLength(200)]
    public required string Name { get; set; }

    [MaxLength(16)]
    public string ColorHex { get; set; } = "#3b7ddd";

    public ProjectStage Stage { get; set; } = ProjectStage.Lead;

    /// <summary>
    /// External customer legal or display name. Null for internal projects or early leads without a named customer.
    /// </summary>
    [MaxLength(200)]
    public string? CustomerName { get; set; }

    /// <summary>
    /// Signed external sales contract reference number for reconciliation. Null before contract signing.
    /// </summary>
    [MaxLength(128)]
    public string? ExternalContractNo { get; set; }

    /// <summary>
    /// Optional project manager user id for PM portfolio ownership filtering. Null when unassigned.
    /// </summary>
    [MaxLength(255)]
    public required string? ManagerUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(ManagerUserId))]
    public User? ManagerUser { get; set; }

    /// <summary>
    /// Contract gross value in ledger base currency. Null for internal initiatives or unpriced leads.
    /// </summary>
    [Precision(18, 2)]
    public decimal? ContractAmount { get; set; }

    /// <summary>
    /// Independent soft spending alert threshold. Reaching or exceeding this cap triggers visible warnings and review,
    /// without hard-blocking legitimate expense recording. Null disables the cap alert.
    /// </summary>
    [Precision(18, 2)]
    public decimal? SpendingCap { get; set; }

    public bool IsArchived { get; set; }

    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    [InverseProperty(nameof(VoucherEntry.ProjectTag))]
    public IEnumerable<VoucherEntry> VoucherEntries { get; init; } = new List<VoucherEntry>();

    [InverseProperty(nameof(ProjectBudgetLine.ProjectTag))]
    public IEnumerable<ProjectBudgetLine> BudgetLines { get; init; } = new List<ProjectBudgetLine>();

    [InverseProperty(nameof(AssetRegisterItem.ProjectTag))]
    public IEnumerable<AssetRegisterItem> Assets { get; init; } = new List<AssetRegisterItem>();
}
