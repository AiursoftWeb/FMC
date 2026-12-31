using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Aiursoft.FMC.Entities;

[ExcludeFromCodeCoverage]
public class PayrollSlip
{
    [Key]
    public int Id { get; init; }

    [MaxLength(7)]
    public required string AccountingPeriod { get; set; }

    /// <summary>
    /// Linked application user account for self-service payroll slip viewing. Null for employees without a login account.
    /// </summary>
    [MaxLength(255)]
    public required string? EmployeeUserId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(EmployeeUserId))]
    public User? EmployeeUser { get; set; }

    [MaxLength(100)]
    public required string EmployeeName { get; set; }

    [Precision(18, 2)]
    public decimal GrossSalary { get; set; }

    [Precision(18, 2)]
    public decimal SocialSecurityPersonal { get; set; }

    [Precision(18, 2)]
    public decimal HousingFundPersonal { get; set; }

    [Precision(18, 2)]
    public decimal IncomeTax { get; set; }

    [Precision(18, 2)]
    public decimal NetSalary { get; set; }

    [Precision(18, 2)]
    public decimal CompanySocialSecurity { get; set; }

    [Precision(18, 2)]
    public decimal CompanyHousingFund { get; set; }

    /// <summary>
    /// JSON array describing project labor capitalization split ratios, e.g. [{"projectTagId": 1, "ratio": 0.6}].
    /// </summary>
    [MaxLength(2000)]
    public string CapitalizationSplitJson { get; set; } = "[]";

    /// <summary>
    /// Linked payroll accrual voucher id once generated. Null while payroll slip has not been booked into a voucher.
    /// </summary>
    public required int? VoucherId { get; set; }

    [JsonIgnore]
    [ForeignKey(nameof(VoucherId))]
    public Voucher? Voucher { get; set; }

    /// <summary>
    /// UTC timestamp when the slip was issued to the employee. Null while in draft.
    /// </summary>
    public DateTime? IssuedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}
