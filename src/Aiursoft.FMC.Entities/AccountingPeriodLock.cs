using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Newtonsoft.Json;

namespace Aiursoft.FMC.Entities;

[ExcludeFromCodeCoverage]
public class AccountingPeriodLock
{
    [Key]
    public int Id { get; init; }

    [MaxLength(7)]
    public required string Period { get; set; }

    public bool IsClosed { get; set; }

    /// <summary>
    /// User id who closed this accounting period. Null if never closed.
    /// </summary>
    [MaxLength(255)]
    public required string? ClosedByUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(ClosedByUserId))]
    public User? ClosedByUser { get; set; }

    /// <summary>
    /// UTC timestamp when this accounting period was closed. Null if never closed.
    /// </summary>
    public DateTime? ClosedAtUtc { get; set; }

    /// <summary>
    /// User id who last reopened this period after closing. Null if never reopened.
    /// </summary>
    [MaxLength(255)]
    public required string? ReopenedByUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(ReopenedByUserId))]
    public User? ReopenedByUser { get; set; }

    /// <summary>
    /// UTC timestamp when this period was last reopened. Null if never reopened.
    /// </summary>
    public DateTime? ReopenedAtUtc { get; set; }

    /// <summary>
    /// Mandatory audit reason recorded when a closed period is reopened. Null if never reopened.
    /// </summary>
    [MaxLength(500)]
    public string? ReopenReason { get; set; }
}
