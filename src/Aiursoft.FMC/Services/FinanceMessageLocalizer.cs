using System.Globalization;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.Scanner.Abstractions;
using Microsoft.Extensions.Localization;

namespace Aiursoft.FMC.Services;

/// <summary>
/// Centralized Dotlang-compatible localizer for domain invariant exceptions, voucher compliance warnings,
/// budget anomaly alerts, and statutory Excel export labels. All keys are static English string literals.
/// </summary>
public class FinanceMessageLocalizer(IStringLocalizer<FinanceMessageLocalizer> localizer) : IScopedDependency
{
    public string Localize(AccountingInvariantException ex) => ex.Code switch
    {
        "SummaryRequired" => localizer["Voucher summary is required."],
        "EntriesRequired" => localizer["At least one voucher entry is required."],
        "NonPositiveEntryAmount" => localizer["Every voucher entry amount must be strictly greater than zero."],
        "InsufficientEntries" => localizer["A voucher must have at least two entries before posting."],
        "UnbalancedVoucher" => localizer["Debit total must strictly equal credit total and be greater than zero."],
        "VoucherNotFound" => localizer["Voucher not found."],
        "VoucherAlreadyPosted" => localizer["Only draft vouchers can be posted."],
        "PostedVoucherImmutable" => localizer["Posted or reversed vouchers are immutable. Use voucher reversal to correct errors."],
        "SystemDraftImmutable" => localizer["System-generated depreciation drafts cannot be edited manually. Delete the draft or adjust the asset card instead."],
        "PeriodClosed" => localizer["The target accounting period is closed and locked against modifications."],
        "UnpostedDraftsExist" => localizer["Cannot close the period while unposted draft vouchers exist. Post or delete all drafts first."],
        "PriorPeriodNotClosed" => localizer["Cannot close this period while an earlier period with vouchers is still open. Close periods in chronological order."],
        "YearEndPnlNotClosed" => localizer["Cannot close December while unclosed P&L balances remain. Post the period-end P&L closing voucher to 3103 first."],
        "ReopenReasonRequired" => localizer["A reason is required when reopening a closed accounting period."],
        "MakerCheckerViolation" => localizer["Maker-checker separation is enabled: the accountant posting a voucher must differ from the draft creator."],
        "NegativeBalanceForbidden" => localizer["Posting would drive a guarded account (cash, bank, inventory, or asset) into a negative balance."],
        "OverDepreciationForbidden" => localizer["Accumulated depreciation or amortization cannot exceed the asset's depreciable base."],
        "CannotReverseDraft" => localizer["Draft vouchers have not been posted; edit or delete the draft directly."],
        "VoucherAlreadyReversed" => localizer["This voucher has already been reversed."],
        "CannotReverseReversal" => localizer["A reversing voucher cannot be reversed again."],
        "ReversalDateBeforeOriginal" => localizer["Reversal date cannot be earlier than the original voucher date."],
        "ReversalReasonRequired" => localizer["A reversal reason is required."],
        "InvalidAttachmentPath" => localizer["Attachment path must belong to this voucher's dedicated Vault subfolder."],
        "AttachmentPathAlreadyLinked" => localizer["This uploaded Vault file is already linked to a voucher."],
        "InvalidExpenseAccount" => localizer["The selected account is not an Expense or Cost account."],
        "PrepaymentOffsetExceeded" => localizer["Prepayment offset amount cannot exceed the total accepted invoice amount."],
        "ProjectNotFound" => localizer["Project tag not found."],
        "ProjectNameRequired" => localizer["Project name is required."],
        "DuplicateProjectCode" => localizer["Project code already exists."],
        "BudgetBaselineLocked" => localizer["Locked baseline budget lines are immutable. Append a forward-looking budget revision instead."],
        "BudgetLineProjectMismatch" => localizer["The selected budget line does not belong to this project."],
        "RevisionReasonRequired" => localizer["A reason is required for every budget forecast revision."],
        "InvalidAssetTransition" => localizer["Invalid hardware asset lifecycle transition."],
        "PendingTransitionDraftExists" => localizer["This hardware item already has a pending transition draft. Post or delete it first."],
        "CannotDepreciateNonFixedAsset" => localizer["Only Fixed Asset items may be depreciated."],
        "DuplicateDepreciationPeriod" => localizer["Depreciation for this asset in the selected period has already been drafted or posted."],
        "CannotReverseCapitalizationWithDepreciation" => localizer["Cannot reverse capitalization while depreciation is posted. Reverse depreciation vouchers first."],
        "CannotReverseCapitalizationOfDisposedAsset" => localizer["Cannot reverse capitalization of a disposed asset. Reverse disposal first."],
        "CannotReverseDepreciationOfDisposedAsset" => localizer["Cannot reverse depreciation of a disposed asset. Reverse disposal first."],
        "PayrollNotAccruedOrPosted" => localizer["All payroll slips for the period must have a posted accrual voucher before payout or remittance."],
        "DuplicatePayrollPayout" => localizer["A payroll payout voucher for this period already exists."],
        "DuplicateBenefitsRemittance" => localizer["A social security and housing fund remittance voucher for this period already exists."],
        "NoUnbookedPayrollSlips" => localizer["No unbooked payroll slips found for this period."],
        "InvalidCapitalizationSplit" => localizer["Each capitalization split must have a valid project and a ratio between 0 and 1."],
        "CapitalizationRatioExceeded" => localizer["Total project capitalization split ratio cannot exceed 1.0."],
        "AccountFieldsRequired" => localizer["Account code and name are required."],
        "InvalidAccountCode" => localizer["Account code may only contain digits, letters, dots, or hyphens."],
        "DuplicateAccountCode" => localizer["Account code already exists."],
        "SubAccountCodePrefixMismatch" => localizer["Sub-account code must start with its parent account code."],
        "CannotDisablePresetAccount" => localizer["System preset statutory accounts cannot be disabled."],
        _ => ex.Message
    };

