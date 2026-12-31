using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Aiursoft.FMC.Entities;

[ExcludeFromCodeCoverage]
public class VoucherEntry
{
    [Key]
    public int Id { get; init; }

    public required int VoucherId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(VoucherId))]
    [NotNull]
    public Voucher? Voucher { get; set; }

    public required int LineNo { get; set; }

    public required int AccountId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(AccountId))]
    [NotNull]
    public Account? Account { get; set; }

    public required EntryDirection Direction { get; set; }

    [Precision(18, 2)]
    public required decimal Amount { get; set; }

    /// <summary>
    /// Optional dimensional project tag for single-project P&amp;L, AR/AP, and cash flow tracking.
    /// Null indicates company-wide unallocated overhead or general balance-sheet activity.
    /// </summary>
    public required int? ProjectTagId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(ProjectTagId))]
    public ProjectTag? ProjectTag { get; set; }

    /// <summary>
    /// Counterparty name (customer, supplier, or employee). Null when no external counterparty applies.
    /// </summary>
    [MaxLength(200)]
    public string? Counterparty { get; set; }

    /// <summary>
    /// Settlement due date for AR/AP aging and overdue alerts. Null when no settlement schedule applies.
    /// </summary>
    public DateOnly? DueDate { get; set; }

    /// <summary>
    /// External tax invoice number for invoice tracking and duplicate-reimbursement detection. Null when no invoice is linked.
    /// </summary>
    [MaxLength(100)]
    public string? InvoiceNo { get; set; }

    /// <summary>
    /// Line-level memo or note. Null when no extra explanation is needed beyond the voucher summary.
    /// </summary>
    [MaxLength(500)]
    public string? Memo { get; set; }
}
