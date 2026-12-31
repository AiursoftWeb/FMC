using System.Globalization;
using System.Security.Cryptography;
using Aiursoft.FMC.Configuration;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.FileStorage;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Aiursoft.FMC.Services.Ledger;

public class VoucherService(
    TemplateDbContext db,
    ChartOfAccountsSeeder coaSeeder,
    GlobalSettingsService globalSettings,
    StorageService storageService) : IScopedDependency
{
    public const int MaxWordNoRetries = 5;

    public static string FormatPeriod(DateOnly date) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public async Task<VoucherOperationResult> CreateDraftAsync(
        CreateVoucherDraftRequest request,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);
        if (string.IsNullOrWhiteSpace(request.Summary))
        {
            throw new AccountingInvariantException("SummaryRequired", "Voucher summary is required.");
        }

        if (request.Entries.Count == 0)
        {
            throw new AccountingInvariantException("EntriesRequired", "At least one voucher entry is required.");
        }

        ValidateEntryInputs(request.Entries);

        var period = FormatPeriod(request.VoucherDate);
        await EnsurePeriodOpenAsync(period, cancellationToken);
        await EnsureAccountsAndProjectsValidAsync(request.Entries, cancellationToken);

        var warnings = await DetectDuplicateInvoicesAsync(request.Entries, excludeVoucherId: null, cancellationToken);

        for (var attempt = 0; attempt < MaxWordNoRetries; attempt++)
        {
            await using var tx = await BeginTransactionIfSupportedAsync(cancellationToken);
            try
            {
                // Allocate a temporary draft identifier; sequential statutory WordNo (记-YYYYMM-XXXX) is issued strictly on Post to prevent gaps.
                var draftNo = GenerateDraftWordNo();
                var voucher = new Voucher
                {
                    AccountingPeriod = period,
                    VoucherDate = request.VoucherDate,
                    WordNo = draftNo,
                    Summary = request.Summary.Trim(),
                    Status = VoucherStatus.Draft,
                    SourceType = request.SourceType,
                    ReversedVoucherId = null,
                    CreatedByUserId = actorUserId,
                    PostedByUserId = null,
                    PostedAtUtc = null
                };
                db.Vouchers.Add(voucher);
                await db.SaveChangesAsync(cancellationToken);

                var lineNo = 1;
                foreach (var entry in request.Entries)
                {
                    db.VoucherEntries.Add(new VoucherEntry
                    {
                        VoucherId = voucher.Id,
                        LineNo = lineNo++,
                        AccountId = entry.AccountId,
                        Direction = entry.Direction,
                        Amount = decimal.Round(entry.Amount, 2, MidpointRounding.AwayFromZero),
                        ProjectTagId = entry.ProjectTagId,
                        Counterparty = TrimOrNull(entry.Counterparty),
                        DueDate = entry.DueDate,
                        InvoiceNo = TrimOrNull(entry.InvoiceNo),
                        Memo = TrimOrNull(entry.Memo)
                    });
                }

                await db.SaveChangesAsync(cancellationToken);
                if (tx is not null)
                {
                    await tx.CommitAsync(cancellationToken);
                }

                var loaded = await GetVoucherByIdAsync(voucher.Id, cancellationToken)
                             ?? throw new InvalidOperationException("Created voucher could not be reloaded.");
                return new VoucherOperationResult(loaded, warnings);
            }
            catch (DbUpdateException) when (attempt + 1 < MaxWordNoRetries)
            {
                if (tx is not null)
                {
                    await tx.RollbackAsync(cancellationToken);
                }
                db.ChangeTracker.Clear();
            }
        }

        throw new AccountingInvariantException("WordNoConflict", "Failed to allocate a unique voucher number after retries.");
    }

    public async Task<VoucherOperationResult> CreateFromTemplateAsync(
        VoucherTemplateRequest request,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        if (request.Amount <= 0)
        {
            throw new AccountingInvariantException("InvalidAmount", "Template amount must be strictly greater than zero.");
        }

        if (request.TaxAmount < 0 || request.PrepaymentOffsetAmount < 0)
        {
            throw new AccountingInvariantException("InvalidAmount", "Tax and prepayment offset amounts cannot be negative.");
        }

        var requiredCodes = new HashSet<string>(StringComparer.Ordinal)
        {
            StandardAccountCodes.Bank,
            StandardAccountCodes.AccountsReceivable,
            StandardAccountCodes.Prepayments,
            StandardAccountCodes.Inventory,
            StandardAccountCodes.LongTermDeferredExpenses,
            StandardAccountCodes.AccountsPayable,
            StandardAccountCodes.TaxesPayable,
            StandardAccountCodes.VatInputTax,
            StandardAccountCodes.VatOutputTax,
            StandardAccountCodes.OtherPayables,
            StandardAccountCodes.ProjectFulfillmentCost,
            StandardAccountCodes.PrimaryOperatingRevenue,
            StandardAccountCodes.SellingExpenses,
            StandardAccountCodes.AdministrativeExpenses
        };

        if (!string.IsNullOrWhiteSpace(request.ExpenseAccountCode))
        {
            requiredCodes.Add(request.ExpenseAccountCode.Trim());
        }

        var accounts = await coaSeeder.GetByCodesAsync(requiredCodes, cancellationToken);
        Account Need(string code) => accounts.TryGetValue(code, out var acc)
            ? acc
            : throw new AccountingInvariantException("MissingAccount", $"Required statutory account '{code}' was not found.");
        Account NeedTaxSub(string subCode) => accounts.TryGetValue(subCode, out var sub) ? sub : Need(StandardAccountCodes.TaxesPayable);

        var taxpayerStatus = (await globalSettings.GetSettingValueAsync(SettingsMap.TaxpayerStatus)).Trim();
        var isGeneralTaxpayer = string.Equals(taxpayerStatus, "General", StringComparison.OrdinalIgnoreCase);

        var entries = new List<VoucherEntryDraftInput>();
        switch (request.Template)
        {
            case VoucherTemplateKind.ProjectRevenueRecognition:
            {
                var gross = decimal.Round(request.Amount + request.TaxAmount, 2, MidpointRounding.AwayFromZero);
                entries.Add(new(Need(StandardAccountCodes.AccountsReceivable).Id, EntryDirection.Debit, gross,
                    request.ProjectTagId, request.Counterparty, request.DueDate, request.InvoiceNo, "Accrual AR"));
                entries.Add(new(Need(StandardAccountCodes.PrimaryOperatingRevenue).Id, EntryDirection.Credit, request.Amount,
                    request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Recognized revenue"));
                if (request.TaxAmount > 0)
                {
                    // Per 财会〔2016〕22号: General Taxpayers book output VAT to 222102; Small-Scale Taxpayers use top-level 2221 (no output-VAT sub-column).
                    var taxAcc = isGeneralTaxpayer
                        ? NeedTaxSub(StandardAccountCodes.VatOutputTax)
                        : Need(StandardAccountCodes.TaxesPayable);
                    entries.Add(new(taxAcc.Id, EntryDirection.Credit, request.TaxAmount,
                        request.ProjectTagId, request.Counterparty, null, request.InvoiceNo,
                        isGeneralTaxpayer ? "Output VAT (General Taxpayer)" : "Simplified VAT (Small-Scale Taxpayer)"));
                }
                break;
            }
            case VoucherTemplateKind.CustomerCollection:
                entries.Add(new(Need(StandardAccountCodes.Bank).Id, EntryDirection.Debit, request.Amount,
                    request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Customer bank receipt"));
                entries.Add(new(Need(StandardAccountCodes.AccountsReceivable).Id, EntryDirection.Credit, request.Amount,
                    request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "AR settlement"));
                break;

            case VoucherTemplateKind.PreSalesReimbursement:
            {
                var debitCode = string.IsNullOrWhiteSpace(request.ExpenseAccountCode)
                    ? StandardAccountCodes.SellingExpenses
                    : request.ExpenseAccountCode.Trim();
                var debitAccount = Need(debitCode);
                if (debitAccount.Category is not (AccountCategory.Expense or AccountCategory.Cost))
                {
                    throw new AccountingInvariantException("InvalidExpenseAccount",
                        $"Account '{debitAccount.Code}' is not an Expense or Cost account and cannot be used in the reimbursement template.");
                }
                var creditCode = request.PaidByEmployeeAdvance
                    ? StandardAccountCodes.OtherPayables
                    : StandardAccountCodes.Bank;

                // Debit line records the actual merchant/vendor on the invoice;
                // When paid personally by an employee, the credit 2241 liability MUST record the employee payee (never the merchant or project customer).
                var merchantCounterparty = TrimOrNull(request.Counterparty);
                string? creditCounterparty = merchantCounterparty;
                if (request.PaidByEmployeeAdvance)
                {
                    creditCounterparty = TrimOrNull(request.EmployeeReimbursementPayee);
                    if (creditCounterparty is null)
                    {
                        creditCounterparty = await db.Users
                            .Where(u => u.Id == actorUserId)
                            .Select(u => u.DisplayName)
                            .FirstOrDefaultAsync(cancellationToken) ?? actorUserId;
                    }
                }

                var grossTotal = decimal.Round(request.Amount + request.TaxAmount, 2, MidpointRounding.AwayFromZero);
                // Input VAT deduction is permitted ONLY for General Taxpayers holding a valid deductible VAT special invoice (never catering/hospitality/welfare)
                if (isGeneralTaxpayer && request.IsInputVatDeductible && request.TaxAmount > 0)
                {
                    entries.Add(new(debitAccount.Id, EntryDirection.Debit, request.Amount,
                        request.ProjectTagId, merchantCounterparty, null, request.InvoiceNo, "Expense / reimbursement (net of deductible input VAT)"));
                    entries.Add(new(NeedTaxSub(StandardAccountCodes.VatInputTax).Id, EntryDirection.Debit, request.TaxAmount,
                        request.ProjectTagId, merchantCounterparty, null, request.InvoiceNo, "Deductible input VAT (General Taxpayer special invoice)"));
                }
                else
                {
                    entries.Add(new(debitAccount.Id, EntryDirection.Debit, grossTotal,
                        request.ProjectTagId, merchantCounterparty, null, request.InvoiceNo, "Expense / reimbursement"));
                }
                entries.Add(new(Need(creditCode).Id, EntryDirection.Credit, grossTotal,
                    request.ProjectTagId, creditCounterparty, request.PaidByEmployeeAdvance ? request.DueDate : null, request.InvoiceNo,
                    request.PaidByEmployeeAdvance ? "Payable to employee (reimbursement)" : "Direct company bank payment"));
                break;
            }
            case VoucherTemplateKind.PrepaidRentUpfront:
            {
                // Article 43 of China's Accounting Standards for Small Enterprises: 1801 is strictly for amortization > 1 year; <= 1 year uses current asset 1123.
                var prepaidCode = request.IsLongTermOverOneYear
                    ? StandardAccountCodes.LongTermDeferredExpenses
                    : StandardAccountCodes.Prepayments;
                entries.Add(new(Need(prepaidCode).Id, EntryDirection.Debit, request.Amount,
                    request.ProjectTagId, request.Counterparty, null, request.InvoiceNo,
                    request.IsLongTermOverOneYear ? "Long-term prepaid rent (>1 year)" : "Short-term prepaid rent (<=1 year)"));
                entries.Add(new(Need(StandardAccountCodes.Bank).Id, EntryDirection.Credit, request.Amount,
                    request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Bank disbursement"));
                break;
            }
            case VoucherTemplateKind.PrepaidRentAmortization:
            {
                var prepaidCode = request.IsLongTermOverOneYear
                    ? StandardAccountCodes.LongTermDeferredExpenses
                    : StandardAccountCodes.Prepayments;
                entries.Add(new(Need(StandardAccountCodes.AdministrativeExpenses).Id, EntryDirection.Debit, request.Amount,
                    request.ProjectTagId, request.Counterparty, null, null, "Monthly rent amortization"));
                entries.Add(new(Need(prepaidCode).Id, EntryDirection.Credit, request.Amount,
                    request.ProjectTagId, request.Counterparty, null, null, "Amortization credit"));
                break;
            }
            case VoucherTemplateKind.HardwarePurchaseToInventory:
            {
                var grossTotal = decimal.Round(request.Amount + request.TaxAmount, 2, MidpointRounding.AwayFromZero);
                if (isGeneralTaxpayer && request.IsInputVatDeductible && request.TaxAmount > 0)
                {
                    entries.Add(new(Need(StandardAccountCodes.Inventory).Id, EntryDirection.Debit, request.Amount,
                        request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Hardware purchased into inventory (net of VAT)"));
                    entries.Add(new(NeedTaxSub(StandardAccountCodes.VatInputTax).Id, EntryDirection.Debit, request.TaxAmount,
                        request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Deductible input VAT (General Taxpayer)"));
                }
                else
                {
                    entries.Add(new(Need(StandardAccountCodes.Inventory).Id, EntryDirection.Debit, grossTotal,
                        request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Hardware purchased into inventory"));
                }
                entries.Add(new(Need(StandardAccountCodes.Bank).Id, EntryDirection.Credit, grossTotal,
                    request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Supplier bank payment"));
                break;
            }
            case VoucherTemplateKind.SupplierPrepayment:
                entries.Add(new(Need(StandardAccountCodes.Prepayments).Id, EntryDirection.Debit, request.Amount,
                    request.ProjectTagId, request.Counterparty, request.DueDate, request.InvoiceNo, "Supplier upfront prepayment"));
                entries.Add(new(Need(StandardAccountCodes.Bank).Id, EntryDirection.Credit, request.Amount,
                    request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Bank prepayment transfer"));
                break;

            case VoucherTemplateKind.SupplierInvoiceOffset:
            {
                var grossTotal = decimal.Round(request.Amount + request.TaxAmount, 2, MidpointRounding.AwayFromZero);
                if (request.PrepaymentOffsetAmount > grossTotal)
                {
                    throw new AccountingInvariantException("PrepaymentOffsetExceeded",
                        "Prepayment offset amount cannot exceed total accepted invoice amount.");
                }

                var debitCode = request.ChargeToInventory
                    ? StandardAccountCodes.Inventory
                    : StandardAccountCodes.ProjectFulfillmentCost;
                if (isGeneralTaxpayer && request.IsInputVatDeductible && request.TaxAmount > 0)
                {
                    entries.Add(new(Need(debitCode).Id, EntryDirection.Debit, request.Amount,
                        request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Accepted procurement / supplier invoice (net of VAT)"));
                    entries.Add(new(NeedTaxSub(StandardAccountCodes.VatInputTax).Id, EntryDirection.Debit, request.TaxAmount,
                        request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Deductible input VAT (General Taxpayer)"));
                }
                else
                {
                    entries.Add(new(Need(debitCode).Id, EntryDirection.Debit, grossTotal,
                        request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Accepted procurement / supplier invoice"));
                }

                if (request.PrepaymentOffsetAmount > 0)
                {
                    entries.Add(new(Need(StandardAccountCodes.Prepayments).Id, EntryDirection.Credit, request.PrepaymentOffsetAmount,
                        request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Offset supplier prepayment"));
                }

                var remainingPayable = decimal.Round(grossTotal - request.PrepaymentOffsetAmount, 2, MidpointRounding.AwayFromZero);
                if (remainingPayable > 0)
                {
                    entries.Add(new(Need(StandardAccountCodes.AccountsPayable).Id, EntryDirection.Credit, remainingPayable,
                        request.ProjectTagId, request.Counterparty, request.DueDate, request.InvoiceNo, "Remaining supplier payable"));
                }
                break;
            }
            case VoucherTemplateKind.SupplierFinalPayment:
                entries.Add(new(Need(StandardAccountCodes.AccountsPayable).Id, EntryDirection.Debit, request.Amount,
                    request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Settle supplier payable"));
                entries.Add(new(Need(StandardAccountCodes.Bank).Id, EntryDirection.Credit, request.Amount,
                    request.ProjectTagId, request.Counterparty, null, request.InvoiceNo, "Final supplier bank payment"));
                break;

            case VoucherTemplateKind.EmployeeReimbursementSettlement:
            {
                var employeePayee = TrimOrNull(request.EmployeeReimbursementPayee) ?? TrimOrNull(request.Counterparty);
                if (employeePayee is null)
                {
                    employeePayee = await db.Users
                        .Where(u => u.Id == actorUserId)
                        .Select(u => u.DisplayName)
                        .FirstOrDefaultAsync(cancellationToken) ?? actorUserId;
                }
                entries.Add(new(Need(StandardAccountCodes.OtherPayables).Id, EntryDirection.Debit, request.Amount,
                    request.ProjectTagId, employeePayee, null, request.InvoiceNo, "Settle employee reimbursement payable"));
                entries.Add(new(Need(StandardAccountCodes.Bank).Id, EntryDirection.Credit, request.Amount,
                    request.ProjectTagId, employeePayee, null, request.InvoiceNo, "Bank transfer to reimburse employee"));
                break;
            }

            default:
                throw new AccountingInvariantException("UnsupportedTemplate", $"Unsupported voucher template '{request.Template}'.");
        }

        return await CreateDraftAsync(
            new CreateVoucherDraftRequest(request.VoucherDate, request.Summary, request.SourceType, entries),
            actorUserId,
            cancellationToken);
    }

    public async Task<VoucherOperationResult> UpdateDraftAsync(
        int voucherId,
        UpdateVoucherDraftRequest request,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);

        var voucher = await db.Vouchers
                          .Include(v => v.Entries)
                          .FirstOrDefaultAsync(v => v.Id == voucherId, cancellationToken)
                      ?? throw new AccountingInvariantException("VoucherNotFound", "Voucher not found.");

        if (voucher.Status != VoucherStatus.Draft)
        {
            throw new AccountingInvariantException("PostedVoucherImmutable",
                "Posted or reversed vouchers are immutable. Create a reversing voucher to correct errors.");
        }

        if (voucher.SourceType == VoucherSourceType.Depreciation)
        {
            throw new AccountingInvariantException("SystemDraftImmutable",
                "System-generated depreciation drafts cannot be edited manually. Delete the draft or adjust the asset card instead.");
        }

        if (string.IsNullOrWhiteSpace(request.Summary))
        {
            throw new AccountingInvariantException("SummaryRequired", "Voucher summary is required.");
        }

        ValidateEntryInputs(request.Entries);

        var newPeriod = FormatPeriod(request.VoucherDate);
        await EnsurePeriodOpenAsync(voucher.AccountingPeriod, cancellationToken);
        await EnsurePeriodOpenAsync(newPeriod, cancellationToken);
        await EnsureAccountsAndProjectsValidAsync(request.Entries, cancellationToken);

        var warnings = await DetectDuplicateInvoicesAsync(request.Entries, excludeVoucherId: voucher.Id, cancellationToken);

        await using var tx = await BeginTransactionIfSupportedAsync(cancellationToken);

        voucher.VoucherDate = request.VoucherDate;
        voucher.Summary = request.Summary.Trim();
        voucher.AccountingPeriod = newPeriod;
        // Reset maker attribution to the last editor so Maker-Checker separation cannot be bypassed by editing another user's draft
        voucher.CreatedByUserId = actorUserId;

        var existingEntries = await db.VoucherEntries
            .Where(e => e.VoucherId == voucher.Id)
            .ToListAsync(cancellationToken);
        db.VoucherEntries.RemoveRange(existingEntries);
        await db.SaveChangesAsync(cancellationToken);

        var lineNo = 1;
        foreach (var entry in request.Entries)
        {
            db.VoucherEntries.Add(new VoucherEntry
            {
                VoucherId = voucher.Id,
                LineNo = lineNo++,
                AccountId = entry.AccountId,
                Direction = entry.Direction,
                Amount = decimal.Round(entry.Amount, 2, MidpointRounding.AwayFromZero),
                ProjectTagId = entry.ProjectTagId,
                Counterparty = TrimOrNull(entry.Counterparty),
                DueDate = entry.DueDate,
                InvoiceNo = TrimOrNull(entry.InvoiceNo),
                Memo = TrimOrNull(entry.Memo)
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        if (tx is not null)
        {
            await tx.CommitAsync(cancellationToken);
        }

        var loaded = await GetVoucherByIdAsync(voucher.Id, cancellationToken)
                     ?? throw new InvalidOperationException("Updated voucher could not be reloaded.");
        return new VoucherOperationResult(loaded, warnings);
    }

    public async Task DeleteDraftAsync(int voucherId, CancellationToken cancellationToken = default)
    {
        var voucher = await db.Vouchers
                          .FirstOrDefaultAsync(v => v.Id == voucherId, cancellationToken)
                      ?? throw new AccountingInvariantException("VoucherNotFound", "Voucher not found.");

        if (voucher.Status != VoucherStatus.Draft)
        {
            throw new AccountingInvariantException("PostedVoucherImmutable",
                "Posted or reversed vouchers cannot be deleted. Use voucher reversal instead.");
        }

        await EnsurePeriodOpenAsync(voucher.AccountingPeriod, cancellationToken);

        var hasPurchaseAssetRef = await db.AssetRegisterItems.AnyAsync(
            a => a.PurchaseVoucherId == voucherId,
            cancellationToken);
        if (hasPurchaseAssetRef)
        {
            throw new AccountingInvariantException("VoucherReferencedByAsset",
                "This draft voucher is referenced as the purchase voucher of an asset register card and cannot be deleted.");
        }

        await using var tx = await BeginTransactionIfSupportedAsync(cancellationToken);

        // Release any pending state-transition or disposal draft linkage cleanly (both InInventory and FixedAsset cards)
        var pendingTransitionAssets = await db.AssetRegisterItems
            .Where(a => a.StateChangedVoucherId == voucherId)
            .ToListAsync(cancellationToken);
        foreach (var asset in pendingTransitionAssets)
        {
            asset.StateChangedVoucherId = null;
            if (asset.State == AssetLifecycleState.InInventory)
            {
                asset.UsefulLifeMonths = null;
                asset.ResidualValue = 0m;
                asset.InServiceDate = null;
            }
        }

        // Release any payroll slip linkage if an unposted payroll accrual draft is discarded
        var linkedSlips = await db.PayrollSlips
            .Where(s => s.VoucherId == voucherId)
            .ToListAsync(cancellationToken);
        foreach (var slip in linkedSlips)
        {
            slip.VoucherId = null;
        }

        var entries = await db.VoucherEntries.Where(e => e.VoucherId == voucherId).ToListAsync(cancellationToken);
        var attachments = await db.VoucherAttachments.Where(a => a.VoucherId == voucherId).ToListAsync(cancellationToken);
        db.VoucherEntries.RemoveRange(entries);
        db.VoucherAttachments.RemoveRange(attachments);
        db.Vouchers.Remove(voucher);
        await db.SaveChangesAsync(cancellationToken);
        if (tx is not null)
        {
            await tx.CommitAsync(cancellationToken);
        }
    }

    public async Task<Voucher> PostVoucherAsync(
        int voucherId,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);

        for (var attempt = 0; attempt < MaxWordNoRetries; attempt++)
        {
            await using var tx = await BeginTransactionIfSupportedAsync(cancellationToken);
            try
            {
                var voucher = await db.Vouchers
                                  .Include(v => v.Entries)
                                  .ThenInclude(e => e.Account)
                                  .FirstOrDefaultAsync(v => v.Id == voucherId, cancellationToken)
                              ?? throw new AccountingInvariantException("VoucherNotFound", "Voucher not found.");

                if (voucher.Status != VoucherStatus.Draft)
                {
                    throw new AccountingInvariantException("VoucherAlreadyPosted",
                        "Only draft vouchers can be posted.");
                }

                // Invariant 3: Closed-period guard
                await EnsurePeriodOpenAsync(voucher.AccountingPeriod, cancellationToken);

                // Optional Maker-Checker separation (exempts scheduled Depreciation system drafts so admins can review & post them)
                var enforceSeparation = await globalSettings.GetBoolSettingAsync(SettingsMap.EnforceMakerCheckerSeparation);
                if (enforceSeparation &&
                    voucher.SourceType != VoucherSourceType.Depreciation &&
                    string.Equals(voucher.CreatedByUserId, actorUserId, StringComparison.Ordinal))
                {
                    throw new AccountingInvariantException("MakerCheckerViolation",
                        "Maker-checker separation is enabled: the accountant posting a voucher must differ from the draft creator.");
                }

                // Invariant 1: Strict Debit/Credit Balance on Posting
                var entries = voucher.Entries.ToList();
                if (entries.Count < 2)
                {
                    throw new AccountingInvariantException("InsufficientEntries",
                        "A voucher must have at least two entries before posting.");
                }

                if (entries.Any(e => e.Amount <= 0))
                {
                    throw new AccountingInvariantException("NonPositiveEntryAmount",
                        "Every voucher entry amount must be strictly greater than zero.");
                }

                var debitSum = entries.Where(e => e.Direction == EntryDirection.Debit).Sum(e => e.Amount);
                var creditSum = entries.Where(e => e.Direction == EntryDirection.Credit).Sum(e => e.Amount);
                if (debitSum <= 0 || debitSum != creditSum)
                {
                    throw new AccountingInvariantException("UnbalancedVoucher",
                        $"Debit total ({debitSum:N2}) must strictly equal credit total ({creditSum:N2}) and be greater than zero.");
                }

                // Invariant 4: Negative-balance / over-amortization prevention for accounts with AllowNegativeBalance == false
                await EnsureNoForbiddenNegativeBalancesAsync(entries, cancellationToken);

                // Synchronize linked hardware asset transitions & depreciation strictly on posting (Invariant 6 & 4)
                await ApplyAssetLifecycleUpdatesOnPostAsync(voucher, entries, cancellationToken);

                // Issue sequential statutory voucher number strictly on posting so deleted drafts never leave gaps
                voucher.WordNo = await GenerateNextPostedWordNoAsync(voucher.AccountingPeriod, cancellationToken);
                voucher.Status = VoucherStatus.Posted;
                voucher.PostedByUserId = actorUserId;
                voucher.PostedAtUtc = DateTime.UtcNow;

                // Mark linked confidential payroll slips as officially issued strictly upon posting
                if (voucher.SourceType == VoucherSourceType.Payroll)
                {
                    var linkedSlips = await db.PayrollSlips
                        .Where(s => s.VoucherId == voucher.Id)
                        .ToListAsync(cancellationToken);
                    foreach (var slip in linkedSlips)
                    {
                        slip.IssuedAtUtc = voucher.PostedAtUtc;
                    }
                }

                await db.SaveChangesAsync(cancellationToken);
                if (tx is not null)
                {
                    await tx.CommitAsync(cancellationToken);
                }

                return await GetVoucherByIdAsync(voucher.Id, cancellationToken)
                       ?? throw new InvalidOperationException("Posted voucher could not be reloaded.");
            }
            catch (DbUpdateException) when (attempt + 1 < MaxWordNoRetries)
            {
                if (tx is not null)
                {
                    await tx.RollbackAsync(cancellationToken);
                }
                db.ChangeTracker.Clear();
            }
        }

        throw new AccountingInvariantException("WordNoConflict", "Failed to allocate a unique statutory voucher number after retries.");
    }

    public async Task<Voucher> ReverseVoucherAsync(
        int voucherId,
        DateOnly reversalDate,
        string reason,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new AccountingInvariantException("ReversalReasonRequired", "A reversal reason is required.");
        }

        var original = await db.Vouchers
                           .Include(v => v.Entries)
                           .FirstOrDefaultAsync(v => v.Id == voucherId, cancellationToken)
                       ?? throw new AccountingInvariantException("VoucherNotFound", "Voucher not found.");

        if (original.Status == VoucherStatus.Draft)
        {
            throw new AccountingInvariantException("CannotReverseDraft",
                "Draft vouchers have not been posted; edit or delete the draft directly.");
        }

        if (original.Status == VoucherStatus.Reversed)
        {
            throw new AccountingInvariantException("VoucherAlreadyReversed",
                "This voucher has already been reversed.");
        }

        if (original.SourceType == VoucherSourceType.Reversal)
        {
            throw new AccountingInvariantException("CannotReverseReversal",
                "A reversing voucher cannot be reversed again.");
        }

        if (reversalDate < original.VoucherDate)
        {
            throw new AccountingInvariantException("ReversalDateBeforeOriginal",
                $"Reversal date ({reversalDate:yyyy-MM-dd}) cannot be earlier than the original voucher date ({original.VoucherDate:yyyy-MM-dd}).");
        }

        var reversalPeriod = FormatPeriod(reversalDate);
        await EnsurePeriodOpenAsync(reversalPeriod, cancellationToken);

        var originalEntries = original.Entries.OrderBy(e => e.LineNo).ToList();
        var originalAccountIds = originalEntries.Select(e => e.AccountId).Distinct().ToArray();
        var accountMap = await db.Accounts
            .Where(a => originalAccountIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, cancellationToken);

        // Validate asset-register reversal preconditions before ledger negative-balance checks so callers get precise asset guidance
        await ValidateAssetReversalPreconditionsAsync(original, originalEntries, accountMap, cancellationToken);

        // Invariant 4: Verify reversing entries will not violate AllowNegativeBalance or contra-asset bounds
        var simulatedReversalEntries = originalEntries.Select(entry => new VoucherEntry
        {
            VoucherId = 0,
            LineNo = entry.LineNo,
            AccountId = entry.AccountId,
            Account = accountMap[entry.AccountId],
            Direction = entry.Direction == EntryDirection.Debit ? EntryDirection.Credit : EntryDirection.Debit,
            Amount = entry.Amount,
            ProjectTagId = entry.ProjectTagId
        }).ToList();
        await EnsureNoForbiddenNegativeBalancesAsync(simulatedReversalEntries, cancellationToken);

        var summaryText = $"[Reversal of {original.WordNo}] {reason.Trim()}";
        if (summaryText.Length > 500)
        {
            summaryText = summaryText[..500];
        }

        for (var attempt = 0; attempt < MaxWordNoRetries; attempt++)
        {
            await using var revTx = await BeginTransactionIfSupportedAsync(cancellationToken);
            try
            {
                var trackedOriginal = await db.Vouchers
                    .Include(v => v.Entries)
                        .ThenInclude(e => e.Account)
                    .FirstAsync(v => v.Id == voucherId, cancellationToken);
                if (trackedOriginal.Status == VoucherStatus.Reversed)
                {
                    throw new AccountingInvariantException("VoucherAlreadyReversed",
                        "This voucher has already been reversed.");
                }

                // Revert linked asset register state and accumulated depreciation atomically with reversal
                await RevertAssetLifecycleUpdatesOnReverseAsync(trackedOriginal, cancellationToken);

                // Unbind linked payroll slips if a payroll accrual voucher is reversed so payroll can be re-accrued cleanly
                if (trackedOriginal.SourceType == VoucherSourceType.Payroll)
                {
                    var linkedSlips = await db.PayrollSlips
                        .Where(s => s.VoucherId == trackedOriginal.Id)
                        .ToListAsync(cancellationToken);
                    foreach (var slip in linkedSlips)
                    {
                        slip.VoucherId = null;
                        slip.IssuedAtUtc = null;
                    }
                }

                var reversalWordNo = await GenerateNextPostedWordNoAsync(reversalPeriod, cancellationToken);
                var reversal = new Voucher
                {
                    AccountingPeriod = reversalPeriod,
                    VoucherDate = reversalDate,
                    WordNo = reversalWordNo,
                    Summary = summaryText,
                    Status = VoucherStatus.Posted,
                    SourceType = VoucherSourceType.Reversal,
                    ReversedVoucherId = trackedOriginal.Id,
                    CreatedByUserId = actorUserId,
                    PostedByUserId = actorUserId,
                    PostedAtUtc = DateTime.UtcNow
                };
                db.Vouchers.Add(reversal);
                await db.SaveChangesAsync(cancellationToken);

                var lineNo = 1;
                foreach (var entry in trackedOriginal.Entries.OrderBy(e => e.LineNo))
                {
                    db.VoucherEntries.Add(new VoucherEntry
                    {
                        VoucherId = reversal.Id,
                        LineNo = lineNo++,
                        AccountId = entry.AccountId,
                        Direction = entry.Direction == EntryDirection.Debit ? EntryDirection.Credit : EntryDirection.Debit,
                        Amount = entry.Amount,
                        ProjectTagId = entry.ProjectTagId,
                        Counterparty = entry.Counterparty,
                        DueDate = entry.DueDate,
                        InvoiceNo = entry.InvoiceNo,
                        Memo = entry.Memo
                    });
                }

                trackedOriginal.Status = VoucherStatus.Reversed;
                trackedOriginal.ReversedVoucherId = reversal.Id;

                await db.SaveChangesAsync(cancellationToken);
                if (revTx is not null)
                {
                    await revTx.CommitAsync(cancellationToken);
                }

                return await GetVoucherByIdAsync(reversal.Id, cancellationToken)
                       ?? throw new InvalidOperationException("Reversing voucher could not be reloaded.");
            }
            catch (DbUpdateException) when (attempt + 1 < MaxWordNoRetries)
            {
                if (revTx is not null)
                {
                    await revTx.RollbackAsync(cancellationToken);
                }
                db.ChangeTracker.Clear();
            }
        }

        throw new AccountingInvariantException("WordNoConflict", "Failed to allocate a unique reversal voucher number after retries.");
    }

    public static string GetVoucherVaultSubfolder(int voucherId) => $"vouchers/voucher-{voucherId}";

    public static string GetAgentStagingVaultSubfolder(string userId)
    {
        var safeUser = new string(userId.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (string.IsNullOrEmpty(safeUser)) safeUser = "user";
        return $"agent-uploads/user-{safeUser}";
    }

    /// <summary>
    /// Securely migrates a file uploaded by the current user in the AI chat staging Vault folder into the
    /// target draft voucher's dedicated Vault subfolder, then links it with full SHA-256 duplicate detection.
    /// </summary>
    public async Task<(VoucherAttachment Attachment, IReadOnlyList<VoucherWarning> Warnings)> AttachStagedUserFileToDraftAsync(
        int voucherId,
        string ownerUserId,
        string stagedStoragePath,
        string fileName,
        AttachmentKind kind,
        CancellationToken cancellationToken = default)
    {
        var normalizedStaged = stagedStoragePath.Trim().Replace('\\', '/');
        var expectedUserSubfolder = GetAgentStagingVaultSubfolder(ownerUserId);
        string stagedPhysicalPath;
        try
        {
            stagedPhysicalPath = storageService.GetVaultSubfolderFilePhysicalPath(normalizedStaged, expectedUserSubfolder);
        }
        catch (ArgumentException)
        {
            throw new AccountingInvariantException("InvalidAttachmentPath",
                "Staged attachment path does not belong to the current user.");
        }

        if (!File.Exists(stagedPhysicalPath))
        {
            throw new AccountingInvariantException("AttachmentFileMissing",
                "Staged attachment file could not be located in the vault.");
        }

        var safeName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? normalizedStaged : fileName).Trim();
        var destinationLogicalPath = $"{GetVoucherVaultSubfolder(voucherId)}/{safeName}";
        var savedVoucherPath = await storageService.SaveFileFromPhysicalPath(
            stagedPhysicalPath,
            destinationLogicalPath,
            isVault: true,
            cancellationToken: cancellationToken);

        return await AttachFileToDraftAsync(voucherId, safeName, savedVoucherPath, kind, cancellationToken);
    }

    public async Task<(VoucherAttachment Attachment, IReadOnlyList<VoucherWarning> Warnings)> AttachFileToDraftAsync(
        int voucherId,
        string fileName,
        string vaultStoragePath,
        AttachmentKind kind,
        CancellationToken cancellationToken = default)
    {
        var voucher = await db.Vouchers.FirstOrDefaultAsync(v => v.Id == voucherId, cancellationToken)
                      ?? throw new AccountingInvariantException("VoucherNotFound", "Voucher not found.");

        if (voucher.Status != VoucherStatus.Draft)
        {
            throw new AccountingInvariantException("PostedVoucherImmutable",
                "Attachments can only be added to draft vouchers.");
        }

        var normalizedPath = vaultStoragePath.Trim().Replace('\\', '/');
        var expectedSubfolder = GetVoucherVaultSubfolder(voucherId);
        string physicalPath;
        try
        {
            physicalPath = storageService.GetVaultSubfolderFilePhysicalPath(normalizedPath, expectedSubfolder);
        }
        catch (ArgumentException)
        {
            throw new AccountingInvariantException("InvalidAttachmentPath",
                "Attachment path must belong to this voucher's dedicated Vault subfolder.");
        }

        if (!File.Exists(physicalPath))
        {
            throw new AccountingInvariantException("AttachmentFileMissing",
                "Uploaded attachment file could not be located in the vault.");
        }

        var alreadyOwned = await db.VoucherAttachments
            .AnyAsync(a => a.StoragePath == normalizedPath, cancellationToken);
        if (alreadyOwned)
        {
            throw new AccountingInvariantException("AttachmentPathAlreadyLinked",
                "This uploaded Vault file is already linked to a voucher.");
        }

        string sha256;
        await using (var stream = new FileStream(physicalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            sha256 = Convert.ToHexStringLower(hash);
        }

        var duplicateVouchers = await db.VoucherAttachments
            .Where(a => a.Sha256 == sha256 && a.VoucherId != voucherId && a.Voucher.Status != VoucherStatus.Reversed)
            .Select(a => a.Voucher.WordNo)
            .Distinct()
            .ToListAsync(cancellationToken);

        var warnings = new List<VoucherWarning>();
        if (duplicateVouchers.Count > 0)
        {
            warnings.Add(new VoucherWarning(
                "DuplicateAttachment",
                $"An identical file (SHA-256) is already attached to voucher(s): {string.Join(", ", duplicateVouchers)}."));
        }

        var attachment = new VoucherAttachment
        {
            VoucherId = voucherId,
            FileName = Path.GetFileName(fileName).Trim(),
            StoragePath = normalizedPath,
            Sha256 = sha256,
            Kind = kind
        };
        db.VoucherAttachments.Add(attachment);
        await db.SaveChangesAsync(cancellationToken);

        return (attachment, warnings);
    }

    public async Task<AccountingPeriodLock> ClosePeriodAsync(
        string period,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        ValidatePeriodFormat(period);

        var hasUnpostedDrafts = await db.Vouchers
            .AnyAsync(v => v.AccountingPeriod == period && v.Status == VoucherStatus.Draft, cancellationToken);
        if (hasUnpostedDrafts)
        {
            throw new AccountingInvariantException("UnpostedDraftsExist",
                $"Cannot close period {period} while unposted draft vouchers exist. Post or delete all drafts in {period} first.");
        }

        // Prevent skipping earlier open periods that contain voucher activity
        var earlierPeriodsWithVouchers = await db.Vouchers
            .Where(v => string.Compare(v.AccountingPeriod, period) < 0)
            .Select(v => v.AccountingPeriod)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (earlierPeriodsWithVouchers.Count > 0)
        {
            var closedEarlier = await db.AccountingPeriodLocks
                .Where(l => earlierPeriodsWithVouchers.Contains(l.Period) && l.IsClosed)
                .Select(l => l.Period)
                .ToHashSetAsync(cancellationToken);
            var openEarlier = earlierPeriodsWithVouchers
                .Where(p => !closedEarlier.Contains(p))
                .OrderBy(p => p, StringComparer.Ordinal)
                .FirstOrDefault();
            if (openEarlier is not null)
            {
                throw new AccountingInvariantException("PriorPeriodNotClosed",
                    $"Cannot close period {period} while earlier period {openEarlier} is still open. Close earlier periods in chronological order.");
            }
        }

        // Year-end (December) closing guard: verify fiscal-year Revenue/Expense accounts have been closed to 3103
        if (period.EndsWith("-12", StringComparison.Ordinal))
        {
            var yearStart = period[..4] + "-01";
            var pnlEntries = await db.VoucherEntries
                .Where(e => e.Voucher.Status != VoucherStatus.Draft &&
                            (e.Account.Category == AccountCategory.Revenue || e.Account.Category == AccountCategory.Expense) &&
                            string.Compare(e.Voucher.AccountingPeriod, yearStart) >= 0 &&
                            string.Compare(e.Voucher.AccountingPeriod, period) <= 0)
                .Select(e => new { e.AccountId, e.Direction, e.Amount })
                .ToListAsync(cancellationToken);

            var hasUnclosedPnl = pnlEntries
                .GroupBy(e => e.AccountId)
                .Any(g => g.Sum(x => x.Direction == EntryDirection.Credit ? x.Amount : -x.Amount) != 0m);
            if (hasUnclosedPnl)
            {
                throw new AccountingInvariantException("YearEndPnlNotClosed",
                    $"Cannot close December period {period} while unclosed P&L balances remain. Post the period-end P&L closing voucher to 3103 first.");
            }
        }

        var existing = await db.AccountingPeriodLocks.FirstOrDefaultAsync(p => p.Period == period, cancellationToken);
        if (existing is null)
        {
            existing = new AccountingPeriodLock
            {
                Period = period,
                IsClosed = true,
                ClosedByUserId = actorUserId,
                ClosedAtUtc = DateTime.UtcNow,
                ReopenedByUserId = null,
                ReopenedAtUtc = null,
                ReopenReason = null
            };
            db.AccountingPeriodLocks.Add(existing);
        }
        else
        {
            existing.IsClosed = true;
            existing.ClosedByUserId = actorUserId;
            existing.ClosedAtUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(cancellationToken);
        return existing;
    }

    public async Task<AccountingPeriodLock?> ReopenPeriodAsync(
        string period,
        string reason,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);
        ValidatePeriodFormat(period);
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new AccountingInvariantException("ReopenReasonRequired",
                "A reason is required when reopening a closed accounting period for audit compliance.");
        }

        var existing = await db.AccountingPeriodLocks.FirstOrDefaultAsync(p => p.Period == period, cancellationToken);
        if (existing is null)
        {
            return null;
        }

        // Preserve historical ClosedByUserId and ClosedAtUtc while recording full reopen audit trail
        existing.IsClosed = false;
        existing.ReopenedByUserId = actorUserId;
        existing.ReopenedAtUtc = DateTime.UtcNow;
        existing.ReopenReason = reason.Trim();
        await db.SaveChangesAsync(cancellationToken);
        return existing;
    }

    public async Task<Voucher?> GetVoucherByIdAsync(int voucherId, CancellationToken cancellationToken = default)
    {
        return await db.Vouchers
            .Include(v => v.CreatedByUser)
            .Include(v => v.PostedByUser)
            .Include(v => v.ReversedVoucher)
            .Include(v => v.Entries.OrderBy(e => e.LineNo))
                .ThenInclude(e => e.Account)
            .Include(v => v.Entries.OrderBy(e => e.LineNo))
                .ThenInclude(e => e.ProjectTag)
            .Include(v => v.Attachments)
            .FirstOrDefaultAsync(v => v.Id == voucherId, cancellationToken);
    }

    public async Task<IReadOnlyList<Voucher>> ListVouchersAsync(
        VoucherStatus? status = null,
        string? period = null,
        int? projectTagId = null,
        bool includeConfidentialPayroll = false,
        int take = 100,
        CancellationToken cancellationToken = default)
    {
        var query = db.Vouchers
            .Include(v => v.CreatedByUser)
            .Include(v => v.PostedByUser)
            .Include(v => v.Entries)
                .ThenInclude(e => e.Account)
            .Include(v => v.Entries)
                .ThenInclude(e => e.ProjectTag)
            .Include(v => v.Attachments)
            .AsQueryable();

        if (!includeConfidentialPayroll)
        {
            query = query.Where(v =>
                v.SourceType != VoucherSourceType.Payroll &&
                (v.ReversedVoucher == null || v.ReversedVoucher.SourceType != VoucherSourceType.Payroll) &&
                !v.Entries.Any(e => e.Account.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable)));
        }

        if (status.HasValue)
        {
            query = query.Where(v => v.Status == status.Value);
        }

        if (!string.IsNullOrWhiteSpace(period))
        {
            var normalized = period.Trim();
            query = query.Where(v => v.AccountingPeriod == normalized);
        }

        if (projectTagId.HasValue)
        {
            query = query.Where(v => v.Entries.Any(e => e.ProjectTagId == projectTagId.Value));
        }

        return await query
            .OrderByDescending(v => v.VoucherDate)
            .ThenByDescending(v => v.Id)
            .Take(Math.Clamp(take, 1, 500))
            .ToListAsync(cancellationToken);
    }

    public static bool IsConfidentialPayrollVoucher(Voucher voucher) =>
        voucher.SourceType == VoucherSourceType.Payroll ||
        voucher.ReversedVoucher?.SourceType == VoucherSourceType.Payroll ||
        voucher.Entries.Any(e => StandardAccountCodes.IsPayrollPayable(e.Account.Code));

    private async Task ApplyAssetLifecycleUpdatesOnPostAsync(
        Voucher voucher,
        IReadOnlyList<VoucherEntry> entries,
        CancellationToken cancellationToken)
    {
        // 1. State transition drafts linked via StateChangedVoucherId
        var linkedAssets = await db.AssetRegisterItems
            .Where(a => a.StateChangedVoucherId == voucher.Id)
            .ToListAsync(cancellationToken);

        foreach (var asset in linkedAssets)
        {
            if (asset.State == AssetLifecycleState.InInventory)
            {
                var cogsEntry = entries.FirstOrDefault(e =>
                    StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.PrimaryOperatingCost) &&
                    e.Direction == EntryDirection.Debit);
                if (cogsEntry is not null)
                {
                    asset.State = AssetLifecycleState.DeliveredToProject;
                    if (cogsEntry.ProjectTagId.HasValue)
                    {
                        asset.ProjectTagId = cogsEntry.ProjectTagId;
                    }
                }
                else if (entries.Any(e =>
                             StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.FixedAssets) &&
                             e.Direction == EntryDirection.Debit))
                {
                    asset.State = AssetLifecycleState.FixedAsset;
                }
            }
            else if (asset.State == AssetLifecycleState.FixedAsset &&
                     entries.Any(e =>
                         StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.FixedAssets) &&
                         e.Direction == EntryDirection.Credit))
            {
                asset.State = AssetLifecycleState.Disposed;
            }
        }

        // 2. Depreciation drafts: accumulate depreciation strictly upon posting, enforcing depreciable base limit
        if (voucher.SourceType == VoucherSourceType.Depreciation)
        {
            var depCreditEntries = entries
                .Where(e => StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.AccumulatedDepreciation) &&
                            e.Direction == EntryDirection.Credit)
                .ToList();

            foreach (var depEntry in depCreditEntries)
            {
                var assetId = ParseAssetIdFromMemo(depEntry.Memo);
                if (!assetId.HasValue)
                {
                    continue;
                }

                var asset = await db.AssetRegisterItems.FirstOrDefaultAsync(a => a.Id == assetId.Value, cancellationToken);
                if (asset is null)
                {
                    continue;
                }

                if (asset.State != AssetLifecycleState.FixedAsset)
                {
                    throw new AccountingInvariantException("CannotDepreciateNonFixedAsset",
                        $"Cannot post depreciation for asset '{asset.Name}' in state '{asset.State}'.");
                }

                var depreciableBase = decimal.Round(asset.Quantity * asset.UnitCost, 2, MidpointRounding.AwayFromZero) - asset.ResidualValue;
                if (asset.AccumulatedDepreciation + depEntry.Amount > depreciableBase)
                {
                    throw new AccountingInvariantException("OverDepreciationForbidden",
                        $"Posting depreciation would exceed depreciable base ({depreciableBase:N2}) for '{asset.Name}'.");
                }

                asset.AccumulatedDepreciation = decimal.Round(asset.AccumulatedDepreciation + depEntry.Amount, 2, MidpointRounding.AwayFromZero);
            }
        }
    }

    private async Task ValidateAssetReversalPreconditionsAsync(
        Voucher original,
        IReadOnlyList<VoucherEntry> originalEntries,
        IReadOnlyDictionary<int, Account> accountMap,
        CancellationToken cancellationToken)
    {
        var linkedAssets = await FindAssetsForVoucherAsync(original.Id, originalEntries, cancellationToken);
        var isCapitalization = originalEntries.Any(e =>
            accountMap.TryGetValue(e.AccountId, out var acc) &&
            StandardAccountCodes.Matches(acc.Code, StandardAccountCodes.FixedAssets) &&
            e.Direction == EntryDirection.Debit);

        if (isCapitalization)
        {
            foreach (var asset in linkedAssets)
            {
                if (asset.State == AssetLifecycleState.Disposed)
                {
                    throw new AccountingInvariantException("CannotReverseCapitalizationOfDisposedAsset",
                        $"Cannot reverse capitalization voucher for disposed asset '{asset.Name}'. Reverse the disposal voucher first.");
                }

                if (asset.AccumulatedDepreciation > 0m)
                {
                    throw new AccountingInvariantException("CannotReverseCapitalizationWithDepreciation",
                        $"Cannot reverse capitalization voucher for '{asset.Name}' while accumulated depreciation ({asset.AccumulatedDepreciation:N2}) is posted. Reverse its depreciation vouchers first.");
                }
            }
        }

        if (original.SourceType == VoucherSourceType.Depreciation)
        {
            foreach (var asset in linkedAssets)
            {
                if (asset.State == AssetLifecycleState.Disposed)
                {
                    throw new AccountingInvariantException("CannotReverseDepreciationOfDisposedAsset",
                        $"Cannot reverse depreciation for disposed asset '{asset.Name}'. Reverse the disposal voucher first.");
                }
            }
        }
    }

    private async Task RevertAssetLifecycleUpdatesOnReverseAsync(
        Voucher original,
        CancellationToken cancellationToken)
    {
        var entries = original.Entries.ToList();
        var linkedAssets = await FindAssetsForVoucherAsync(original.Id, entries, cancellationToken);

        var isCapitalization = entries.Any(e => StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.FixedAssets) && e.Direction == EntryDirection.Debit);
        var isDelivery = entries.Any(e => StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.PrimaryOperatingCost) && e.Direction == EntryDirection.Debit);
        var isDisposal = entries.Any(e => StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.FixedAssets) && e.Direction == EntryDirection.Credit);

        foreach (var asset in linkedAssets)
        {
            if (isCapitalization && asset.State == AssetLifecycleState.FixedAsset)
            {
                if (asset.AccumulatedDepreciation > 0m)
                {
                    throw new AccountingInvariantException("CannotReverseCapitalizationWithDepreciation",
                        $"Cannot reverse capitalization voucher for '{asset.Name}' while accumulated depreciation ({asset.AccumulatedDepreciation:N2}) is posted. Reverse its depreciation vouchers first.");
                }

                asset.State = AssetLifecycleState.InInventory;
                if (asset.StateChangedVoucherId == original.Id)
                {
                    asset.StateChangedVoucherId = null;
                }
                asset.UsefulLifeMonths = null;
                asset.ResidualValue = 0m;
                asset.InServiceDate = null;
            }
            else if (isDelivery && asset.State == AssetLifecycleState.DeliveredToProject)
            {
                asset.State = AssetLifecycleState.InInventory;
                if (asset.StateChangedVoucherId == original.Id)
                {
                    asset.StateChangedVoucherId = null;
                }
            }
            else if (isDisposal && asset.State == AssetLifecycleState.Disposed)
            {
                asset.State = AssetLifecycleState.FixedAsset;
                if (asset.StateChangedVoucherId == original.Id)
                {
                    asset.StateChangedVoucherId = null;
                }
            }
        }

        if (original.SourceType == VoucherSourceType.Depreciation)
        {
            var depCreditEntries = entries
                .Where(e => StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.AccumulatedDepreciation) &&
                            e.Direction == EntryDirection.Credit)
                .ToList();

            foreach (var depEntry in depCreditEntries)
            {
                var assetId = ParseAssetIdFromMemo(depEntry.Memo);
                if (!assetId.HasValue)
                {
                    continue;
                }

                var asset = await db.AssetRegisterItems.FirstOrDefaultAsync(a => a.Id == assetId.Value, cancellationToken);
                if (asset is null)
                {
                    continue;
                }

                if (asset.State == AssetLifecycleState.Disposed)
                {
                    throw new AccountingInvariantException("CannotReverseDepreciationOfDisposedAsset",
                        $"Cannot reverse depreciation for disposed asset '{asset.Name}'. Reverse the disposal voucher first.");
                }

                asset.AccumulatedDepreciation = Math.Max(0m, decimal.Round(asset.AccumulatedDepreciation - depEntry.Amount, 2, MidpointRounding.AwayFromZero));
            }
        }
    }

    private async Task<List<AssetRegisterItem>> FindAssetsForVoucherAsync(
        int voucherId,
        IReadOnlyList<VoucherEntry> entries,
        CancellationToken cancellationToken)
    {
        var memoAssetIds = entries
            .Select(e => ParseAssetIdFromMemo(e.Memo))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        return await db.AssetRegisterItems
            .Where(a => a.StateChangedVoucherId == voucherId || memoAssetIds.Contains(a.Id))
            .ToListAsync(cancellationToken);
    }

    private static int? ParseAssetIdFromMemo(string? memo)
    {
        if (string.IsNullOrWhiteSpace(memo))
        {
            return null;
        }

        const string marker = "[Asset#";
        var start = memo.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        var end = memo.IndexOf(']', start);
        if (end <= start)
        {
            return null;
        }

        return int.TryParse(memo[start..end], out var id) ? id : null;
    }

    private async Task EnsureNoForbiddenNegativeBalancesAsync(
        IReadOnlyList<VoucherEntry> pendingEntries,
        CancellationToken cancellationToken)
    {
        var guardedAccountIds = pendingEntries
            .Where(e => e.Account is { AllowNegativeBalance: false })
            .Select(e => e.AccountId)
            .Distinct()
            .ToArray();

        if (guardedAccountIds.Length > 0)
        {
            var guardedAccounts = await db.Accounts
                .Where(a => guardedAccountIds.Contains(a.Id))
                .ToDictionaryAsync(a => a.Id, cancellationToken);

            // Booked entries = Posted + Reversed (reversed originals and their reversals net out cleanly).
            var existingTotals = await db.VoucherEntries
                .Where(e => guardedAccountIds.Contains(e.AccountId) && e.Voucher.Status != VoucherStatus.Draft)
                .GroupBy(e => new { e.AccountId, e.Direction })
                .Select(g => new { g.Key.AccountId, g.Key.Direction, Total = g.Sum(x => x.Amount) })
                .ToListAsync(cancellationToken);

            foreach (var accountId in guardedAccountIds)
            {
                var account = guardedAccounts[accountId];
                var existingDebit = existingTotals
                    .Where(x => x.AccountId == accountId && x.Direction == EntryDirection.Debit)
                    .Sum(x => x.Total);
                var existingCredit = existingTotals
                    .Where(x => x.AccountId == accountId && x.Direction == EntryDirection.Credit)
                    .Sum(x => x.Total);

                var pendingDebit = pendingEntries
                    .Where(e => e.AccountId == accountId && e.Direction == EntryDirection.Debit)
                    .Sum(e => e.Amount);
                var pendingCredit = pendingEntries
                    .Where(e => e.AccountId == accountId && e.Direction == EntryDirection.Credit)
                    .Sum(e => e.Amount);

                var normalBalanceAfter = account.NormalBalance == EntryDirection.Debit
                    ? (existingDebit + pendingDebit) - (existingCredit + pendingCredit)
                    : (existingCredit + pendingCredit) - (existingDebit + pendingDebit);

                if (normalBalanceAfter < 0)
                {
                    throw new AccountingInvariantException(
                        "NegativeBalanceForbidden",
                        $"Posting would drive account {account.Code} ({account.Name}) into a negative balance ({normalBalanceAfter:N2}).");
                }
            }
        }

        // Contra-asset over-depreciation / over-amortization guard across all parent + sub-accounts (1602* <= 1601*, 1702* <= 1701*)
        await EnsureContraAssetDoesNotExceedGrossCostAsync(
            StandardAccountCodes.FixedAssets,
            StandardAccountCodes.AccumulatedDepreciation,
            pendingEntries,
            cancellationToken);
        await EnsureContraAssetDoesNotExceedGrossCostAsync(
            StandardAccountCodes.IntangibleAssets,
            StandardAccountCodes.AccumulatedAmortization,
            pendingEntries,
            cancellationToken);
    }

    private async Task EnsureContraAssetDoesNotExceedGrossCostAsync(
        string assetCodePrefix,
        string contraCodePrefix,
        IReadOnlyList<VoucherEntry> pendingEntries,
        CancellationToken cancellationToken)
    {
        var matchingAccounts = await db.Accounts
            .Where(a => a.Code.StartsWith(assetCodePrefix) || a.Code.StartsWith(contraCodePrefix))
            .ToListAsync(cancellationToken);

        var assetIds = matchingAccounts
            .Where(a => StandardAccountCodes.Matches(a.Code, assetCodePrefix))
            .Select(a => a.Id)
            .ToHashSet();
        var contraIds = matchingAccounts
            .Where(a => StandardAccountCodes.Matches(a.Code, contraCodePrefix))
            .Select(a => a.Id)
            .ToHashSet();

        if (assetIds.Count == 0 || contraIds.Count == 0)
        {
            return;
        }

        var touchesPair = pendingEntries.Any(e => assetIds.Contains(e.AccountId) || contraIds.Contains(e.AccountId));
        if (!touchesPair)
        {
            return;
        }

        var pairIds = assetIds.Union(contraIds).ToArray();
        var booked = await db.VoucherEntries
            .Where(e => pairIds.Contains(e.AccountId) && e.Voucher.Status != VoucherStatus.Draft)
            .GroupBy(e => new { e.AccountId, e.Direction })
            .Select(g => new { g.Key.AccountId, g.Key.Direction, Total = g.Sum(x => x.Amount) })
            .ToListAsync(cancellationToken);

        var grossDebit = booked.Where(x => assetIds.Contains(x.AccountId) && x.Direction == EntryDirection.Debit).Sum(x => x.Total)
                         + pendingEntries.Where(e => assetIds.Contains(e.AccountId) && e.Direction == EntryDirection.Debit).Sum(e => e.Amount);
        var grossCredit = booked.Where(x => assetIds.Contains(x.AccountId) && x.Direction == EntryDirection.Credit).Sum(x => x.Total)
                          + pendingEntries.Where(e => assetIds.Contains(e.AccountId) && e.Direction == EntryDirection.Credit).Sum(e => e.Amount);
        var grossCost = grossDebit - grossCredit;

        var contraCredit = booked.Where(x => contraIds.Contains(x.AccountId) && x.Direction == EntryDirection.Credit).Sum(x => x.Total)
                           + pendingEntries.Where(e => contraIds.Contains(e.AccountId) && e.Direction == EntryDirection.Credit).Sum(e => e.Amount);
        var contraDebit = booked.Where(x => contraIds.Contains(x.AccountId) && x.Direction == EntryDirection.Debit).Sum(x => x.Total)
                          + pendingEntries.Where(e => contraIds.Contains(e.AccountId) && e.Direction == EntryDirection.Debit).Sum(e => e.Amount);
        var accumulated = contraCredit - contraDebit;

        if (accumulated > grossCost)
        {
            throw new AccountingInvariantException(
                "OverDepreciationForbidden",
                $"Accumulated depreciation/amortization on {contraCodePrefix}* ({accumulated:N2}) cannot exceed original asset cost on {assetCodePrefix}* ({grossCost:N2}).");
        }
    }

    private async Task EnsurePeriodOpenAsync(string period, CancellationToken cancellationToken)
    {
        var isClosed = await db.AccountingPeriodLocks
            .AnyAsync(p => p.Period == period && p.IsClosed, cancellationToken);
        if (isClosed)
        {
            throw new AccountingInvariantException("PeriodClosed",
                $"Accounting period {period} is closed and locked against modifications.");
        }
    }

    private async Task EnsureAccountsAndProjectsValidAsync(
        IReadOnlyList<VoucherEntryDraftInput> entries,
        CancellationToken cancellationToken)
    {
        var accountIds = entries.Select(e => e.AccountId).Distinct().ToArray();
        var validAccounts = await db.Accounts
            .Where(a => accountIds.Contains(a.Id) && a.IsEnabled)
            .Select(a => a.Id)
            .ToHashSetAsync(cancellationToken);

        foreach (var accountId in accountIds)
        {
            if (!validAccounts.Contains(accountId))
            {
                throw new AccountingInvariantException("InvalidAccount", $"Account #{accountId} does not exist or is disabled.");
            }
        }

        var projectIds = entries
            .Where(e => e.ProjectTagId.HasValue)
            .Select(e => e.ProjectTagId!.Value)
            .Distinct()
            .ToArray();

        if (projectIds.Length > 0)
        {
            var validProjects = await db.ProjectTags
                .Where(p => projectIds.Contains(p.Id))
                .Select(p => p.Id)
                .ToHashSetAsync(cancellationToken);

            foreach (var projectId in projectIds)
            {
                if (!validProjects.Contains(projectId))
                {
                    throw new AccountingInvariantException("InvalidProjectTag", $"ProjectTag #{projectId} does not exist.");
                }
            }
        }
    }

    private async Task<List<VoucherWarning>> DetectDuplicateInvoicesAsync(
        IReadOnlyList<VoucherEntryDraftInput> entries,
        int? excludeVoucherId,
        CancellationToken cancellationToken)
    {
        var invoiceNos = entries
            .Select(e => TrimOrNull(e.InvoiceNo))
            .Where(x => x is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToArray();

        var warnings = new List<VoucherWarning>();
        if (invoiceNos.Length == 0)
        {
            return warnings;
        }

        // Only warn on debit expense/cost/inventory/AR/AP lines or any invoice reuse against active posted/draft vouchers
        var existing = await db.VoucherEntries
            .Where(e =>
                e.InvoiceNo != null &&
                invoiceNos.Contains(e.InvoiceNo) &&
                e.Voucher.Status != VoucherStatus.Reversed &&
                (!excludeVoucherId.HasValue || e.VoucherId != excludeVoucherId.Value))
            .Select(e => new { e.InvoiceNo, e.Voucher.WordNo })
            .Distinct()
            .ToListAsync(cancellationToken);

        foreach (var group in existing.GroupBy(x => x.InvoiceNo!, StringComparer.OrdinalIgnoreCase))
        {
            var wordNos = string.Join(", ", group.Select(x => x.WordNo).Distinct());
            warnings.Add(new VoucherWarning(
                "DuplicateInvoiceNo",
                $"Invoice number '{group.Key}' already appears on voucher(s): {wordNos}. Verify this is not a duplicate booking or reimbursement."));
        }

        return warnings;
    }

    private static string GenerateDraftWordNo() => $"草-{Guid.NewGuid():N}"[..10].ToUpperInvariant();

    private async Task<string> GenerateNextPostedWordNoAsync(string period, CancellationToken cancellationToken)
    {
        var compactPeriod = period.Replace("-", string.Empty);
        var prefix = $"记-{compactPeriod}-";
        var existingWordNos = await db.Vouchers
            .Where(v => v.AccountingPeriod == period &&
                        v.Status != VoucherStatus.Draft &&
                        v.WordNo.StartsWith(prefix))
            .Select(v => v.WordNo)
            .ToListAsync(cancellationToken);

        var maxSeq = 0;
        foreach (var wordNo in existingWordNos)
        {
            var suffix = wordNo[prefix.Length..];
            if (int.TryParse(suffix, out var seq) && seq > maxSeq)
            {
                maxSeq = seq;
            }
        }

        return $"{prefix}{maxSeq + 1:D4}";
    }

    private async Task<IDbContextTransaction?> BeginTransactionIfSupportedAsync(CancellationToken cancellationToken)
    {
        return db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
    }

    private static void ValidateEntryInputs(IReadOnlyList<VoucherEntryDraftInput> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.Amount <= 0)
            {
                throw new AccountingInvariantException("NonPositiveEntryAmount",
                    "Every voucher entry amount must be strictly greater than zero.");
            }
        }
    }

    private static void ValidatePeriodFormat(string period)
    {
        if (string.IsNullOrWhiteSpace(period) ||
            period.Length != 7 ||
            period[4] != '-' ||
            !DateOnly.TryParseExact(period + "-01", "yyyy-MM-dd", out _))
        {
            throw new AccountingInvariantException("InvalidPeriodFormat",
                "Accounting period must follow YYYY-MM format.");
        }
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
