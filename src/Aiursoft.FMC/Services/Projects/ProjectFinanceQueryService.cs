using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Services.Projects;

public enum OpenBalanceKind
{
    Receivables1122 = 1,
    Payables2202 = 2,
    Prepayments1123 = 3
}

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record ProjectPortfolioItem(
    int ProjectTagId,
    string Code,
    string Name,
    string ColorHex,
    ProjectStage Stage,
    string? CustomerName,
    string? ExternalContractNo,
    string? ManagerUserId,
    string? ManagerDisplayName,
    decimal? ContractAmount,
    decimal? SpendingCap,
    decimal BudgetBaseline,
    decimal BudgetForecast,
    decimal RecognizedRevenue,
    decimal OutstandingReceivable,
    decimal OverdueReceivable,
    decimal CashReceived,
    decimal PrepaymentOpen,
    decimal OutstandingPayable,
    decimal ActualCost,
    decimal PendingDraftCost,
    decimal GrossMargin,
    decimal? GrossMarginPercent,
    decimal CashNetFlow,
    decimal? BudgetUtilizationPercent,
    int AlertCount);

public sealed record ProjectVoucherTraceItem(
    int VoucherId,
    string WordNo,
    DateOnly VoucherDate,
    VoucherStatus Status,
    string Summary,
    string AccountCode,
    string AccountName,
    EntryDirection Direction,
    decimal Amount,
    string? Counterparty,
    DateOnly? DueDate,
    string? InvoiceNo,
    string? Memo,
    IReadOnlyList<ProjectAttachmentTrace> Attachments,
    bool IsAggregatedPayroll = false);

public sealed record ProjectAttachmentTrace(
    int AttachmentId,
    string FileName,
    AttachmentKind Kind);

public sealed record ProjectFinanceDashboardReport(
    int ProjectTagId,
    string Code,
    string Name,
    string ColorHex,
    ProjectStage Stage,
    string? CustomerName,
    string? ExternalContractNo,
    string? ManagerUserId,
    string? ManagerDisplayName,
    decimal? ContractAmount,
    decimal? SpendingCap,
    decimal BudgetBaseline,
    decimal BudgetRevisionDelta,
    decimal BudgetForecast,
    decimal BudgetAvailable,
    decimal? BudgetUtilizationPercent,
    decimal RecognizedRevenue,
    decimal InvoicedTotal,
    decimal OutstandingReceivable,
    decimal OverdueReceivable,
    decimal CashReceived,
    decimal PrepaymentOpen,
    decimal OutstandingPayable,
    decimal CashPaid,
    decimal ActualCost,
    decimal PendingDraftCost,
    decimal GrossMargin,
    decimal? GrossMarginPercent,
    decimal CashNetFlow,
    DateTime AsOfUtc,
    IReadOnlyList<BudgetLineSummary> BudgetLines,
    IReadOnlyList<ProjectBudgetAnomaly> Anomalies,
    IReadOnlyList<ProjectVoucherTraceItem> RevenueAndReceivableTraces,
    IReadOnlyList<ProjectVoucherTraceItem> ProcurementAndPayableTraces,
    IReadOnlyList<ProjectVoucherTraceItem> CostAndExpenseTraces,
    IReadOnlyList<ProjectVoucherTraceItem> DraftPreviewTraces);

public sealed record OpenBalanceItem(
    OpenBalanceKind Kind,
    string AccountCode,
    int? ProjectTagId,
    string? ProjectCode,
    string? ProjectName,
    string Counterparty,
    string? InvoiceNo,
    DateOnly? EarliestDueDate,
    int OverdueDays,
    bool IsOverdue,
    decimal OriginalAmount,
    decimal SettledAmount,
    decimal OutstandingAmount,
    int? LatestVoucherId,
    string? LatestWordNo);
// ReSharper restore NotAccessedPositionalProperty.Global

