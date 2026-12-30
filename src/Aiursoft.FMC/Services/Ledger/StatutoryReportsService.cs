using System.Globalization;
using Aiursoft.FMC.Entities;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Services.Ledger;

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record IncomeStatementLine(
    string Code,
    string LabelKey,
    decimal PeriodAmount,
    decimal YearToDateAmount,
    bool IsSubtotal = false);

public sealed record IncomeStatementReport(
    string Period,
    IReadOnlyList<IncomeStatementLine> Lines,
    decimal PeriodOperatingRevenue,
    decimal PeriodOperatingProfit,
    decimal PeriodProfitBeforeTax,
    decimal PeriodNetProfit,
    decimal YtdOperatingRevenue,
    decimal YtdOperatingProfit,
    decimal YtdProfitBeforeTax,
    decimal YtdNetProfit);

public sealed record BalanceSheetLine(
    string Code,
    string LabelKey,
    decimal EndingBalance,
    bool IsSubtotal = false);

public sealed record BalanceSheetReport(
    string Period,
    IReadOnlyList<BalanceSheetLine> AssetLines,
    IReadOnlyList<BalanceSheetLine> LiabilityLines,
    IReadOnlyList<BalanceSheetLine> EquityLines,
    decimal TotalCurrentAssets,
    decimal TotalNonCurrentAssets,
    decimal TotalAssets,
    decimal TotalLiabilities,
    decimal TotalEquity,
    decimal TotalLiabilitiesAndEquity,
    bool IsBalanced);

public sealed record VoucherJournalLine(
    int VoucherId,
    string WordNo,
    DateOnly VoucherDate,
    string AccountingPeriod,
    VoucherStatus Status,
    string Summary,
    int LineNo,
    string AccountCode,
    string AccountName,
    decimal DebitAmount,
    decimal CreditAmount,
    string? ProjectCode,
    string? Counterparty,
    string? InvoiceNo,
    string? Memo,
    string AttachmentNames);
// ReSharper restore NotAccessedPositionalProperty.Global

