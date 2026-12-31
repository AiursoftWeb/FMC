using System.Globalization;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Services.Reports;

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record MonthlyCashBurnRow(
    string Period,
    decimal CashInflow,
    decimal CashOutflow,
    decimal NetCashFlow);

public sealed record ExecutiveProjectContribution(
    int ProjectTagId,
    string Code,
    string Name,
    ProjectStage Stage,
    decimal Revenue,
    decimal DirectCost,
    decimal ContributionMargin);

public sealed record ExecutiveDashboardReport(
    string Period,
    decimal AvailableCash,
    decimal Trailing3MonthAverageNetBurn,
    decimal? CashRunwayMonths,
    bool IsCashFlowPositive,
    decimal PeriodNetProfit,
    decimal YtdNetProfit,
    decimal TotalProjectContribution,
    decimal UnallocatedOverhead,
    decimal TotalOpenReceivables,
    decimal TotalOverdueReceivables,
    decimal UpcomingReceivables30Days,
    IReadOnlyList<MonthlyCashBurnRow> TrailingMonths,
    IReadOnlyList<ExecutiveProjectContribution> ProjectContributions,
    IReadOnlyList<OpenBalanceItem> MaturitySchedule);
// ReSharper restore NotAccessedPositionalProperty.Global

public class ExecutiveReportService(
    TemplateDbContext db,
    StatutoryReportsService statutoryReports,
    ProjectFinanceQueryService projectFinanceQuery) : IScopedDependency
{
    public async Task<ExecutiveDashboardReport> GetExecutiveDashboardAsync(
        string? period = null,
        CancellationToken cancellationToken = default)
    {
        var targetPeriod = StatutoryReportsService.NormalizePeriod(period);
        var periodStart = DateOnly.ParseExact(targetPeriod + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var trailingPeriods = new[]
        {
            periodStart.AddMonths(-2).ToString("yyyy-MM", CultureInfo.InvariantCulture),
            periodStart.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture),
            targetPeriod
        };

        // 1. Available cash across all 1001* + 1002* parent & sub-accounts (e.g. multiple bank accounts 100201, 100202)
        var cashEntries = await db.VoucherEntries
            .Where(e => e.Voucher.Status != VoucherStatus.Draft &&
                        (e.Account.Code.StartsWith(StandardAccountCodes.Cash) ||
                         e.Account.Code.StartsWith(StandardAccountCodes.Bank)) &&
                        string.Compare(e.Voucher.AccountingPeriod, targetPeriod) <= 0)
            .Select(e => new
            {
                e.Voucher.AccountingPeriod,
                e.Voucher.Status,
                e.Voucher.SourceType,
                e.Direction,
                e.Amount
            })
            .ToListAsync(cancellationToken);

        var availableCash = cashEntries.Sum(e => e.Direction == EntryDirection.Debit ? e.Amount : -e.Amount);

        // 2. Trailing 3-month active cash inflow/outflow and net burn
        var activeTrailing = cashEntries
            .Where(e => e.Status == VoucherStatus.Posted &&
                        e.SourceType != VoucherSourceType.Reversal &&
                        trailingPeriods.Contains(e.AccountingPeriod, StringComparer.Ordinal))
            .ToList();

        var trailingRows = new List<MonthlyCashBurnRow>(3);
        foreach (var p in trailingPeriods)
        {
            var inflow = activeTrailing
                .Where(e => e.AccountingPeriod == p && e.Direction == EntryDirection.Debit)
                .Sum(e => e.Amount);
            var outflow = activeTrailing
                .Where(e => e.AccountingPeriod == p && e.Direction == EntryDirection.Credit)
                .Sum(e => e.Amount);
            trailingRows.Add(new MonthlyCashBurnRow(p, inflow, outflow, inflow - outflow));
        }

        // Net burn > 0 when outflows exceed inflows; <= 0 means cash-flow positive / self-sustaining
        var totalNetCashFlow3M = trailingRows.Sum(r => r.NetCashFlow);
        var avgNetBurn = decimal.Round(-totalNetCashFlow3M / 3m, 2, MidpointRounding.AwayFromZero);
        var isCashFlowPositive = avgNetBurn <= 0m;
        decimal? runwayMonths = !isCashFlowPositive && availableCash > 0m
            ? decimal.Round(availableCash / avgNetBurn, 1, MidpointRounding.AwayFromZero)
            : (isCashFlowPositive ? null : 0m);

        // 3. Company P&L vs per-project contribution vs unallocated overhead
        var incomeStatement = await statutoryReports.GetIncomeStatementAsync(targetPeriod, cancellationToken);
        var portfolio = await projectFinanceQuery.GetPortfolioAsync(includeArchived: false, cancellationToken: cancellationToken);
        var projectContribs = portfolio
            .Select(p => new ExecutiveProjectContribution(
                p.ProjectTagId,
                p.Code,
                p.Name,
                p.Stage,
                p.RecognizedRevenue,
                p.ActualCost,
                p.GrossMargin))
            .OrderByDescending(p => p.ContributionMargin)
            .ToList();
        var totalProjectContribution = projectContribs.Sum(p => p.ContributionMargin);

        var yearStart = targetPeriod[..4] + "-01";
        // Exclude period-end closing vouchers (containing 3103*) and include all overhead sub-accounts (5601*/5602*/5603*/5403*)
        var unallocatedOverheadEntries = await db.VoucherEntries
            .Where(e => e.Voucher.Status != VoucherStatus.Draft &&
                        e.ProjectTagId == null &&
                        (e.Account.Code.StartsWith(StandardAccountCodes.SellingExpenses) ||
                         e.Account.Code.StartsWith(StandardAccountCodes.AdministrativeExpenses) ||
                         e.Account.Code.StartsWith(StandardAccountCodes.FinancialExpenses) ||
                         e.Account.Code.StartsWith(StandardAccountCodes.TaxesAndSurcharges)) &&
                        string.Compare(e.Voucher.AccountingPeriod, yearStart) >= 0 &&
                        string.Compare(e.Voucher.AccountingPeriod, targetPeriod) <= 0 &&
                        !e.Voucher.Entries.Any(x => x.Account.Code.StartsWith(StandardAccountCodes.CurrentYearProfit)))
            .Select(e => new { e.Direction, e.Amount })
            .ToListAsync(cancellationToken);
        var unallocatedOverhead = unallocatedOverheadEntries.Sum(e => e.Direction == EntryDirection.Debit ? e.Amount : -e.Amount);

        // 4. Open & upcoming 30-day receivable maturity schedule
        var openReceivables = await projectFinanceQuery.GetOpenBalancesAsync(
            OpenBalanceKind.Receivables1122,
            projectTagId: null,
            overdueOnly: false,
            cancellationToken: cancellationToken);

        var today = ChinaCalendar.Today();
        var horizon30 = today.AddDays(30);
        var totalOpenAr = openReceivables.Sum(r => r.OutstandingAmount);
        var totalOverdueAr = openReceivables.Where(r => r.IsOverdue).Sum(r => r.OutstandingAmount);
        var upcoming30 = openReceivables
            .Where(r => !r.IsOverdue && r.EarliestDueDate.HasValue && r.EarliestDueDate.Value <= horizon30)
            .Sum(r => r.OutstandingAmount);

        return new ExecutiveDashboardReport(
            targetPeriod,
            availableCash,
            Math.Max(0m, avgNetBurn),
            runwayMonths,
            isCashFlowPositive,
            incomeStatement.PeriodNetProfit,
            incomeStatement.YtdNetProfit,
            totalProjectContribution,
            unallocatedOverhead,
            totalOpenAr,
            totalOverdueAr,
            upcoming30,
            trailingRows,
            projectContribs,
            openReceivables);
    }
}
