using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Newtonsoft.Json;

namespace Aiursoft.FMC.Entities;

[ExcludeFromCodeCoverage]
public class Voucher
{
    [Key]
    public int Id { get; init; }

    [MaxLength(7)]
    public required string AccountingPeriod { get; set; }

    public required DateOnly VoucherDate { get; set; }

    [MaxLength(32)]
    public required string WordNo { get; set; }

    [MaxLength(500)]
    public required string Summary { get; set; }

    public VoucherStatus Status { get; set; } = VoucherStatus.Draft;

    public VoucherSourceType SourceType { get; init; } = VoucherSourceType.Manual;

    /// <summary>
    /// Linked original voucher id when this voucher is a reversal, or linked reversing voucher id once reversed.
    /// Null means this voucher has not been reversed and is not a reversal.
    /// </summary>
    public required int? ReversedVoucherId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(ReversedVoucherId))]
    public Voucher? ReversedVoucher { get; set; }

    [MaxLength(255)]
    public required string CreatedByUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(CreatedByUserId))]
    [NotNull]
    public User? CreatedByUser { get; set; }

    /// <summary>
    /// User id of the accountant who posted this voucher. Null while in Draft status.
    /// </summary>
    [MaxLength(255)]
    public required string? PostedByUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(PostedByUserId))]
    public User? PostedByUser { get; set; }

    /// <summary>
    /// UTC timestamp when the voucher transitioned from Draft to Posted. Null while in Draft status.
    /// </summary>
    public DateTime? PostedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    [InverseProperty(nameof(VoucherEntry.Voucher))]
    public IEnumerable<VoucherEntry> Entries { get; init; } = new List<VoucherEntry>();

    [InverseProperty(nameof(VoucherAttachment.Voucher))]
    public IEnumerable<VoucherAttachment> Attachments { get; init; } = new List<VoucherAttachment>();

    [InverseProperty(nameof(AssetRegisterItem.PurchaseVoucher))]
    public IEnumerable<AssetRegisterItem> PurchasedAssets { get; init; } = new List<AssetRegisterItem>();

    [InverseProperty(nameof(AssetRegisterItem.StateChangedVoucher))]
    public IEnumerable<AssetRegisterItem> StateChangedAssets { get; init; } = new List<AssetRegisterItem>();

    [InverseProperty(nameof(PayrollSlip.Voucher))]
    public IEnumerable<PayrollSlip> PayrollSlips { get; init; } = new List<PayrollSlip>();
}