public class StatutoryReportsService(TemplateDbContext db) : IScopedDependency
{
    public async Task<IncomeStatementReport> GetIncomeStatementAsync(
        string period,
        CancellationToken cancellationToken = default)
    {
        var normalizedPeriod = NormalizePeriod(period);
        var yearStart = normalizedPeriod[..4] + "-01";

        // Per Chinese statutory reporting rules, the Income Statement reflects pre-closing P&L activity
        // and MUST exclude period-end closing vouchers transferring Revenue/Expense balances to 3103 本年利润.
        var entries = await db.VoucherEntries
            .Where(e => e.Voucher.Status != VoucherStatus.Draft &&
                        (e.Account.Category == AccountCategory.Revenue || e.Account.Category == AccountCategory.Expense) &&
                        string.Compare(e.Voucher.AccountingPeriod, yearStart) >= 0 &&
                        string.Compare(e.Voucher.AccountingPeriod, normalizedPeriod) <= 0 &&
                        !e.Voucher.Entries.Any(x => x.Account.Code.StartsWith(StandardAccountCodes.CurrentYearProfit)))
            .Select(e => new
            {
                e.Account.Code,
                e.Account.Category,
                e.Direction,
                e.Amount,
                e.Voucher.AccountingPeriod
            })
            .ToListAsync(cancellationToken);

        static string MapIncomeBucket(string code, AccountCategory category)
        {
            if (code.StartsWith(StandardAccountCodes.PrimaryOperatingRevenue, StringComparison.Ordinal) ||
                code.StartsWith(StandardAccountCodes.OtherOperatingRevenue, StringComparison.Ordinal))
                return "REV";
            if (code.StartsWith(StandardAccountCodes.PrimaryOperatingCost, StringComparison.Ordinal))
                return "COGS";
            if (code.StartsWith(StandardAccountCodes.TaxesAndSurcharges, StringComparison.Ordinal))
                return "TAX_SUR";
            if (code.StartsWith(StandardAccountCodes.SellingExpenses, StringComparison.Ordinal))
                return "SELL";
            if (code.StartsWith(StandardAccountCodes.AdministrativeExpenses, StringComparison.Ordinal))
                return "ADMIN";
            if (code.StartsWith(StandardAccountCodes.FinancialExpenses, StringComparison.Ordinal))
                return "FIN";
            if (code.StartsWith(StandardAccountCodes.NonOperatingIncome, StringComparison.Ordinal))
                return "NONOP_IN";
            if (code.StartsWith(StandardAccountCodes.NonOperatingExpenses, StringComparison.Ordinal))
                return "NONOP_OUT";
            if (code.StartsWith(StandardAccountCodes.IncomeTaxExpense, StringComparison.Ordinal))
                return "CIT";
            // Capture any custom/sub-account revenue or expense so Income Statement always reconciles with Balance Sheet
            return category == AccountCategory.Revenue ? "NONOP_IN" : "NONOP_OUT";
        }

        decimal SumBucket(string bucket, bool ytd, EntryDirection normal)
        {
            var filtered = entries.Where(e =>
                MapIncomeBucket(e.Code, e.Category) == bucket &&
                (ytd || string.Equals(e.AccountingPeriod, normalizedPeriod, StringComparison.Ordinal)));
            return filtered.Sum(e => e.Direction == normal ? e.Amount : -e.Amount);
        }

        // Current period
        var pOperatingRevenue = SumBucket("REV", false, EntryDirection.Credit);
        var pOperatingCost = SumBucket("COGS", false, EntryDirection.Debit);
        var pTaxesSurcharges = SumBucket("TAX_SUR", false, EntryDirection.Debit);
        var pSelling = SumBucket("SELL", false, EntryDirection.Debit);
        var pAdmin = SumBucket("ADMIN", false, EntryDirection.Debit);
        var pFinancial = SumBucket("FIN", false, EntryDirection.Debit);
        var pOperatingProfit = pOperatingRevenue - pOperatingCost - pTaxesSurcharges - pSelling - pAdmin - pFinancial;
        var pNonOpIncome = SumBucket("NONOP_IN", false, EntryDirection.Credit);
        var pNonOpExpense = SumBucket("NONOP_OUT", false, EntryDirection.Debit);
        var pProfitBeforeTax = pOperatingProfit + pNonOpIncome - pNonOpExpense;
        var pIncomeTax = SumBucket("CIT", false, EntryDirection.Debit);
        var pNetProfit = pProfitBeforeTax - pIncomeTax;

        // Year-to-date
        var yOperatingRevenue = SumBucket("REV", true, EntryDirection.Credit);
        var yOperatingCost = SumBucket("COGS", true, EntryDirection.Debit);
        var yTaxesSurcharges = SumBucket("TAX_SUR", true, EntryDirection.Debit);
        var ySelling = SumBucket("SELL", true, EntryDirection.Debit);
        var yAdmin = SumBucket("ADMIN", true, EntryDirection.Debit);
        var yFinancial = SumBucket("FIN", true, EntryDirection.Debit);
        var yOperatingProfit = yOperatingRevenue - yOperatingCost - yTaxesSurcharges - ySelling - yAdmin - yFinancial;
        var yNonOpIncome = SumBucket("NONOP_IN", true, EntryDirection.Credit);
        var yNonOpExpense = SumBucket("NONOP_OUT", true, EntryDirection.Debit);
        var yProfitBeforeTax = yOperatingProfit + yNonOpIncome - yNonOpExpense;
        var yIncomeTax = SumBucket("CIT", true, EntryDirection.Debit);
        var yNetProfit = yProfitBeforeTax - yIncomeTax;

        var lines = new List<IncomeStatementLine>
        {
            new("5001+5051", "Operating Revenue", pOperatingRevenue, yOperatingRevenue, IsSubtotal: true),
            new("5401", "Less: Operating Cost", pOperatingCost, yOperatingCost),
            new("5403", "Less: Taxes and Surcharges", pTaxesSurcharges, yTaxesSurcharges),
            new("5601", "Less: Selling Expenses", pSelling, ySelling),
            new("5602", "Less: Administrative Expenses", pAdmin, yAdmin),
            new("5603", "Less: Financial Expenses", pFinancial, yFinancial),
            new("OP", "Operating Profit", pOperatingProfit, yOperatingProfit, IsSubtotal: true),
            new("5301", "Add: Non-Operating Income", pNonOpIncome, yNonOpIncome),
            new("5711", "Less: Non-Operating Expenses", pNonOpExpense, yNonOpExpense),
            new("PBT", "Profit Before Tax", pProfitBeforeTax, yProfitBeforeTax, IsSubtotal: true),
            new("5801", "Less: Income Tax Expense", pIncomeTax, yIncomeTax),
            new("NP", "Net Profit", pNetProfit, yNetProfit, IsSubtotal: true)
        };

        return new IncomeStatementReport(
            normalizedPeriod,
            lines,
            pOperatingRevenue,
            pOperatingProfit,
            pProfitBeforeTax,
            pNetProfit,
            yOperatingRevenue,
            yOperatingProfit,
            yProfitBeforeTax,
            yNetProfit);
    }

