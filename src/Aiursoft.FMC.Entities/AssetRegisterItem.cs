using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Aiursoft.FMC.Entities;

[ExcludeFromCodeCoverage]
public class AssetRegisterItem
{
    [Key]
    public int Id { get; init; }

    [MaxLength(200)]
    public required string Name { get; set; }

    /// <summary>
    /// Hardware model specification or serial number. Null when not tracked per unit.
    /// </summary>
    [MaxLength(200)]
    public string? SpecOrSerial { get; set; }

    public required int Quantity { get; set; }

    [Precision(18, 2)]
    public required decimal UnitCost { get; set; }

    public AssetLifecycleState State { get; set; } = AssetLifecycleState.InInventory;

    public required int PurchaseVoucherId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(PurchaseVoucherId))]
    [NotNull]
    public Voucher? PurchaseVoucher { get; set; }

    /// <summary>
    /// Assigned project tag when hardware is earmarked for or delivered to a client project. Null for general inventory or company self-use.
    /// </summary>
    public required int? ProjectTagId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(ProjectTagId))]
    public ProjectTag? ProjectTag { get; set; }

    /// <summary>
    /// Depreciation useful life in months once capitalized as FixedAsset. Null while InInventory or DeliveredToProject.
    /// </summary>
    public int? UsefulLifeMonths { get; set; }

    [Precision(18, 2)]
    public decimal ResidualValue { get; set; }

    [Precision(18, 2)]
    public decimal AccumulatedDepreciation { get; set; }

    /// <summary>
    /// Date placed into internal service as a FixedAsset (depreciation starts the following month). Null before capitalization.
    /// </summary>
    public DateOnly? InServiceDate { get; set; }

    /// <summary>
    /// Linked voucher id generated on state transition (COGS delivery, fixed-asset capitalization, or disposal). Null while InInventory.
    /// </summary>
    public required int? StateChangedVoucherId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(StateChangedVoucherId))]
    public Voucher? StateChangedVoucher { get; set; }

    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}
