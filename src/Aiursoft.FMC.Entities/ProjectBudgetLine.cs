using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Aiursoft.FMC.Entities;

[ExcludeFromCodeCoverage]
public class ProjectBudgetLine
{
    [Key]
    public int Id { get; init; }

    public required int ProjectTagId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(ProjectTagId))]
    [NotNull]
    public ProjectTag? ProjectTag { get; set; }

    public required BudgetCategory Category { get; set; }

    [MaxLength(200)]
    public required string ItemName { get; set; }

    [Precision(18, 4)]
    public required decimal PlannedQuantity { get; set; }

    [Precision(18, 2)]
    public required decimal PlannedUnitPrice { get; set; }

    [Precision(18, 2)]
    public required decimal PlannedAmount { get; set; }

    /// <summary>
    /// UTC timestamp when the baseline budget line was locked. Null means still editable before baseline lock;
    /// once non-null, baseline numbers are permanently immutable and changes must be appended via ProjectBudgetRevision.
    /// </summary>
    public DateTime? LockedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    [InverseProperty(nameof(ProjectBudgetRevision.ProjectBudgetLine))]
    public IEnumerable<ProjectBudgetRevision> Revisions { get; init; } = new List<ProjectBudgetRevision>();
}
