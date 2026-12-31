using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Newtonsoft.Json;

namespace Aiursoft.FMC.Entities;

[ExcludeFromCodeCoverage]
public class Account
{
    [Key]
    public int Id { get; init; }

    [MaxLength(32)]
    public required string Code { get; set; }

    [MaxLength(128)]
    public required string Name { get; set; }

    public required AccountCategory Category { get; set; }

    public required EntryDirection NormalBalance { get; set; }

    /// <summary>
    /// Optional parent account id for hierarchical sub-accounts. Null indicates a top-level statutory account.
    /// </summary>
    public required int? ParentId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(ParentId))]
    public Account? Parent { get; set; }

    public bool IsEnabled { get; set; } = true;

    public bool IsSystemPreset { get; init; }

    public bool AllowNegativeBalance { get; set; }

    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    [InverseProperty(nameof(Parent))]
    public IEnumerable<Account> Children { get; init; } = new List<Account>();

    [InverseProperty(nameof(VoucherEntry.Account))]
    public IEnumerable<VoucherEntry> VoucherEntries { get; init; } = new List<VoucherEntry>();
}
