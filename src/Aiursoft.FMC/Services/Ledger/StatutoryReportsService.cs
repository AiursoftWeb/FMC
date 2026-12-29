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

        var entries = await db.VoucherEntries
            .Where(e => e.Voucher.Status != VoucherStatus.Draft &&
                        (e.Account.Category == AccountCategory.Revenue || e.Account.Category == AccountCategory.Expense) &&
                        string.Compare(e.Voucher.AccountingPeriod, yearStart) >= 0 &&
                        string.Compare(e.Voucher.AccountingPeriod, normalizedPeriod) <= 0)
            .Select(e => new
            {
                e.Account.Code,
                e.Account.Category,
                e.Direction,
                e.Amount,
                e.Voucher.AccountingPeriod
            })
            .ToListAsync(cancellationToken);

        decimal SumNet(string code, bool ytd, EntryDirection normal)
        {
            var filtered = entries.Where(e =>
                string.Equals(e.Code, code, StringComparison.Ordinal) &&
                (ytd || string.Equals(e.AccountingPeriod, normalizedPeriod, StringComparison.Ordinal)));
            return filtered.Sum(e => e.Direction == normal ? e.Amount : -e.Amount);
        }

        // Current period
        var pRevPrimary = SumNet(StandardAccountCodes.PrimaryOperatingRevenue, false, EntryDirection.Credit);
        var pRevOther = SumNet(StandardAccountCodes.OtherOperatingRevenue, false, EntryDirection.Credit);
        var pOperatingRevenue = pRevPrimary + pRevOther;
        var pOperatingCost = SumNet(StandardAccountCodes.PrimaryOperatingCost, false, EntryDirection.Debit);
        var pTaxesSurcharges = SumNet(StandardAccountCodes.TaxesAndSurcharges, false, EntryDirection.Debit);
        var pSelling = SumNet(StandardAccountCodes.SellingExpenses, false, EntryDirection.Debit);
        var pAdmin = SumNet(StandardAccountCodes.AdministrativeExpenses, false, EntryDirection.Debit);
        var pFinancial = SumNet(StandardAccountCodes.FinancialExpenses, false, EntryDirection.Debit);
        var pOperatingProfit = pOperatingRevenue - pOperatingCost - pTaxesSurcharges - pSelling - pAdmin - pFinancial;
        var pNonOpIncome = SumNet(StandardAccountCodes.NonOperatingIncome, false, EntryDirection.Credit);
        var pNonOpExpense = SumNet(StandardAccountCodes.NonOperatingExpenses, false, EntryDirection.Debit);
        var pProfitBeforeTax = pOperatingProfit + pNonOpIncome - pNonOpExpense;
        var pIncomeTax = SumNet(StandardAccountCodes.IncomeTaxExpense, false, EntryDirection.Debit);
        var pNetProfit = pProfitBeforeTax - pIncomeTax;

        // Year-to-date
        var yRevPrimary = SumNet(StandardAccountCodes.PrimaryOperatingRevenue, true, EntryDirection.Credit);
        var yRevOther = SumNet(StandardAccountCodes.OtherOperatingRevenue, true, EntryDirection.Credit);
        var yOperatingRevenue = yRevPrimary + yRevOther;
        var yOperatingCost = SumNet(StandardAccountCodes.PrimaryOperatingCost, true, EntryDirection.Debit);
        var yTaxesSurcharges = SumNet(StandardAccountCodes.TaxesAndSurcharges, true, EntryDirection.Debit);
        var ySelling = SumNet(StandardAccountCodes.SellingExpenses, true, EntryDirection.Debit);
        var yAdmin = SumNet(StandardAccountCodes.AdministrativeExpenses, true, EntryDirection.Debit);
        var yFinancial = SumNet(StandardAccountCodes.FinancialExpenses, true, EntryDirection.Debit);
        var yOperatingProfit = yOperatingRevenue - yOperatingCost - yTaxesSurcharges - ySelling - yAdmin - yFinancial;
        var yNonOpIncome = SumNet(StandardAccountCodes.NonOperatingIncome, true, EntryDirection.Credit);
        var yNonOpExpense = SumNet(StandardAccountCodes.NonOperatingExpenses, true, EntryDirection.Debit);
        var yProfitBeforeTax = yOperatingProfit + yNonOpIncome - yNonOpExpense;
        var yIncomeTax = SumNet(StandardAccountCodes.IncomeTaxExpense, true, EntryDirection.Debit);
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

        var booked = await db.VoucherEntries
            .Where(e => e.Voucher.Status != VoucherStatus.Draft &&
                        string.Compare(e.Voucher.AccountingPeriod, normalizedPeriod) <= 0)
            .GroupBy(e => new { e.Account.Code, e.Account.Category, e.Direction })
            .Select(g => new { g.Key.Code, g.Key.Category, g.Key.Direction, Total = g.Sum(x => x.Amount) })
            .ToListAsync(cancellationToken);

        decimal DebitMinusCredit(string code) =>
            booked.Where(x => x.Code == code && x.Direction == EntryDirection.Debit).Sum(x => x.Total) -
            booked.Where(x => x.Code == code && x.Direction == EntryDirection.Credit).Sum(x => x.Total);

        decimal CreditMinusDebit(string code) => -DebitMinusCredit(code);

        // Current Assets
        var cashAndBank = DebitMinusCredit(StandardAccountCodes.Cash) + DebitMinusCredit(StandardAccountCodes.Bank);
        var ar = DebitMinusCredit(StandardAccountCodes.AccountsReceivable);
        var prepayments = DebitMinusCredit(StandardAccountCodes.Prepayments);
        var otherAr = DebitMinusCredit(StandardAccountCodes.OtherReceivables);
        var inventoryAndWip = DebitMinusCredit(StandardAccountCodes.Inventory) + DebitMinusCredit(StandardAccountCodes.ProjectFulfillmentCost);
        var totalCurrentAssets = cashAndBank + ar + prepayments + otherAr + inventoryAndWip;

        // Non-Current Assets
        var fixedAssetsNet = DebitMinusCredit(StandardAccountCodes.FixedAssets) - CreditMinusDebit(StandardAccountCodes.AccumulatedDepreciation);
        var fixedLiquidation = DebitMinusCredit(StandardAccountCodes.FixedAssetLiquidation);
        var intangiblesNet = DebitMinusCredit(StandardAccountCodes.IntangibleAssets) - CreditMinusDebit(StandardAccountCodes.AccumulatedAmortization);
        var longTermDeferred = DebitMinusCredit(StandardAccountCodes.LongTermDeferredExpenses);

        // Capture any custom asset/cost accounts outside the preset codes so balance sheet stays 100% faithful to the ledger
        var knownAssetCodes = new HashSet<string>(StringComparer.Ordinal)
        {
            StandardAccountCodes.Cash, StandardAccountCodes.Bank, StandardAccountCodes.AccountsReceivable,
            StandardAccountCodes.Prepayments, StandardAccountCodes.OtherReceivables, StandardAccountCodes.Inventory,
            StandardAccountCodes.ProjectFulfillmentCost, StandardAccountCodes.FixedAssets, StandardAccountCodes.AccumulatedDepreciation,
            StandardAccountCodes.FixedAssetLiquidation, StandardAccountCodes.IntangibleAssets, StandardAccountCodes.AccumulatedAmortization,
            StandardAccountCodes.LongTermDeferredExpenses
        };
        var otherCustomAssets = booked
            .Where(x => (x.Category == AccountCategory.Asset || x.Category == AccountCategory.Cost) && !knownAssetCodes.Contains(x.Code))
            .Sum(x => x.Direction == EntryDirection.Debit ? x.Total : -x.Total);

        var totalNonCurrentAssets = fixedAssetsNet + fixedLiquidation + intangiblesNet + longTermDeferred + otherCustomAssets;
        var totalAssets = totalCurrentAssets + totalNonCurrentAssets;

        // Liabilities
        var ap = CreditMinusDebit(StandardAccountCodes.AccountsPayable);
        var unearned = CreditMinusDebit(StandardAccountCodes.UnearnedRevenue);
        var payrollPayable = CreditMinusDebit(StandardAccountCodes.EmployeePayrollPayable);
        var taxesPayable = CreditMinusDebit(StandardAccountCodes.TaxesPayable);
        var otherPayables = CreditMinusDebit(StandardAccountCodes.OtherPayables);

        var knownLiabilityCodes = new HashSet<string>(StringComparer.Ordinal)
        {
            StandardAccountCodes.AccountsPayable, StandardAccountCodes.UnearnedRevenue,
            StandardAccountCodes.EmployeePayrollPayable, StandardAccountCodes.TaxesPayable,
            StandardAccountCodes.OtherPayables
        };
        var otherCustomLiabilities = booked
            .Where(x => x.Category == AccountCategory.Liability && !knownLiabilityCodes.Contains(x.Code))
            .Sum(x => x.Direction == EntryDirection.Credit ? x.Total : -x.Total);
        var totalLiabilities = ap + unearned + payrollPayable + taxesPayable + otherPayables + otherCustomLiabilities;

        // Equity (includes unclosed cumulative P&L so Assets == Liabilities + Equity holds at all times)
        var paidInCapital = CreditMinusDebit(StandardAccountCodes.PaidInCapital);
        var closedProfitAccounts = CreditMinusDebit(StandardAccountCodes.CurrentYearProfit) + CreditMinusDebit(StandardAccountCodes.RetainedEarnings);
        var unclosedNetProfit = booked
            .Where(x => x.Category is AccountCategory.Revenue or AccountCategory.Expense)
            .Sum(x => x.Direction == EntryDirection.Credit ? x.Total : -x.Total);

        var knownEquityCodes = new HashSet<string>(StringComparer.Ordinal)
        {
            StandardAccountCodes.PaidInCapital, StandardAccountCodes.CurrentYearProfit, StandardAccountCodes.RetainedEarnings
        };
        var otherCustomEquity = booked
            .Where(x => x.Category == AccountCategory.Equity && !knownEquityCodes.Contains(x.Code))
            .Sum(x => x.Direction == EntryDirection.Credit ? x.Total : -x.Total);

        var undistributedProfit = closedProfitAccounts + unclosedNetProfit;
        var totalEquity = paidInCapital + undistributedProfit + otherCustomEquity;
        var totalLiabilitiesAndEquity = totalLiabilities + totalEquity;

        var assetLines = new List<BalanceSheetLine>
        {
            new("1001+1002", "Monetary Funds (Cash & Bank)", cashAndBank),
            new("1122", "Accounts Receivable", ar),
            new("1123", "Prepayments", prepayments),
            new("1221", "Other Receivables", otherAr),
            new("1405+4001", "Inventory & WIP Project Costs", inventoryAndWip),
            new("CA", "Total Current Assets", totalCurrentAssets, IsSubtotal: true),
            new("1601-1602", "Fixed Assets (Net Book Value)", fixedAssetsNet),
            new("1606", "Fixed Asset Liquidation", fixedLiquidation),
            new("1701-1702", "Intangible Assets (Net)", intangiblesNet),
            new("1801", "Long-Term Deferred Expenses", longTermDeferred),
            new("NCA", "Total Non-Current Assets", totalNonCurrentAssets, IsSubtotal: true),
            new("ASSETS", "Total Assets", totalAssets, IsSubtotal: true)
        };

        var liabilityLines = new List<BalanceSheetLine>
        {
            new("2202", "Accounts Payable", ap),
            new("2203", "Unearned Revenue (Customer Deposits)", unearned),
            new("2211", "Employee Payroll Payable", payrollPayable),
            new("2221", "Taxes Payable", taxesPayable),
            new("2241", "Other Payables", otherPayables),
            new("LIAB", "Total Liabilities", totalLiabilities, IsSubtotal: true)
        };

        var equityLines = new List<BalanceSheetLine>
        {
            new("3001", "Paid-In Capital", paidInCapital),
            new("3103+3104", "Undistributed Profit (incl. Unclosed P&L)", undistributedProfit),
            new("EQUITY", "Total Owner's Equity", totalEquity, IsSubtotal: true),
            new("L+E", "Total Liabilities & Owner's Equity", totalLiabilitiesAndEquity, IsSubtotal: true)
        };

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

        if (!includeConfidentialPayroll)
        {
            query = query.Where(v =>
                v.SourceType != VoucherSourceType.Payroll &&
                (v.ReversedVoucher == null || v.ReversedVoucher.SourceType != VoucherSourceType.Payroll) &&
                !v.Entries.Any(e => e.Account.Code == StandardAccountCodes.EmployeePayrollPayable));
        }

        var vouchers = await query
            .OrderBy(v => v.VoucherDate)
            .ThenBy(v => v.WordNo)
            .ToListAsync(cancellationToken);

        var lines = new List<VoucherJournalLine>();
        foreach (var v in vouchers)
        {
            var attIndex = string.Join("; ", v.Attachments.Select(a => a.FileName));
            foreach (var e in v.Entries.OrderBy(x => x.LineNo))
            {
                lines.Add(new VoucherJournalLine(
                    v.Id,
                    v.WordNo,
                    v.VoucherDate,
                    v.AccountingPeriod,
                    v.Status,
                    v.Summary,
                    e.LineNo,
                    e.Account.Code,
                    e.Account.Name,
                    e.Direction == EntryDirection.Debit ? e.Amount : 0m,
                    e.Direction == EntryDirection.Credit ? e.Amount : 0m,
                    e.ProjectTag?.Code,
                    e.Counterparty,
                    e.InvoiceNo,
                    e.Memo,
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
