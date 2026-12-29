using Aiursoft.FMC.Entities;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Services.Ledger;

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record TrialBalanceRow(
    int AccountId,
    string AccountCode,
    string AccountName,
    AccountCategory Category,
    EntryDirection NormalBalance,
    decimal OpeningBalance,
    decimal PeriodDebit,
    decimal PeriodCredit,
    decimal EndingBalance);

public sealed record TrialBalanceReport(
    string Period,
    IReadOnlyList<TrialBalanceRow> Rows,
    decimal TotalPeriodDebit,
    decimal TotalPeriodCredit,
    decimal TotalEndingDebit,
    decimal TotalEndingCredit,
    bool IsBalanced);
// ReSharper restore NotAccessedPositionalProperty.Global

public class TrialBalanceService(TemplateDbContext db) : IScopedDependency
{
    public async Task<TrialBalanceReport> GetTrialBalanceAsync(
        string period,
        CancellationToken cancellationToken = default)
    {
        var accounts = await db.Accounts
            .OrderBy(a => a.Code)
            .ToListAsync(cancellationToken);

        var bookedEntries = await db.VoucherEntries
            .Where(e => e.Voucher.Status != VoucherStatus.Draft &&
                        string.Compare(e.Voucher.AccountingPeriod, period) <= 0)
            .Select(e => new
            {
                e.AccountId,
                e.Direction,
                e.Amount,
                e.Voucher.AccountingPeriod
            })
            .ToListAsync(cancellationToken);

        var yearPrefix = period.Length >= 4 ? period[..4] : period;
        var rows = new List<TrialBalanceRow>();
        decimal totalPeriodDebit = 0m;
        decimal totalPeriodCredit = 0m;
        decimal totalEndingDebit = 0m;
        decimal totalEndingCredit = 0m;

        foreach (var account in accounts)
        {
            // P&L accounts (Revenue / Expense) accumulate strictly within the current fiscal year (never carry prior-year P&L into Jan opening)
            var isPnlAccount = account.Category is AccountCategory.Revenue or AccountCategory.Expense;

            var priorDebit = bookedEntries
                .Where(e => e.AccountId == account.Id &&
                            (!isPnlAccount || e.AccountingPeriod.StartsWith(yearPrefix, StringComparison.Ordinal)) &&
                            string.Compare(e.AccountingPeriod, period, StringComparison.Ordinal) < 0 &&
                            e.Direction == EntryDirection.Debit)
                .Sum(e => e.Amount);
            var priorCredit = bookedEntries
                .Where(e => e.AccountId == account.Id &&
                            (!isPnlAccount || e.AccountingPeriod.StartsWith(yearPrefix, StringComparison.Ordinal)) &&
                            string.Compare(e.AccountingPeriod, period, StringComparison.Ordinal) < 0 &&
                            e.Direction == EntryDirection.Credit)
                .Sum(e => e.Amount);

            var periodDebit = bookedEntries
                .Where(e => e.AccountId == account.Id &&
                            string.Equals(e.AccountingPeriod, period, StringComparison.Ordinal) &&
                            e.Direction == EntryDirection.Debit)
                .Sum(e => e.Amount);
            var periodCredit = bookedEntries
                .Where(e => e.AccountId == account.Id &&
                            string.Equals(e.AccountingPeriod, period, StringComparison.Ordinal) &&
                            e.Direction == EntryDirection.Credit)
                .Sum(e => e.Amount);

            var opening = account.NormalBalance == EntryDirection.Debit
                ? priorDebit - priorCredit
                : priorCredit - priorDebit;
            var ending = account.NormalBalance == EntryDirection.Debit
                ? (priorDebit + periodDebit) - (priorCredit + periodCredit)
                : (priorCredit + periodCredit) - (priorDebit + periodDebit);

            if (opening == 0m && periodDebit == 0m && periodCredit == 0m && ending == 0m)
            {
                continue;
            }

            totalPeriodDebit += periodDebit;
            totalPeriodCredit += periodCredit;
            if (account.NormalBalance == EntryDirection.Debit)
            {
                if (ending >= 0) totalEndingDebit += ending;
                else totalEndingCredit += -ending;
            }
            else
            {
                if (ending >= 0) totalEndingCredit += ending;
                else totalEndingDebit += -ending;
            }

            rows.Add(new TrialBalanceRow(
                account.Id,
                account.Code,
                account.Name,
                account.Category,
                account.NormalBalance,
                opening,
                periodDebit,
                periodCredit,
                ending));
        }

        var isBalanced = totalPeriodDebit == totalPeriodCredit && totalEndingDebit == totalEndingCredit;
        return new TrialBalanceReport(
            period,
            rows,
            totalPeriodDebit,
            totalPeriodCredit,
            totalEndingDebit,
            totalEndingCredit,
            isBalanced);
    }
}
