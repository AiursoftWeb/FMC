using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Newtonsoft.Json;

namespace Aiursoft.FMC.Entities;

[ExcludeFromCodeCoverage]
public class VoucherAttachment
{
    [Key]
    public int Id { get; init; }

    public required int VoucherId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(VoucherId))]
    [NotNull]
    public Voucher? Voucher { get; set; }

    [MaxLength(260)]
    public required string FileName { get; set; }

    [MaxLength(512)]
    public required string StoragePath { get; set; }

    [MaxLength(64)]
    public required string Sha256 { get; set; }

    public required AttachmentKind Kind { get; set; }

    public DateTime UploadedAtUtc { get; init; } = DateTime.UtcNow;
}