    public string Localize(VoucherWarning warning) => warning.Code switch
    {
        "DuplicateInvoiceNo" => localizer["Duplicate invoice number detected: {0}", warning.Message],
        "DuplicateAttachment" => localizer["Duplicate attachment file (SHA-256) detected: {0}", warning.Message],
        "ShortUsefulLifeTaxWarning" => localizer["Useful life ({0} months) is shorter than the 36-month statutory tax minimum for electronic equipment (Article 60); note potential CIT tax-adjustment differences.", warning.Message],
        "DisposeWithoutMonthDepreciation" => localizer["Per Article 30 of China's Small Enterprise Accounting Standards, depreciate {0} for the disposal month before posting disposal.", warning.Message],
        _ => warning.Message
    };

    public string Localize(ProjectBudgetAnomaly anomaly)
    {
        var actual = anomaly.ActualAmount?.ToString("N2", CultureInfo.InvariantCulture) ?? "0.00";
        var budget = anomaly.BudgetAmount?.ToString("N2", CultureInfo.InvariantCulture) ?? "0.00";
        var pct = anomaly.VariancePercent?.ToString("N2", CultureInfo.InvariantCulture) ?? "0.00";

        return anomaly.Code switch
        {
            "SpendingCapExceeded" => localizer["Posted project spend (¥{0}) exceeded the Spending Cap (¥{1}) by {2}%.", actual, budget, pct],
            "SpendingCapProjectedBreach" => localizer["Posted plus pending draft spend (¥{0}) will exceed the Spending Cap (¥{1}) by {2}%.", actual, budget, pct],
            "SpendingCapNearLimit" => localizer["Posted spend has reached {0}% of the Spending Cap (¥{1}).", pct, budget],
            "BudgetForecastOverrun" => localizer["Actual project cost (¥{0}) exceeds forecast budget (¥{1}) by {2}%.", actual, budget, pct],
            "HardwareUnitPriceVariance" => localizer["Actual hardware unit cost (¥{0}) exceeded budgeted unit price (¥{1}) by {2}%.", actual, budget, pct],
            _ => anomaly.Message
        };
    }

