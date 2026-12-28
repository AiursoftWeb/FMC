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
    /// User id who closed this accounting period. Null while open.
    /// </summary>
    [MaxLength(255)]
    public required string? ClosedByUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(ClosedByUserId))]
    public User? ClosedByUser { get; set; }

    /// <summary>
    /// UTC timestamp when this accounting period was closed. Null while open.
    /// </summary>
    public DateTime? ClosedAtUtc { get; set; }
}