public class ProjectFinanceQueryService(
    TemplateDbContext db,
    ProjectManagementService projectManagement) : IScopedDependency
{
    public async Task<IReadOnlyList<ProjectPortfolioItem>> GetPortfolioAsync(
        string? currentUserId = null,
        bool mineOnly = false,
        ProjectStage? stage = null,
        string? search = null,
        bool includeArchived = false,
        CancellationToken cancellationToken = default)
    {
        var query = db.ProjectTags
            .Include(p => p.ManagerUser)
            .AsQueryable();

        if (!includeArchived)
        {
            query = query.Where(p => !p.IsArchived);
        }

        if (mineOnly && !string.IsNullOrWhiteSpace(currentUserId))
        {
            query = query.Where(p => p.ManagerUserId == currentUserId);
        }

        if (stage.HasValue)
        {
            query = query.Where(p => p.Stage == stage.Value);
        }

        var projects = await query
            .OrderByDescending(p => p.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            projects = projects
                .Where(p =>
                    p.Code.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    p.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    (p.CustomerName is not null && p.CustomerName.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                    (p.ExternalContractNo is not null && p.ExternalContractNo.Contains(term, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        if (projects.Count == 0)
        {
            return [];
        }

        var projectIds = projects.Select(p => p.Id).ToArray();

        // Single-ledger query — strictly excludes PayrollSlip and 2211* individual lines (Invariant 7)
        var entries = await db.VoucherEntries
            .Where(e => e.ProjectTagId.HasValue &&
                        projectIds.Contains(e.ProjectTagId.Value) &&
                        !e.Account.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable))
            .Select(e => new EntryMetricRow(
                e.ProjectTagId!.Value,
                e.Account.Code,
                e.Voucher.Status,
                e.Voucher.SourceType,
                e.Direction,
                e.Amount,
                e.Counterparty,
                e.DueDate,
                e.InvoiceNo))
            .ToListAsync(cancellationToken);

        var budgetLines = await db.ProjectBudgetLines
            .Where(l => projectIds.Contains(l.ProjectTagId))
            .Select(l => new
            {
                l.ProjectTagId,
                l.PlannedAmount,
                RevisionDelta = l.Revisions.Sum(r => (decimal?)r.DeltaAmount) ?? 0m
            })
            .ToListAsync(cancellationToken);

        var today = ChinaCalendar.Today();
        var varianceThreshold = await projectManagement.GetVarianceThresholdPercentAsync();
        var varianceMultiplier = 1m + varianceThreshold / 100m;
        var results = new List<ProjectPortfolioItem>(projects.Count);

        foreach (var project in projects)
        {
            var pEntries = entries.Where(e => e.ProjectTagId == project.Id).ToList();
            var booked = pEntries.Where(e => e.Status != VoucherStatus.Draft).ToList();
            // Active posted entries exclude reversed originals and their paired reversal vouchers so gross cash / invoice metrics are never inflated
            var activePosted = pEntries.Where(e => e.Status == VoucherStatus.Posted && e.SourceType != VoucherSourceType.Reversal).ToList();
            var drafts = pEntries.Where(e => e.Status == VoucherStatus.Draft).ToList();

            var pBudgets = budgetLines.Where(b => b.ProjectTagId == project.Id).ToList();
            var baseline = pBudgets.Sum(b => b.PlannedAmount);
            var forecast = baseline + pBudgets.Sum(b => b.RevisionDelta);

            var revenue = SumCreditNet(booked, StandardAccountCodes.IsOperatingRevenue);
            var actualCost = SumDebitNet(booked, StandardAccountCodes.IsProjectCost);
            var pendingDraftCost = SumDebitNet(drafts, StandardAccountCodes.IsProjectCost);
            var arOpen = SumDebitNet(booked, StandardAccountCodes.AccountsReceivable);
            var apOpen = SumCreditNet(booked, StandardAccountCodes.AccountsPayable);
            var prepayOpen = SumDebitNet(booked, StandardAccountCodes.Prepayments);
            var cashIn = activePosted
                .Where(e => StandardAccountCodes.IsCash(e.AccountCode) && e.Direction == EntryDirection.Debit)
                .Sum(e => e.Amount);
            var cashOut = activePosted
                .Where(e => StandardAccountCodes.IsCash(e.AccountCode) && e.Direction == EntryDirection.Credit)
                .Sum(e => e.Amount);

            var overdueAr = ComputeOverdueReceivable(activePosted, today);
            var grossMargin = revenue - actualCost;
            decimal? grossMarginPct = revenue > 0 ? decimal.Round(grossMargin / revenue * 100m, 2) : null;
            decimal? utilPct = forecast > 0 ? decimal.Round(actualCost / forecast * 100m, 2) : null;

            var alerts = 0;
            if (overdueAr > 0) alerts++;
            if (project.SpendingCap.HasValue && (actualCost + pendingDraftCost) > project.SpendingCap.Value) alerts++;
            if (forecast > 0 && actualCost > forecast * varianceMultiplier) alerts++;

            results.Add(new ProjectPortfolioItem(
                project.Id,
                project.Code,
                project.Name,
                project.ColorHex,
                project.Stage,
                project.CustomerName,
                project.ExternalContractNo,
                project.ManagerUserId,
                project.ManagerUser?.DisplayName,
                project.ContractAmount,
                project.SpendingCap,
                baseline,
                forecast,
                revenue,
                Math.Max(0m, arOpen),
                overdueAr,
                cashIn,
                Math.Max(0m, prepayOpen),
                Math.Max(0m, apOpen),
                actualCost,
                pendingDraftCost,
                grossMargin,
                grossMarginPct,
                cashIn - cashOut,
                utilPct,
                alerts));
        }

        return results;
    }

    public async Task<ProjectFinanceDashboardReport> GetProjectDashboardAsync(
        int projectTagId,
        CancellationToken cancellationToken = default)
    {
        var project = await db.ProjectTags
                          .Include(p => p.ManagerUser)
                          .FirstOrDefaultAsync(p => p.Id == projectTagId, cancellationToken)
                      ?? throw new AccountingInvariantException("ProjectNotFound", "Project tag not found.");

        var variance = await projectManagement.EvaluateBudgetAnomaliesAsync(projectTagId, cancellationToken);

        // Strictly never query PayrollSlip or expose individual 2211* payroll lines (Invariant 7)
        var rawEntries = await db.VoucherEntries
            .Where(e => e.ProjectTagId == projectTagId &&
                        !e.Account.Code.StartsWith(StandardAccountCodes.EmployeePayrollPayable))
            .Include(e => e.Account)
            .Include(e => e.Voucher)
                .ThenInclude(v => v.Attachments)
            .Include(e => e.Voucher)
                .ThenInclude(v => v.ReversedVoucher)
            .OrderByDescending(e => e.Voucher.VoucherDate)
            .ThenByDescending(e => e.VoucherId)
            .ThenBy(e => e.LineNo)
            .ToListAsync(cancellationToken);

        var bookedEntries = rawEntries.Where(e => e.Voucher.Status != VoucherStatus.Draft).ToList();
        var activePostedEntries = rawEntries.Where(e => e.Voucher.Status == VoucherStatus.Posted && e.Voucher.SourceType != VoucherSourceType.Reversal).ToList();
        var draftEntries = rawEntries.Where(e => e.Voucher.Status == VoucherStatus.Draft).ToList();

        var bookedMetrics = bookedEntries.Select(e => new EntryMetricRow(
            projectTagId, e.Account.Code, e.Voucher.Status, e.Voucher.SourceType, e.Direction, e.Amount, e.Counterparty, e.DueDate, e.InvoiceNo)).ToList();
        var activePostedMetrics = activePostedEntries.Select(e => new EntryMetricRow(
            projectTagId, e.Account.Code, e.Voucher.Status, e.Voucher.SourceType, e.Direction, e.Amount, e.Counterparty, e.DueDate, e.InvoiceNo)).ToList();

        var today = ChinaCalendar.Today();
        var revenue = SumCreditNet(bookedMetrics, StandardAccountCodes.IsOperatingRevenue);
        // Invoiced total reflects active billed AR debits (does not drop when the customer pays)
        var invoicedTotal = activePostedEntries
            .Where(e => StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.AccountsReceivable) &&
                        e.Direction == EntryDirection.Debit &&
                        !string.IsNullOrWhiteSpace(e.InvoiceNo))
            .Sum(e => e.Amount);
        var arOpen = Math.Max(0m, SumDebitNet(bookedMetrics, StandardAccountCodes.AccountsReceivable));
        var overdueAr = ComputeOverdueReceivable(activePostedMetrics, today);
        var prepayOpen = Math.Max(0m, SumDebitNet(bookedMetrics, StandardAccountCodes.Prepayments));
        var apOpen = Math.Max(0m, SumCreditNet(bookedMetrics, StandardAccountCodes.AccountsPayable));
        var cashReceived = activePostedEntries
            .Where(e => StandardAccountCodes.IsCash(e.Account.Code) && e.Direction == EntryDirection.Debit)
            .Sum(e => e.Amount);
        var cashPaid = activePostedEntries
            .Where(e => StandardAccountCodes.IsCash(e.Account.Code) && e.Direction == EntryDirection.Credit)
            .Sum(e => e.Amount);
        var actualCost = variance.ActualCostTotal;
        var pendingDraftCost = variance.PendingDraftCostTotal;
        var grossMargin = revenue - actualCost;
        decimal? grossMarginPct = revenue > 0 ? decimal.Round(grossMargin / revenue * 100m, 2) : null;

        static ProjectVoucherTraceItem ToTrace(VoucherEntry e) => new(
            e.VoucherId,
            e.Voucher.WordNo,
            e.Voucher.VoucherDate,
            e.Voucher.Status,
            e.Voucher.Summary,
            e.Account.Code,
            e.Account.Name,
            e.Direction,
            e.Amount,
            e.Counterparty,
            e.DueDate,
            e.InvoiceNo,
            e.Memo,
            e.Voucher.Attachments.Select(a => new ProjectAttachmentTrace(a.Id, a.FileName, a.Kind)).ToList());

        // Invariant 7: Never expose individual payroll vouchers OR reversals of payroll vouchers in project drill-down traces;
        // aggregate net capitalized labor as one confidential summary row.
        static bool IsPayrollRelated(Voucher v) =>
            v.SourceType == VoucherSourceType.Payroll ||
            v.ReversedVoucher?.SourceType == VoucherSourceType.Payroll;

        var nonPayrollBooked = bookedEntries.Where(e => !IsPayrollRelated(e.Voucher)).ToList();
        var payrollLaborNet = bookedEntries
            .Where(e => IsPayrollRelated(e.Voucher) && StandardAccountCodes.IsProjectCost(e.Account.Code))
            .Sum(e => e.Direction == EntryDirection.Debit ? e.Amount : -e.Amount);

        var revenueAndAr = nonPayrollBooked
            .Where(e => StandardAccountCodes.IsOperatingRevenue(e.Account.Code) ||
                        StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.AccountsReceivable) ||
                        StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.UnearnedRevenue))
            .Select(ToTrace)
            .ToList();

        var procurementAndAp = nonPayrollBooked
            .Where(e => StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.Prepayments) ||
                        StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.AccountsPayable) ||
                        StandardAccountCodes.Matches(e.Account.Code, StandardAccountCodes.Inventory))
            .Select(ToTrace)
            .ToList();

        var costsAndExpenses = nonPayrollBooked
            .Where(e => StandardAccountCodes.IsProjectCost(e.Account.Code))
            .Select(ToTrace)
            .ToList();

        if (payrollLaborNet > 0m)
        {
            costsAndExpenses.Add(new ProjectVoucherTraceItem(
                VoucherId: 0,
                WordNo: "—",
                VoucherDate: today,
                Status: VoucherStatus.Posted,
                Summary: string.Empty,
                AccountCode: StandardAccountCodes.ProjectFulfillmentCost,
                AccountName: string.Empty,
                Direction: EntryDirection.Debit,
                Amount: payrollLaborNet,
                Counterparty: null,
                DueDate: null,
                InvoiceNo: null,
                Memo: null,
                Attachments: [],
                IsAggregatedPayroll: true));
        }

        var draftTraces = draftEntries
            .Where(e => !IsPayrollRelated(e.Voucher))
            .Select(ToTrace)
            .ToList();

        return new ProjectFinanceDashboardReport(
            project.Id,
            project.Code,
            project.Name,
            project.ColorHex,
            project.Stage,
            project.CustomerName,
            project.ExternalContractNo,
            project.ManagerUserId,
            project.ManagerUser?.DisplayName,
            project.ContractAmount,
            project.SpendingCap,
            variance.BaselineTotal,
            variance.RevisionDeltaTotal,
            variance.ForecastTotal,
            variance.ForecastTotal - actualCost,
            variance.UtilizationPercent,
            revenue,
            Math.Max(0m, invoicedTotal),
            arOpen,
            overdueAr,
            cashReceived,
            prepayOpen,
            apOpen,
            cashPaid,
            actualCost,
            pendingDraftCost,
            grossMargin,
            grossMarginPct,
            cashReceived - cashPaid,
            DateTime.UtcNow,
            variance.Lines,
            variance.Anomalies,
            revenueAndAr,
            procurementAndAp,
            costsAndExpenses,
            draftTraces);
    }

    public async Task<IReadOnlyList<OpenBalanceItem>> GetOpenBalancesAsync(
        OpenBalanceKind kind,
        int? projectTagId = null,
        bool overdueOnly = false,
        CancellationToken cancellationToken = default)
    {
        var (accountCode, normalDirection) = kind switch
        {
            OpenBalanceKind.Receivables1122 => (StandardAccountCodes.AccountsReceivable, EntryDirection.Debit),
            OpenBalanceKind.Payables2202 => (StandardAccountCodes.AccountsPayable, EntryDirection.Credit),
            OpenBalanceKind.Prepayments1123 => (StandardAccountCodes.Prepayments, EntryDirection.Debit),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        // Exclude Reversed originals and paired Reversal entries so reversed items cannot leave stale DueDates
        var query = db.VoucherEntries
            .Where(e => e.Voucher.Status == VoucherStatus.Posted &&
                        e.Voucher.SourceType != VoucherSourceType.Reversal &&
                        e.Account.Code.StartsWith(accountCode))
            .Include(e => e.ProjectTag)
            .Include(e => e.Voucher)
            .AsQueryable();

        if (projectTagId.HasValue)
        {
            query = query.Where(e => e.ProjectTagId == projectTagId.Value);
        }

        var rows = await query.ToListAsync(cancellationToken);
        var today = ChinaCalendar.Today();

        // Group by (ProjectTagId, Counterparty, InvoiceNo) and apply FIFO settlement across origination entries
        var grouped = rows.GroupBy(e => new
        {
            e.ProjectTagId,
            Counterparty = (e.Counterparty ?? string.Empty).Trim(),
            InvoiceNo = (e.InvoiceNo ?? string.Empty).Trim()
        });

        var result = new List<OpenBalanceItem>();
        foreach (var group in grouped)
        {
            var originEntries = group
                .Where(e => e.Direction == normalDirection)
                .OrderBy(e => e.DueDate ?? DateOnly.MaxValue)
                .ThenBy(e => e.Voucher.VoucherDate)
                .ThenBy(e => e.Id)
                .ToList();
            var original = originEntries.Sum(e => e.Amount);
            var settled = group
                .Where(e => e.Direction != normalDirection)
                .Sum(e => e.Amount);
            var outstanding = original - settled;

            if (outstanding <= 0m)
            {
                continue;
            }

            // FIFO: consume settled amount against earliest-due origin entries first so already-settled bills never mark later open bills overdue
            var remainingSettlement = settled;
            DateOnly? earliestUnsettledDue = null;
            foreach (var origin in originEntries)
            {
                if (remainingSettlement >= origin.Amount)
                {
                    remainingSettlement -= origin.Amount;
                    continue;
                }

                remainingSettlement = 0m;
                if (origin.DueDate.HasValue && (!earliestUnsettledDue.HasValue || origin.DueDate.Value < earliestUnsettledDue.Value))
                {
                    earliestUnsettledDue = origin.DueDate.Value;
                }
            }

            var overdueDays = earliestUnsettledDue.HasValue && earliestUnsettledDue.Value < today
                ? today.DayNumber - earliestUnsettledDue.Value.DayNumber
                : 0;
            var isOverdue = overdueDays > 0;

            if (overdueOnly && !isOverdue)
            {
                continue;
            }

            var latest = group.OrderByDescending(e => e.Voucher.VoucherDate).ThenByDescending(e => e.VoucherId).First();
            result.Add(new OpenBalanceItem(
                kind,
                accountCode,
                group.Key.ProjectTagId,
                latest.ProjectTag?.Code,
                latest.ProjectTag?.Name,
                string.IsNullOrWhiteSpace(group.Key.Counterparty) ? "—" : group.Key.Counterparty,
                string.IsNullOrWhiteSpace(group.Key.InvoiceNo) ? null : group.Key.InvoiceNo,
                earliestUnsettledDue,
                overdueDays,
                isOverdue,
                original,
                settled,
                outstanding,
                latest.VoucherId,
                latest.Voucher.WordNo));
        }

        return result
            .OrderByDescending(x => x.IsOverdue)
            .ThenBy(x => x.EarliestDueDate ?? DateOnly.MaxValue)
            .ThenByDescending(x => x.OutstandingAmount)
            .ToList();
    }

    private static decimal SumDebitNet(IEnumerable<EntryMetricRow> rows, Func<string, bool> predicate) =>
        rows.Where(r => predicate(r.AccountCode))
            .Sum(r => r.Direction == EntryDirection.Debit ? r.Amount : -r.Amount);

    private static decimal SumDebitNet(IEnumerable<EntryMetricRow> rows, string accountCodePrefix) =>
        rows.Where(r => StandardAccountCodes.Matches(r.AccountCode, accountCodePrefix))
            .Sum(r => r.Direction == EntryDirection.Debit ? r.Amount : -r.Amount);

    private static decimal SumCreditNet(IEnumerable<EntryMetricRow> rows, Func<string, bool> predicate) =>
        rows.Where(r => predicate(r.AccountCode))
            .Sum(r => r.Direction == EntryDirection.Credit ? r.Amount : -r.Amount);

    private static decimal SumCreditNet(IEnumerable<EntryMetricRow> rows, string accountCodePrefix) =>
        rows.Where(r => StandardAccountCodes.Matches(r.AccountCode, accountCodePrefix))
            .Sum(r => r.Direction == EntryDirection.Credit ? r.Amount : -r.Amount);

    private static decimal ComputeOverdueReceivable(IEnumerable<EntryMetricRow> activePosted, DateOnly today)
    {
        var arRows = activePosted.Where(e => StandardAccountCodes.Matches(e.AccountCode, StandardAccountCodes.AccountsReceivable));
        var groups = arRows.GroupBy(e => new
        {
            Counterparty = (e.Counterparty ?? string.Empty).Trim(),
            InvoiceNo = (e.InvoiceNo ?? string.Empty).Trim()
        });

        decimal overdue = 0m;
        foreach (var group in groups)
        {
            var debits = group
                .Where(e => e.Direction == EntryDirection.Debit)
                .OrderBy(e => e.DueDate ?? DateOnly.MaxValue)
                .ToList();
            var settled = group
                .Where(e => e.Direction == EntryDirection.Credit)
                .Sum(e => e.Amount);

            var remainingSettlement = settled;
            foreach (var debit in debits)
            {
                if (remainingSettlement >= debit.Amount)
                {
                    remainingSettlement -= debit.Amount;
                    continue;
                }

                var unsettledPart = debit.Amount - remainingSettlement;
                remainingSettlement = 0m;
                if (debit.DueDate.HasValue && debit.DueDate.Value < today)
                {
                    overdue += unsettledPart;
                }
            }
        }

        return overdue;
    }

    private sealed record EntryMetricRow(
        int ProjectTagId,
        string AccountCode,
        VoucherStatus Status,
        VoucherSourceType SourceType,
        EntryDirection Direction,
        decimal Amount,
        string? Counterparty,
        DateOnly? DueDate,
        string? InvoiceNo);
}