    public string LocalizeReportLine(string code) => code switch
    {
        "5001+5051" => localizer["Operating Revenue"],
        "5401" => localizer["Less: Operating Cost"],
        "5403" => localizer["Less: Taxes and Surcharges"],
        "5601" => localizer["Less: Selling Expenses"],
        "5602" => localizer["Less: Administrative Expenses"],
        "5603" => localizer["Less: Financial Expenses"],
        "OP" => localizer["Operating Profit"],
        "5301" => localizer["Add: Non-Operating Income"],
        "5711" => localizer["Less: Non-Operating Expenses"],
        "PBT" => localizer["Profit Before Tax"],
        "5801" => localizer["Less: Income Tax Expense"],
        "NP" => localizer["Net Profit"],
        "1001+1002" => localizer["Monetary Funds (Cash & Bank)"],
        "1122" => localizer["Accounts Receivable"],
        "1123" => localizer["Prepayments"],
        "1221" => localizer["Other Receivables"],
        "1405+4001" => localizer["Inventory & WIP Project Costs"],
        "CA" => localizer["Total Current Assets"],
        "1601-1602" => localizer["Fixed Assets (Net Book Value)"],
        "1606" => localizer["Fixed Asset Liquidation"],
        "1701-1702" => localizer["Intangible Assets (Net)"],
        "1801" => localizer["Long-Term Deferred Expenses"],
        "OTHER-A" => localizer["Other Non-Current / Custom Assets"],
        "NCA" => localizer["Total Non-Current Assets"],
        "ASSETS" => localizer["Total Assets"],
        "2202" => localizer["Accounts Payable"],
        "2203" => localizer["Unearned Revenue (Customer Deposits)"],
        "2211" => localizer["Employee Payroll Payable"],
        "2221" => localizer["Taxes Payable"],
        "2241" => localizer["Other Payables"],
        "OTHER-L" => localizer["Other Custom Liabilities"],
        "LIAB" => localizer["Total Liabilities"],
        "3001" => localizer["Paid-In Capital"],
        "3103+3104" => localizer["Undistributed Profit (incl. Unclosed P&L)"],
        "OTHER-E" => localizer["Other Custom Equity"],
        "EQUITY" => localizer["Total Owner's Equity"],
        "L+E" => localizer["Total Liabilities & Owner's Equity"],
        _ => code
    };

    public string SheetVoucherJournal => localizer["Voucher Journal"];
    public string SheetTrialBalance => localizer["Trial Balance"];
    public string SheetIncomeStatement => localizer["Income Statement"];
    public string SheetBalanceSheet => localizer["Balance Sheet"];

    public string HeaderDate => localizer["Date"];
    public string HeaderVoucherNo => localizer["Voucher No."];
    public string HeaderSummary => localizer["Summary"];
    public string HeaderAccountCode => localizer["Account Code"];
    public string HeaderAccountName => localizer["Account Name"];
    public string HeaderDebit => localizer["Debit"];
    public string HeaderCredit => localizer["Credit"];
    public string HeaderProject => localizer["Project"];
    public string HeaderCounterparty => localizer["Counterparty"];
    public string HeaderInvoiceNo => localizer["Invoice No."];
    public string HeaderAttachments => localizer["Attachments"];
    public string HeaderCategory => localizer["Category"];
    public string HeaderNormal => localizer["Normal"];
    public string HeaderOpening => localizer["Opening"];
    public string HeaderPeriodDebit => localizer["Period Debit"];
    public string HeaderPeriodCredit => localizer["Period Credit"];
    public string HeaderEndingDebit => localizer["Ending Debit"];
    public string HeaderEndingCredit => localizer["Ending Credit"];
    public string HeaderSection => localizer["Section"];
    public string HeaderLineItem => localizer["Line Item"];
    public string HeaderPeriodAmount(string period) => localizer["Period ({0})", period];
    public string HeaderYtdAmount(string year) => localizer["YTD ({0})", year];
    public string HeaderEndingBalance(string period) => localizer["Ending ({0})", period];
    public string LabelTotal => localizer["TOTAL"];
    public string LabelBalanced => localizer["BALANCED (OK)"];
    public string LabelOutOfBalance => localizer["OUT OF BALANCE"];
    public string LabelAsset => localizer["Asset"];
    public string LabelLiability => localizer["Liability"];
    public string LabelEquity => localizer["Equity"];
    public string LabelCheck => localizer["CHECK"];
}
