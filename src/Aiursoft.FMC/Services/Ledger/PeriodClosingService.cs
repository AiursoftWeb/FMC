using System.Globalization;
using Aiursoft.FMC.Entities;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Services.Ledger;

public class PeriodClosingService(
    TemplateDbContext db,
    ChartOfAccountsSeeder coaSeeder,
    VoucherService voucherService) : IScopedDependency
{
    /// <summary>
    /// Generates a period-end P&amp;L closing draft transferring all Revenue/Expense balances in the period to 3103 本年利润.
    /// Returns null when all P&amp;L accounts already have zero net movement in the period.
    /// </summary>
    public async Task<Voucher?> GenerateProfitClosingDraftAsync(
        string period,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        var normalized = StatutoryReportsService.NormalizePeriod(period);
        var periodStart = DateOnly.ParseExact(normalized + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var periodEnd = periodStart.AddMonths(1).AddDays(-1);

        var accounts = await coaSeeder.GetByCodesAsync([StandardAccountCodes.CurrentYearProfit], cancellationToken);
        var profitAccount = accounts[StandardAccountCodes.CurrentYearProfit];

        var pnlBalances = await db.VoucherEntries
            .Where(e => e.Voucher.Status != VoucherStatus.Draft &&
                        e.Voucher.AccountingPeriod == normalized &&
                        (e.Account.Category == AccountCategory.Revenue || e.Account.Category == AccountCategory.Expense))
            .GroupBy(e => new { e.AccountId, e.Account.Code, e.Account.Name, e.Direction })
            .Select(g => new { g.Key.AccountId, g.Key.Code, g.Key.Name, g.Key.Direction, Total = g.Sum(x => x.Amount) })
            .ToListAsync(cancellationToken);

        var entries = new List<VoucherEntryDraftInput>();
        decimal netProfitCredit = 0m;

        foreach (var group in pnlBalances.GroupBy(x => new { x.AccountId, x.Code, x.Name }).OrderBy(g => g.Key.Code, StringComparer.Ordinal))
        {
            var debit = group.Where(x => x.Direction == EntryDirection.Debit).Sum(x => x.Total);
            var credit = group.Where(x => x.Direction == EntryDirection.Credit).Sum(x => x.Total);
            var netCredit = decimal.Round(credit - debit, 2, MidpointRounding.AwayFromZero);

            if (netCredit > 0m)
            {
                // Close credit balance by debiting the revenue/income account
                entries.Add(new(group.Key.AccountId, EntryDirection.Debit, netCredit, Memo: $"Close {group.Key.Code} to 3103"));
                netProfitCredit += netCredit;
            }
            else if (netCredit < 0m)
            {
                // Close debit balance by crediting the expense/cost account
                var amt = -netCredit;
                entries.Add(new(group.Key.AccountId, EntryDirection.Credit, amt, Memo: $"Close {group.Key.Code} to 3103"));
                netProfitCredit -= amt;
            }
        }

        if (entries.Count == 0)
        {
            return null;
        }

        if (netProfitCredit > 0m)
        {
            entries.Add(new(profitAccount.Id, EntryDirection.Credit, netProfitCredit, Memo: $"Period {normalized} net profit transfer"));
        }
        else if (netProfitCredit < 0m)
        {
            entries.Add(new(profitAccount.Id, EntryDirection.Debit, -netProfitCredit, Memo: $"Period {normalized} net loss transfer"));
        }

        var draft = await voucherService.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                periodEnd,
                $"Period-end P&L closing ({normalized}) to 3103 本年利润",
                VoucherSourceType.Manual,
                entries),
            actorUserId,
            cancellationToken);

        return draft.Voucher;
    }

    /// <summary>
    /// Year-end closing draft transferring 3103 本年利润 balance into 3104 利润分配 on Dec 31 of the specified fiscal year.
    /// Returns null when 3103 already has a zero balance.
    /// </summary>
    public async Task<Voucher?> GenerateYearEndProfitDistributionDraftAsync(
        int year,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        var decPeriod = $"{year:D4}-12";
        var yearEndDate = new DateOnly(year, 12, 31);
        var accounts = await coaSeeder.GetByCodesAsync(
            [StandardAccountCodes.CurrentYearProfit, StandardAccountCodes.RetainedEarnings],
            cancellationToken);
        var currentYearProfitAcc = accounts[StandardAccountCodes.CurrentYearProfit];
        var retainedEarningsAcc = accounts[StandardAccountCodes.RetainedEarnings];

        var entries3103 = await db.VoucherEntries
            .Where(e => e.Voucher.Status != VoucherStatus.Draft &&
                        e.AccountId == currentYearProfitAcc.Id &&
                        string.Compare(e.Voucher.AccountingPeriod, decPeriod) <= 0)
            .Select(e => new { e.Direction, e.Amount })
            .ToListAsync(cancellationToken);

        var netCredit = decimal.Round(
            entries3103.Sum(e => e.Direction == EntryDirection.Credit ? e.Amount : -e.Amount),
            2,
            MidpointRounding.AwayFromZero);

        if (netCredit == 0m)
        {
            return null;
        }

        IReadOnlyList<VoucherEntryDraftInput> lines = netCredit > 0m
            ? [
                new(currentYearProfitAcc.Id, EntryDirection.Debit, netCredit, Memo: $"Year-end close {year} net profit"),
                new(retainedEarningsAcc.Id, EntryDirection.Credit, netCredit, Memo: $"Transfer {year} net profit to retained earnings")
            ]
            : [
                new(retainedEarningsAcc.Id, EntryDirection.Debit, -netCredit, Memo: $"Transfer {year} net loss to retained earnings"),
                new(currentYearProfitAcc.Id, EntryDirection.Credit, -netCredit, Memo: $"Year-end close {year} net loss")
            ];

        var draft = await voucherService.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                yearEndDate,
                $"Year-end profit distribution ({year}): 3103 本年利润 → 3104 利润分配",
                VoucherSourceType.Manual,
                lines),
            actorUserId,
            cancellationToken);

        return draft.Voucher;
    }

    /// <summary>
    /// Generates a draft voucher carrying forward a project's WIP 4001 balance into statutory 5401 主营业务成本.
    /// </summary>
    public async Task<Voucher?> GenerateProjectCogsCarryForwardDraftAsync(
        int projectTagId,
        DateOnly voucherDate,
        string actorUserId,
        CancellationToken cancellationToken = default,
        VoucherSourceType sourceType = VoucherSourceType.Manual)
    {
        var project = await db.ProjectTags.FirstOrDefaultAsync(p => p.Id == projectTagId, cancellationToken)
                      ?? throw new AccountingInvariantException("ProjectNotFound", "Project tag not found.");

        var wipEntries = await db.VoucherEntries
            .Where(e => e.Voucher.Status != VoucherStatus.Draft &&
                        e.ProjectTagId == projectTagId &&
                        e.Account.Code.StartsWith(StandardAccountCodes.ProjectFulfillmentCost))
            .Select(e => new { e.AccountId, e.Direction, e.Amount })
            .ToListAsync(cancellationToken);

        var wipByAccount = wipEntries
            .GroupBy(e => e.AccountId)
            .Select(g => new
            {
                AccountId = g.Key,
                Balance = decimal.Round(g.Sum(x => x.Direction == EntryDirection.Debit ? x.Amount : -x.Amount), 2, MidpointRounding.AwayFromZero)
            })
            .Where(x => x.Balance > 0m)
            .ToList();

        var wipBalance = wipByAccount.Sum(x => x.Balance);
        if (wipBalance <= 0m)
        {
            return null;
        }

        var accounts = await coaSeeder.GetByCodesAsync([StandardAccountCodes.PrimaryOperatingCost], cancellationToken);
        var entries = new List<VoucherEntryDraftInput>
        {
            new(accounts[StandardAccountCodes.PrimaryOperatingCost].Id, EntryDirection.Debit, wipBalance, project.Id, project.CustomerName, Memo: $"COGS recognition for {project.Code}")
        };
        foreach (var wip in wipByAccount)
        {
            entries.Add(new(wip.AccountId, EntryDirection.Credit, wip.Balance, project.Id, project.CustomerName, Memo: $"Clear 4001 WIP for {project.Code}"));
        }

        var draft = await voucherService.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                voucherDate,
                $"Carry forward WIP project fulfillment cost to COGS for {project.Code}",
                sourceType,
                entries),
            actorUserId,
            cancellationToken);

        return draft.Voucher;
    }
}
