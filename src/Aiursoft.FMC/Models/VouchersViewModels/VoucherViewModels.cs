using System.ComponentModel.DataAnnotations;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.FMC.Models.VouchersViewModels;

public class VoucherIndexViewModel : UiStackLayoutViewModel
{
    public VoucherIndexViewModel()
    {
        PageTitle = "Vouchers & Review Queue";
    }

    public IReadOnlyList<Voucher> Vouchers { get; init; } = [];
    public VoucherStatus? SelectedStatus { get; init; }
    public string? SelectedPeriod { get; init; }
    public int? SelectedProjectTagId { get; init; }
    public int DraftCount { get; init; }
    public IReadOnlyList<AccountingPeriodLock> PeriodLocks { get; init; } = [];
    public bool CanCreateVoucherDrafts { get; init; }
    public bool CanPostVouchers { get; init; }
    public bool CanReopenClosedPeriod { get; init; }
}

public class VoucherDetailsViewModel : UiStackLayoutViewModel
{
    public VoucherDetailsViewModel()
    {
        PageTitle = "Voucher Details";
    }

    public required Voucher Voucher { get; init; }
    public decimal TotalDebit { get; init; }
    public decimal TotalCredit { get; init; }
    public bool IsBalanced => TotalDebit > 0 && TotalDebit == TotalCredit;
    public bool CanEditDraft { get; init; }
    public bool CanPostVouchers { get; init; }
    public string AttachmentUploadEndpoint { get; init; } = string.Empty;
}

public class CreateFromTemplateViewModel : UiStackLayoutViewModel
{
    public CreateFromTemplateViewModel()
    {
        PageTitle = "Quick Voucher Template";
    }

    [Required]
    [Display(Name = "Template")]
    public VoucherTemplateKind Template { get; set; } = VoucherTemplateKind.PreSalesReimbursement;

    [Required]
    [Display(Name = "Voucher Date")]
    public DateOnly VoucherDate { get; set; } = ChinaCalendar.Today();

    [Required]
    [Range(0.01, 999999999999.99, ErrorMessage = "The {0} field must be positive.")]
    [Display(Name = "Amount (CNY)")]
    public decimal Amount { get; set; }

    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(500)]
    [Display(Name = "Summary")]
    public string Summary { get; set; } = string.Empty;

    [Display(Name = "Project Tag")]
    public int? ProjectTagId { get; set; }

    [MaxLength(200)]
    [Display(Name = "Counterparty")]
    public string? Counterparty { get; set; }

    [Display(Name = "Due Date")]
    public DateOnly? DueDate { get; set; }

    [MaxLength(100)]
    [Display(Name = "Invoice No.")]
    public string? InvoiceNo { get; set; }

    [Range(0, 999999999999.99)]
    [Display(Name = "Tax Amount (CNY)")]
    public decimal TaxAmount { get; set; }

    [Range(0, 999999999999.99)]
    [Display(Name = "Prepayment Offset (CNY)")]
    public decimal PrepaymentOffsetAmount { get; set; }

    [Display(Name = "Paid personally by employee (payable to employee)")]
    public bool PaidByEmployeeAdvance { get; set; }

    [Display(Name = "Charge to inventory (1405) instead of project cost (4001)")]
    public bool ChargeToInventory { get; set; }

    [Display(Name = "Prepaid lease term exceeds 1 year (use 1801 Long-Term Deferred Expenses instead of 1123 Prepayments)")]
    public bool IsLongTermOverOneYear { get; set; }

    [Display(Name = "Deductible VAT Special Invoice (General Taxpayer only; never check for catering, hospitality, or welfare)")]
    public bool IsInputVatDeductible { get; set; }

    [Display(Name = "Expense Account")]
    public string? ExpenseAccountCode { get; set; } = StandardAccountCodes.SellingExpenses;

    [MaxLength(100)]
    [Display(Name = "Reimbursement Employee Payee (defaults to current user)")]
    public string? EmployeeReimbursementPayee { get; set; }

    public IReadOnlyList<SelectProjectOption> Projects { get; set; } = [];
    public IReadOnlyList<SelectAccountOption> ExpenseAccounts { get; set; } = [];
}

public class CreateManualVoucherViewModel : UiStackLayoutViewModel
{
    public CreateManualVoucherViewModel()
    {
        PageTitle = "New Manual Voucher Draft";
    }

    [Required]
    [Display(Name = "Voucher Date")]
    public DateOnly VoucherDate { get; set; } = ChinaCalendar.Today();

    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(500)]
    [Display(Name = "Summary")]
    public string Summary { get; set; } = string.Empty;

    public List<ManualEntryLineInput> Entries { get; set; } =
    [
        new() { Direction = EntryDirection.Debit },
        new() { Direction = EntryDirection.Credit }
    ];

    public IReadOnlyList<SelectAccountOption> Accounts { get; set; } = [];
    public IReadOnlyList<SelectProjectOption> Projects { get; set; } = [];
}

public class EditManualVoucherViewModel : UiStackLayoutViewModel
{
    public EditManualVoucherViewModel()
    {
        PageTitle = "Edit Voucher Draft";
    }

    public int Id { get; set; }
    public string WordNo { get; set; } = string.Empty;

    [Required]
    [Display(Name = "Voucher Date")]
    public DateOnly VoucherDate { get; set; } = ChinaCalendar.Today();

    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(500)]
    [Display(Name = "Summary")]
    public string Summary { get; set; } = string.Empty;

    public List<ManualEntryLineInput> Entries { get; set; } = [];

    public IReadOnlyList<SelectAccountOption> Accounts { get; set; } = [];
    public IReadOnlyList<SelectProjectOption> Projects { get; set; } = [];
}

public class ManualEntryLineInput
{
    public int AccountId { get; set; }
    public EntryDirection Direction { get; set; } = EntryDirection.Debit;
    public decimal Amount { get; set; }
    public int? ProjectTagId { get; set; }
    [MaxLength(200)]
    public string? Counterparty { get; set; }
    public DateOnly? DueDate { get; set; }
    [MaxLength(100)]
    public string? InvoiceNo { get; set; }
    [MaxLength(500)]
    public string? Memo { get; set; }
}

public sealed record SelectAccountOption(int Id, string Code, string Name);
public sealed record SelectProjectOption(int Id, string Code, string Name);