    public async Task<BalanceSheetReport> GetBalanceSheetAsync(
        string period,
        CancellationToken cancellationToken = default)
    {
        var normalizedPeriod = NormalizePeriod(period);

        // Fetch entry-level counterparty for AR/AP reclassification per Small Enterprise Accounting Standards
        var booked = await db.VoucherEntries
            .Where(e => e.Voucher.Status != VoucherStatus.Draft &&
                        string.Compare(e.Voucher.AccountingPeriod, normalizedPeriod) <= 0)
            .Select(e => new
            {
                e.Account.Code,
                e.Account.Category,
                e.Direction,
                e.Amount,
                Counterparty = e.Counterparty ?? string.Empty
            })
            .ToListAsync(cancellationToken);

        decimal DebitMinusCredit(string codePrefix) =>
            booked.Where(x => x.Code.StartsWith(codePrefix, StringComparison.Ordinal) && x.Direction == EntryDirection.Debit).Sum(x => x.Amount) -
            booked.Where(x => x.Code.StartsWith(codePrefix, StringComparison.Ordinal) && x.Direction == EntryDirection.Credit).Sum(x => x.Amount);

        decimal CreditMinusDebit(string codePrefix) => -DebitMinusCredit(codePrefix);

        // Reclassify AR (1122) & Unearned Revenue (2203) by NON-EMPTY counterparty debit/credit balance;
        // entries without a counterparty never net against each other across accounts (e.g. opening balances / general deposits).
        decimal arReclassified = 0m;
        decimal unearnedReclassified = 0m;
        foreach (var entry in booked.Where(x => string.IsNullOrWhiteSpace(x.Counterparty)))
        {
            if (StandardAccountCodes.Matches(entry.Code, StandardAccountCodes.AccountsReceivable))
                arReclassified += entry.Direction == EntryDirection.Debit ? entry.Amount : -entry.Amount;
            else if (StandardAccountCodes.Matches(entry.Code, StandardAccountCodes.UnearnedRevenue))
                unearnedReclassified += entry.Direction == EntryDirection.Credit ? entry.Amount : -entry.Amount;
        }
        foreach (var group in booked
                     .Where(x => !string.IsNullOrWhiteSpace(x.Counterparty) &&
                                 (StandardAccountCodes.Matches(x.Code, StandardAccountCodes.AccountsReceivable) ||
                                  StandardAccountCodes.Matches(x.Code, StandardAccountCodes.UnearnedRevenue)))
                     .GroupBy(x => x.Counterparty.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var netDebit = group.Sum(x => x.Direction == EntryDirection.Debit ? x.Amount : -x.Amount);
            if (netDebit >= 0m) arReclassified += netDebit;
            else unearnedReclassified += -netDebit;
        }

        // Reclassify Prepayments (1123) & AP (2202) by NON-EMPTY counterparty; empty-counterparty 1123 (e.g. prepaid rent) stays on 1123
        decimal prepaymentsReclassified = 0m;
        decimal apReclassified = 0m;
        foreach (var entry in booked.Where(x => string.IsNullOrWhiteSpace(x.Counterparty)))
        {
            if (StandardAccountCodes.Matches(entry.Code, StandardAccountCodes.Prepayments))
                prepaymentsReclassified += entry.Direction == EntryDirection.Debit ? entry.Amount : -entry.Amount;
            else if (StandardAccountCodes.Matches(entry.Code, StandardAccountCodes.AccountsPayable))
                apReclassified += entry.Direction == EntryDirection.Credit ? entry.Amount : -entry.Amount;
        }
        foreach (var group in booked
                     .Where(x => !string.IsNullOrWhiteSpace(x.Counterparty) &&
                                 (StandardAccountCodes.Matches(x.Code, StandardAccountCodes.Prepayments) ||
                                  StandardAccountCodes.Matches(x.Code, StandardAccountCodes.AccountsPayable)))
                     .GroupBy(x => x.Counterparty.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var netDebit = group.Sum(x => x.Direction == EntryDirection.Debit ? x.Amount : -x.Amount);
            if (netDebit >= 0m) prepaymentsReclassified += netDebit;
            else apReclassified += -netDebit;
        }

        // Reclassify Other Receivables (1221) & Other Payables (2241) by NON-EMPTY counterparty
        decimal otherArReclassified = 0m;
        decimal otherPayablesReclassified = 0m;
        foreach (var entry in booked.Where(x => string.IsNullOrWhiteSpace(x.Counterparty)))
        {
            if (StandardAccountCodes.Matches(entry.Code, StandardAccountCodes.OtherReceivables))
                otherArReclassified += entry.Direction == EntryDirection.Debit ? entry.Amount : -entry.Amount;
            else if (StandardAccountCodes.Matches(entry.Code, StandardAccountCodes.OtherPayables))
                otherPayablesReclassified += entry.Direction == EntryDirection.Credit ? entry.Amount : -entry.Amount;
        }
        foreach (var group in booked
                     .Where(x => !string.IsNullOrWhiteSpace(x.Counterparty) &&
                                 (StandardAccountCodes.Matches(x.Code, StandardAccountCodes.OtherReceivables) ||
                                  StandardAccountCodes.Matches(x.Code, StandardAccountCodes.OtherPayables)))
                     .GroupBy(x => x.Counterparty.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var netDebit = group.Sum(x => x.Direction == EntryDirection.Debit ? x.Amount : -x.Amount);
            if (netDebit >= 0m) otherArReclassified += netDebit;
            else otherPayablesReclassified += -netDebit;
        }

        // Current Assets
        var cashAndBank = DebitMinusCredit(StandardAccountCodes.Cash) + DebitMinusCredit(StandardAccountCodes.Bank);
        var inventoryAndWip = DebitMinusCredit(StandardAccountCodes.Inventory) + DebitMinusCredit(StandardAccountCodes.ProjectFulfillmentCost);
        var totalCurrentAssets = cashAndBank + arReclassified + prepaymentsReclassified + otherArReclassified + inventoryAndWip;

        // Non-Current Assets
        var fixedAssetsNet = DebitMinusCredit(StandardAccountCodes.FixedAssets) - CreditMinusDebit(StandardAccountCodes.AccumulatedDepreciation);
        var fixedLiquidation = DebitMinusCredit(StandardAccountCodes.FixedAssetLiquidation);
        var intangiblesNet = DebitMinusCredit(StandardAccountCodes.IntangibleAssets) - CreditMinusDebit(StandardAccountCodes.AccumulatedAmortization);
        var longTermDeferred = DebitMinusCredit(StandardAccountCodes.LongTermDeferredExpenses);

        static bool MatchesAny(string code, string[] prefixes) =>
            prefixes.Any(p => code.StartsWith(p, StringComparison.Ordinal));

        string[] knownAssetPrefixes =
        [
            StandardAccountCodes.Cash, StandardAccountCodes.Bank, StandardAccountCodes.AccountsReceivable,
            StandardAccountCodes.Prepayments, StandardAccountCodes.OtherReceivables, StandardAccountCodes.Inventory,
            StandardAccountCodes.ProjectFulfillmentCost, StandardAccountCodes.FixedAssets, StandardAccountCodes.AccumulatedDepreciation,
            StandardAccountCodes.FixedAssetLiquidation, StandardAccountCodes.IntangibleAssets, StandardAccountCodes.AccumulatedAmortization,
            StandardAccountCodes.LongTermDeferredExpenses
        ];
        var otherCustomAssets = booked
            .Where(x => (x.Category == AccountCategory.Asset || x.Category == AccountCategory.Cost) && !MatchesAny(x.Code, knownAssetPrefixes))
            .Sum(x => x.Direction == EntryDirection.Debit ? x.Amount : -x.Amount);

        var totalNonCurrentAssets = fixedAssetsNet + fixedLiquidation + intangiblesNet + longTermDeferred + otherCustomAssets;
        var totalAssets = totalCurrentAssets + totalNonCurrentAssets;

        // Liabilities
        var payrollPayable = CreditMinusDebit(StandardAccountCodes.EmployeePayrollPayable);
        var taxesPayable = CreditMinusDebit(StandardAccountCodes.TaxesPayable);

        string[] knownLiabilityPrefixes =
        [
            StandardAccountCodes.AccountsPayable, StandardAccountCodes.UnearnedRevenue,
            StandardAccountCodes.EmployeePayrollPayable, StandardAccountCodes.TaxesPayable,
            StandardAccountCodes.OtherPayables
        ];
        var otherCustomLiabilities = booked
            .Where(x => x.Category == AccountCategory.Liability && !MatchesAny(x.Code, knownLiabilityPrefixes))
            .Sum(x => x.Direction == EntryDirection.Credit ? x.Amount : -x.Amount);
        var totalLiabilities = apReclassified + unearnedReclassified + payrollPayable + taxesPayable + otherPayablesReclassified + otherCustomLiabilities;

        // Equity (includes unclosed cumulative P&L so Assets == Liabilities + Equity holds at all times)
        var paidInCapital = CreditMinusDebit(StandardAccountCodes.PaidInCapital);
        var closedProfitAccounts = CreditMinusDebit(StandardAccountCodes.CurrentYearProfit) + CreditMinusDebit(StandardAccountCodes.RetainedEarnings);
        var unclosedNetProfit = booked
            .Where(x => x.Category is AccountCategory.Revenue or AccountCategory.Expense)
            .Sum(x => x.Direction == EntryDirection.Credit ? x.Amount : -x.Amount);

        string[] knownEquityPrefixes =
        [
            StandardAccountCodes.PaidInCapital, StandardAccountCodes.CurrentYearProfit, StandardAccountCodes.RetainedEarnings
        ];
        var otherCustomEquity = booked
            .Where(x => x.Category == AccountCategory.Equity && !MatchesAny(x.Code, knownEquityPrefixes))
            .Sum(x => x.Direction == EntryDirection.Credit ? x.Amount : -x.Amount);

        var undistributedProfit = closedProfitAccounts + unclosedNetProfit;
        var totalEquity = paidInCapital + undistributedProfit + otherCustomEquity;
        var totalLiabilitiesAndEquity = totalLiabilities + totalEquity;

        var assetLines = new List<BalanceSheetLine>
        {
            new("1001+1002", "Monetary Funds (Cash & Bank)", cashAndBank),
            new("1122", "Accounts Receivable", arReclassified),
            new("1123", "Prepayments", prepaymentsReclassified),
            new("1221", "Other Receivables", otherArReclassified),
            new("1405+4001", "Inventory & WIP Project Costs", inventoryAndWip),
            new("CA", "Total Current Assets", totalCurrentAssets, IsSubtotal: true),
            new("1601-1602", "Fixed Assets (Net Book Value)", fixedAssetsNet),
            new("1606", "Fixed Asset Liquidation", fixedLiquidation),
            new("1701-1702", "Intangible Assets (Net)", intangiblesNet),
            new("1801", "Long-Term Deferred Expenses", longTermDeferred)
        };
        if (otherCustomAssets != 0m)
        {
            assetLines.Add(new("OTHER-A", "Other Non-Current / Custom Assets", otherCustomAssets));
        }
        assetLines.Add(new("NCA", "Total Non-Current Assets", totalNonCurrentAssets, IsSubtotal: true));
        assetLines.Add(new("ASSETS", "Total Assets", totalAssets, IsSubtotal: true));

        var liabilityLines = new List<BalanceSheetLine>
        {
            new("2202", "Accounts Payable", apReclassified),
            new("2203", "Unearned Revenue (Customer Deposits)", unearnedReclassified),
            new("2211", "Employee Payroll Payable", payrollPayable),
            new("2221", "Taxes Payable", taxesPayable),
            new("2241", "Other Payables", otherPayablesReclassified)
        };
        if (otherCustomLiabilities != 0m)
        {
            liabilityLines.Add(new("OTHER-L", "Other Custom Liabilities", otherCustomLiabilities));
        }
        liabilityLines.Add(new("LIAB", "Total Liabilities", totalLiabilities, IsSubtotal: true));

        var equityLines = new List<BalanceSheetLine>
        {
            new("3001", "Paid-In Capital", paidInCapital),
            new("3103+3104", "Undistributed Profit (incl. Unclosed P&L)", undistributedProfit)
        };
        if (otherCustomEquity != 0m)
        {
            equityLines.Add(new("OTHER-E", "Other Custom Equity", otherCustomEquity));
        }
        equityLines.Add(new("EQUITY", "Total Owner's Equity", totalEquity, IsSubtotal: true));
        equityLines.Add(new("L+E", "Total Liabilities & Owner's Equity", totalLiabilitiesAndEquity, IsSubtotal: true));

        return new BalanceSheetReport(
            normalizedPeriod,
            assetLines,
            liabilityLines,
            equityLines,
            totalCurrentAssets,
            totalNonCurrentAssets,
            totalAssets,
            totalLiabilities,
            totalEquity,
            totalLiabilitiesAndEquity,
            totalAssets == totalLiabilitiesAndEquity);
    }

    public async Task<IReadOnlyList<VoucherJournalLine>> GetVoucherJournalAsync(
        string startPeriod,
        string endPeriod,
        bool includeConfidentialPayroll,
        bool redactPayrollInsteadOfOmitting = false,
        CancellationToken cancellationToken = default)
    {
        var start = NormalizePeriod(startPeriod);
        var end = NormalizePeriod(endPeriod);

        var query = db.Vouchers
            .Where(v => v.Status != VoucherStatus.Draft &&
                        string.Compare(v.AccountingPeriod, start) >= 0 &&
                        string.Compare(v.AccountingPeriod, end) <= 0)
            .Include(v => v.ReversedVoucher)
            .Include(v => v.Entries)
                .ThenInclude(e => e.Account)
            .Include(v => v.Entries)
                .ThenInclude(e => e.ProjectTag)
            .Include(v => v.Attachments)
            .AsQueryable();

        if (!includeConfidentialPayroll && !redactPayrollInsteadOfOmitting)
        {
            query = query.Where(v =>
                v.SourceType != VoucherSourceType.Payroll &&
                (v.ReversedVoucher == null || v.ReversedVoucher.SourceType != VoucherSourceType.Payroll) &&
                !v.Entries.Any(e => e.Account.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable)));
        }

        var vouchers = await query
            .OrderBy(v => v.VoucherDate)
            .ThenBy(v => v.WordNo)
            .ToListAsync(cancellationToken);

        var lines = new List<VoucherJournalLine>();
        foreach (var v in vouchers)
        {
            var isPayroll = VoucherService.IsConfidentialPayrollVoucher(v);
            var redact = !includeConfidentialPayroll && isPayroll;

            var attIndex = redact ? string.Empty : string.Join("; ", v.Attachments.Select(a => a.FileName));
            foreach (var e in v.Entries.OrderBy(x => x.LineNo))
            {
                lines.Add(new VoucherJournalLine(
                    v.Id,
                    v.WordNo,
                    v.VoucherDate,
                    v.AccountingPeriod,
                    v.Status,
                    redact ? "Aggregated Payroll Entry (Confidential)" : v.Summary,
                    e.LineNo,
                    e.Account.Code,
                    e.Account.Name,
                    e.Direction == EntryDirection.Debit ? e.Amount : 0m,
                    e.Direction == EntryDirection.Credit ? e.Amount : 0m,
                    e.ProjectTag?.Code,
                    redact ? null : e.Counterparty,
                    redact ? null : e.InvoiceNo,
                    redact ? null : e.Memo,
                    attIndex));
            }
        }

        return lines;
    }

    public static string NormalizePeriod(string? period)
    {
        if (string.IsNullOrWhiteSpace(period))
        {
            return ChinaCalendar.CurrentPeriod();
        }

        var trimmed = period.Trim();
        if (trimmed.Length == 7 && DateOnly.TryParseExact(trimmed + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return trimmed;
        }

        throw new AccountingInvariantException("InvalidPeriodFormat", "Accounting period must follow YYYY-MM format.");
    }
}
