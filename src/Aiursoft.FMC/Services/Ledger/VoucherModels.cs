using Aiursoft.FMC.Entities;

namespace Aiursoft.FMC.Services.Ledger;

public enum VoucherTemplateKind
{
    ProjectRevenueRecognition = 1,
    CustomerCollection = 2,
    PreSalesReimbursement = 3,
    PrepaidRentUpfront = 4,
    PrepaidRentAmortization = 5,
    HardwarePurchaseToInventory = 6,
    SupplierPrepayment = 7,
    SupplierInvoiceOffset = 8,
    SupplierFinalPayment = 9,
    EmployeeReimbursementSettlement = 10
}

public sealed record VoucherEntryDraftInput(
    int AccountId,
    EntryDirection Direction,
    decimal Amount,
    int? ProjectTagId = null,
    string? Counterparty = null,
    DateOnly? DueDate = null,
    string? InvoiceNo = null,
    string? Memo = null);

public sealed record CreateVoucherDraftRequest(
    DateOnly VoucherDate,
    string Summary,
    VoucherSourceType SourceType,
    IReadOnlyList<VoucherEntryDraftInput> Entries);

public sealed record UpdateVoucherDraftRequest(
    DateOnly VoucherDate,
    string Summary,
    IReadOnlyList<VoucherEntryDraftInput> Entries);

public sealed record VoucherTemplateRequest(
    VoucherTemplateKind Template,
    DateOnly VoucherDate,
    decimal Amount,
    string Summary,
    int? ProjectTagId = null,
    string? Counterparty = null,
    DateOnly? DueDate = null,
    string? InvoiceNo = null,
    decimal TaxAmount = 0m,
    decimal PrepaymentOffsetAmount = 0m,
    bool PaidByEmployeeAdvance = false,
    bool ChargeToInventory = false,
    bool IsLongTermOverOneYear = false,
    bool IsInputVatDeductible = false,
    string? ExpenseAccountCode = null,
    string? EmployeeReimbursementPayee = null,
    VoucherSourceType SourceType = VoucherSourceType.Manual);

public sealed record VoucherWarning(string Code, string Message);

public sealed record VoucherOperationResult(
    Voucher Voucher,
    IReadOnlyList<VoucherWarning> Warnings);
