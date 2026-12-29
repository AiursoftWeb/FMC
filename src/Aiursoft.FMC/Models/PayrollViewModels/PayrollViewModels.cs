using System.ComponentModel.DataAnnotations;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.FMC.Models.PayrollViewModels;

public class ManagePayrollViewModel : UiStackLayoutViewModel
{
    public ManagePayrollViewModel()
    {
        PageTitle = "Manage Payroll Slips";
    }

    public string SelectedPeriod { get; init; } = ChinaCalendar.CurrentPeriod();
    public IReadOnlyList<PayrollSlip> Slips { get; init; } = [];
    public IReadOnlyList<PayrollUserOption> Users { get; init; } = [];
    public IReadOnlyList<PayrollProjectOption> Projects { get; init; } = [];
    public bool HasUnbookedSlips { get; init; }
    public bool CanManagePayroll { get; init; }
}

public class MyPayrollViewModel : UiStackLayoutViewModel
{
    public MyPayrollViewModel()
    {
        PageTitle = "My Payroll Slips";
    }

    public IReadOnlyList<PayrollSlip> Slips { get; init; } = [];
}

public sealed record PayrollUserOption(string Id, string DisplayName, string? Email);
public sealed record PayrollProjectOption(int Id, string Code, string Name);

public class CreatePayrollSlipInput
{
    [Required]
    [MaxLength(7)]
    public string AccountingPeriod { get; set; } = ChinaCalendar.CurrentPeriod();

    public string? EmployeeUserId { get; set; }

    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(100)]
    public string EmployeeName { get; set; } = string.Empty;

    [Range(0.01, 999999999)]
    public decimal GrossSalary { get; set; }

    [Range(0, 999999999)]
    public decimal SocialSecurityPersonal { get; set; }

    [Range(0, 999999999)]
    public decimal HousingFundPersonal { get; set; }

    [Range(0, 999999999)]
    public decimal IncomeTax { get; set; }

    [Range(0, 999999999)]
    public decimal CompanySocialSecurity { get; set; }

    [Range(0, 999999999)]
    public decimal CompanyHousingFund { get; set; }

    [MaxLength(2000)]
    public string? CapitalizationSplitJson { get; set; } = "[]";
}
