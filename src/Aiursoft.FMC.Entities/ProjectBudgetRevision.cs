using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Aiursoft.FMC.Entities;

[ExcludeFromCodeCoverage]
public class ProjectBudgetRevision
{
    [Key]
    public int Id { get; init; }

    public required int ProjectBudgetLineId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(ProjectBudgetLineId))]
    [NotNull]
    public ProjectBudgetLine? ProjectBudgetLine { get; set; }

    public required DateOnly EffectiveDate { get; set; }

    [Precision(18, 2)]
    public required decimal DeltaAmount { get; set; }

    /// <summary>
    /// Updated forward-looking forecast unit price when pre-purchase market pricing changes. Null when only total delta changes.
    /// </summary>
    [Precision(18, 2)]
    public decimal? NewForecastUnitPrice { get; set; }

    [MaxLength(500)]
    public required string Reason { get; set; }

    [MaxLength(255)]
    public required string CreatedByUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(CreatedByUserId))]
    [NotNull]
    public User? CreatedByUser { get; set; }

    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}
