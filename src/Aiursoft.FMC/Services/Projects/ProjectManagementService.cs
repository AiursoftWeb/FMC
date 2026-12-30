using System.Globalization;
using Aiursoft.FMC.Configuration;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Services.Projects;

public sealed record UpsertProjectTagRequest(
    string? Code,
    string Name,
    string? ColorHex,
    ProjectStage Stage,
    string? CustomerName,
    string? ExternalContractNo,
    string? ManagerUserId,
    decimal? ContractAmount,
    decimal? SpendingCap);

public sealed record CreateBudgetLineRequest(
    int ProjectTagId,
    BudgetCategory Category,
    string ItemName,
    decimal PlannedQuantity,
    decimal PlannedUnitPrice);

public sealed record CreateBudgetRevisionRequest(
    int ProjectBudgetLineId,
    DateOnly EffectiveDate,
    decimal DeltaAmount,
    decimal? NewForecastUnitPrice,
    string Reason);

public sealed record BudgetLineSummary(
    int Id,
    BudgetCategory Category,
    string ItemName,
    decimal PlannedQuantity,
    decimal PlannedUnitPrice,
    decimal BaselineAmount,
    decimal RevisionDeltaTotal,
    decimal ForecastAmount,
    decimal? LatestForecastUnitPrice,
    DateTime? LockedAtUtc,
    IReadOnlyList<BudgetRevisionSummary> Revisions);

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record BudgetRevisionSummary(
    int Id,
    DateOnly EffectiveDate,
    decimal DeltaAmount,
    decimal? NewForecastUnitPrice,
    string Reason,
    string CreatedByName,
    DateTime CreatedAtUtc);

public sealed record ProjectBudgetAnomaly(
    string Code,
    string Severity,
    string Message,
    decimal? VariancePercent = null,
    decimal? ActualAmount = null,
    decimal? BudgetAmount = null);

public sealed record ProjectBudgetVarianceReport(
    int ProjectTagId,
    string ProjectCode,
    string ProjectName,
    decimal BaselineTotal,
    decimal RevisionDeltaTotal,
    decimal ForecastTotal,
    decimal ActualCostTotal,
    decimal PendingDraftCostTotal,
    decimal? SpendingCap,
    decimal? UtilizationPercent,
    IReadOnlyList<BudgetLineSummary> Lines,
    IReadOnlyList<ProjectBudgetAnomaly> Anomalies);
// ReSharper restore NotAccessedPositionalProperty.Global

public class ProjectManagementService(
    TemplateDbContext db,
    GlobalSettingsService? globalSettings = null) : IScopedDependency
{
    public const decimal ProcurementVarianceThresholdPercent = 5.0m;

    public async Task<ProjectTag> CreateProjectAsync(
        UpsertProjectTagRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new AccountingInvariantException("ProjectNameRequired", "Project name is required.");
        }

        if (request.ContractAmount is < 0 || request.SpendingCap is < 0)
        {
            throw new AccountingInvariantException("NegativeProjectAmount", "Contract amount and spending cap cannot be negative.");
        }

        var manualCode = string.IsNullOrWhiteSpace(request.Code) ? null : request.Code.Trim().ToUpperInvariant();
        if (manualCode is not null && await db.ProjectTags.AnyAsync(p => p.Code == manualCode, cancellationToken))
        {
            throw new AccountingInvariantException("DuplicateProjectCode", $"Project code '{manualCode}' already exists.");
        }

        const int maxRetries = 5;
        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            var code = manualCode ?? await GenerateNextProjectCodeAsync(cancellationToken);
            var tag = new ProjectTag
            {
                Code = code,
                Name = request.Name.Trim(),
                ColorHex = NormalizeColor(request.ColorHex),
                Stage = request.Stage,
                CustomerName = TrimOrNull(request.CustomerName),
                ExternalContractNo = TrimOrNull(request.ExternalContractNo),
                ManagerUserId = TrimOrNull(request.ManagerUserId),
                ContractAmount = request.ContractAmount.HasValue ? decimal.Round(request.ContractAmount.Value, 2, MidpointRounding.AwayFromZero) : null,
                SpendingCap = request.SpendingCap.HasValue ? decimal.Round(request.SpendingCap.Value, 2, MidpointRounding.AwayFromZero) : null,
                IsArchived = false
            };

            db.ProjectTags.Add(tag);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return tag;
            }
            catch (DbUpdateException) when (manualCode is null && attempt + 1 < maxRetries)
            {
                db.Entry(tag).State = EntityState.Detached;
            }
        }

        throw new AccountingInvariantException("DuplicateProjectCode", "Failed to allocate a unique project code after retries.");
    }

    public async Task<ProjectTag> UpdateProjectAsync(
        int projectTagId,
        UpsertProjectTagRequest request,
        CancellationToken cancellationToken = default)
    {
        var tag = await db.ProjectTags.FirstOrDefaultAsync(p => p.Id == projectTagId, cancellationToken)
                  ?? throw new AccountingInvariantException("ProjectNotFound", "Project tag not found.");

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new AccountingInvariantException("ProjectNameRequired", "Project name is required.");
        }

        var code = string.IsNullOrWhiteSpace(request.Code)
            ? tag.Code
            : request.Code.Trim().ToUpperInvariant();

        if (!string.Equals(tag.Code, code, StringComparison.Ordinal) &&
            await db.ProjectTags.AnyAsync(p => p.Code == code && p.Id != projectTagId, cancellationToken))
        {
            throw new AccountingInvariantException("DuplicateProjectCode", $"Project code '{code}' already exists.");
        }

        if (request.ContractAmount is < 0 || request.SpendingCap is < 0)
        {
            throw new AccountingInvariantException("NegativeProjectAmount", "Contract amount and spending cap cannot be negative.");
        }

        tag.Code = code;
        tag.Name = request.Name.Trim();
        tag.ColorHex = NormalizeColor(request.ColorHex);
        tag.Stage = request.Stage;
        tag.CustomerName = TrimOrNull(request.CustomerName);
        tag.ExternalContractNo = TrimOrNull(request.ExternalContractNo);
        tag.ManagerUserId = TrimOrNull(request.ManagerUserId);
        tag.ContractAmount = request.ContractAmount.HasValue ? decimal.Round(request.ContractAmount.Value, 2, MidpointRounding.AwayFromZero) : null;
        tag.SpendingCap = request.SpendingCap.HasValue ? decimal.Round(request.SpendingCap.Value, 2, MidpointRounding.AwayFromZero) : null;

        await db.SaveChangesAsync(cancellationToken);
        return tag;
    }

    private async Task<string> GenerateNextProjectCodeAsync(CancellationToken cancellationToken)
    {
        var year = ChinaCalendar.Today().Year;
        var prefix = $"PRJ-{year:D4}-";
        var existingCodes = await db.ProjectTags
            .Where(p => p.Code.StartsWith(prefix))
            .Select(p => p.Code)
            .ToListAsync(cancellationToken);

        var maxSeq = 0;
        foreach (var existing in existingCodes)
        {
            var suffix = existing[prefix.Length..];
            if (int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var seq) && seq > maxSeq)
            {
                maxSeq = seq;
            }
        }

        return $"{prefix}{(maxSeq + 1).ToString("D4", CultureInfo.InvariantCulture)}";
    }

    public async Task<ProjectBudgetLine> AddBudgetLineAsync(
        CreateBudgetLineRequest request,
        CancellationToken cancellationToken = default)
    {
        var exists = await db.ProjectTags.AnyAsync(p => p.Id == request.ProjectTagId, cancellationToken);
        if (!exists)
        {
            throw new AccountingInvariantException("ProjectNotFound", "Project tag not found.");
        }

        if (string.IsNullOrWhiteSpace(request.ItemName))
        {
            throw new AccountingInvariantException("BudgetItemRequired", "Budget item name is required.");
        }

        if (request.PlannedQuantity <= 0 || request.PlannedUnitPrice <= 0)
        {
            throw new AccountingInvariantException("InvalidBudgetNumbers", "Planned quantity and unit price must be strictly positive.");
        }

        var plannedAmount = decimal.Round(request.PlannedQuantity * request.PlannedUnitPrice, 2, MidpointRounding.AwayFromZero);
        var line = new ProjectBudgetLine
        {
            ProjectTagId = request.ProjectTagId,
            Category = request.Category,
            ItemName = request.ItemName.Trim(),
            PlannedQuantity = decimal.Round(request.PlannedQuantity, 4, MidpointRounding.AwayFromZero),
            PlannedUnitPrice = decimal.Round(request.PlannedUnitPrice, 2, MidpointRounding.AwayFromZero),
            PlannedAmount = plannedAmount,
            LockedAtUtc = null
        };

        db.ProjectBudgetLines.Add(line);
        await db.SaveChangesAsync(cancellationToken);
        return line;
    }

    public async Task<ProjectBudgetLine> UpdateUnlockedBudgetLineAsync(
        int budgetLineId,
        BudgetCategory category,
        string itemName,
        decimal plannedQuantity,
        decimal plannedUnitPrice,
        CancellationToken cancellationToken = default)
    {
        var line = await db.ProjectBudgetLines.FirstOrDefaultAsync(l => l.Id == budgetLineId, cancellationToken)
                   ?? throw new AccountingInvariantException("BudgetLineNotFound", "Budget line not found.");

        if (line.LockedAtUtc.HasValue)
        {
            throw new AccountingInvariantException("BudgetBaselineLocked",
                "Locked baseline budget lines are immutable. Append a forward-looking budget revision instead.");
        }

        if (string.IsNullOrWhiteSpace(itemName) || plannedQuantity <= 0 || plannedUnitPrice <= 0)
        {
            throw new AccountingInvariantException("InvalidBudgetNumbers", "Valid item name, positive quantity, and positive unit price are required.");
        }

        line.Category = category;
        line.ItemName = itemName.Trim();
        line.PlannedQuantity = decimal.Round(plannedQuantity, 4, MidpointRounding.AwayFromZero);
        line.PlannedUnitPrice = decimal.Round(plannedUnitPrice, 2, MidpointRounding.AwayFromZero);
        line.PlannedAmount = decimal.Round(plannedQuantity * plannedUnitPrice, 2, MidpointRounding.AwayFromZero);
        await db.SaveChangesAsync(cancellationToken);
        return line;
    }

    public async Task<int> LockBaselineAsync(int projectTagId, CancellationToken cancellationToken = default)
    {
        var unlockedLines = await db.ProjectBudgetLines
            .Where(l => l.ProjectTagId == projectTagId && l.LockedAtUtc == null)
            .ToListAsync(cancellationToken);

        var now = DateTime.UtcNow;
        foreach (var line in unlockedLines)
        {
            line.LockedAtUtc = now;
        }

        if (unlockedLines.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return unlockedLines.Count;
    }

    public async Task<ProjectBudgetRevision> AddBudgetRevisionAsync(
        CreateBudgetRevisionRequest request,
        string actorUserId,
        int? expectedProjectTagId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new AccountingInvariantException("RevisionReasonRequired", "A reason is required for every budget forecast revision.");
        }

        var line = await db.ProjectBudgetLines
                       .FirstOrDefaultAsync(l => l.Id == request.ProjectBudgetLineId, cancellationToken)
                   ?? throw new AccountingInvariantException("BudgetLineNotFound", "Budget line not found.");

        if (expectedProjectTagId.HasValue && line.ProjectTagId != expectedProjectTagId.Value)
        {
            throw new AccountingInvariantException("BudgetLineProjectMismatch",
                "The specified budget line does not belong to this project.");
        }

        if (request.DeltaAmount == 0m && !request.NewForecastUnitPrice.HasValue)
        {
            throw new AccountingInvariantException("EmptyRevision", "Either a non-zero delta amount or a new forecast unit price must be provided.");
        }

        if (request.NewForecastUnitPrice is <= 0)
        {
            throw new AccountingInvariantException("InvalidForecastPrice", "New forecast unit price must be positive.");
        }

        var revision = new ProjectBudgetRevision
        {
            ProjectBudgetLineId = line.Id,
            EffectiveDate = request.EffectiveDate,
            DeltaAmount = decimal.Round(request.DeltaAmount, 2, MidpointRounding.AwayFromZero),
            NewForecastUnitPrice = request.NewForecastUnitPrice.HasValue
                ? decimal.Round(request.NewForecastUnitPrice.Value, 2, MidpointRounding.AwayFromZero)
                : null,
            Reason = request.Reason.Trim(),
            CreatedByUserId = actorUserId
        };

        db.ProjectBudgetRevisions.Add(revision);
        await db.SaveChangesAsync(cancellationToken);
        return revision;
    }

    public async Task<ProjectBudgetVarianceReport> EvaluateBudgetAnomaliesAsync(
        int projectTagId,
        CancellationToken cancellationToken = default)
    {
        var project = await db.ProjectTags
                          .FirstOrDefaultAsync(p => p.Id == projectTagId, cancellationToken)
                      ?? throw new AccountingInvariantException("ProjectNotFound", "Project tag not found.");

        var budgetLines = await db.ProjectBudgetLines
            .Where(l => l.ProjectTagId == projectTagId)
            .Include(l => l.Revisions)
                .ThenInclude(r => r.CreatedByUser)
            .OrderBy(l => l.Category)
            .ThenBy(l => l.Id)
            .ToListAsync(cancellationToken);

        var lineSummaries = budgetLines.Select(line =>
        {
            var orderedRevisions = line.Revisions
                .OrderByDescending(r => r.EffectiveDate)
                .ThenByDescending(r => r.Id)
                .ToList();
            var deltaTotal = orderedRevisions.Sum(r => r.DeltaAmount);
            var latestUnitPrice = orderedRevisions
                .FirstOrDefault(r => r.NewForecastUnitPrice.HasValue)?
                .NewForecastUnitPrice;

            return new BudgetLineSummary(
                line.Id,
                line.Category,
                line.ItemName,
                line.PlannedQuantity,
                line.PlannedUnitPrice,
                line.PlannedAmount,
                deltaTotal,
                line.PlannedAmount + deltaTotal,
                latestUnitPrice,
                line.LockedAtUtc,
                orderedRevisions.Select(r => new BudgetRevisionSummary(
                    r.Id,
                    r.EffectiveDate,
                    r.DeltaAmount,
                    r.NewForecastUnitPrice,
                    r.Reason,
                    r.CreatedByUser.DisplayName,
                    r.CreatedAtUtc)).ToList());
        }).ToList();

        var baselineTotal = lineSummaries.Sum(l => l.BaselineAmount);
        var revisionDeltaTotal = lineSummaries.Sum(l => l.RevisionDeltaTotal);
        var forecastTotal = baselineTotal + revisionDeltaTotal;

        var costEntries = await db.VoucherEntries
            .Where(e => e.ProjectTagId == projectTagId &&
                        (e.Account.Code.StartsWith(StandardAccountCodes.ProjectFulfillmentCost) ||
                         e.Account.Code.StartsWith(StandardAccountCodes.PrimaryOperatingCost) ||
                         e.Account.Code.StartsWith(StandardAccountCodes.SellingExpenses) ||
                         e.Account.Code.StartsWith(StandardAccountCodes.AdministrativeExpenses)))
            .Select(e => new
            {
                e.Voucher.Status,
                e.Direction,
                e.Amount
            })
            .ToListAsync(cancellationToken);

        var actualCost = costEntries
            .Where(e => e.Status != VoucherStatus.Draft)
            .Sum(e => e.Direction == EntryDirection.Debit ? e.Amount : -e.Amount);
        var pendingDraftCost = costEntries
            .Where(e => e.Status == VoucherStatus.Draft)
            .Sum(e => e.Direction == EntryDirection.Debit ? e.Amount : -e.Amount);

        var anomalies = new List<ProjectBudgetAnomaly>();

        // Soft SpendingCap warning (never hard-blocks recording)
        if (project.SpendingCap.HasValue && project.SpendingCap.Value > 0)
        {
            var projectedSpend = actualCost + pendingDraftCost;
            if (actualCost > project.SpendingCap.Value)
            {
                var pct = decimal.Round((actualCost - project.SpendingCap.Value) / project.SpendingCap.Value * 100m, 2);
                anomalies.Add(new ProjectBudgetAnomaly(
                    "SpendingCapExceeded",
                    "danger",
                    $"Posted project spend ({actualCost:N2}) exceeded Spending Cap ({project.SpendingCap.Value:N2}) by {pct:N2}%.",
                    pct,
                    actualCost,
                    project.SpendingCap.Value));
            }
            else if (projectedSpend > project.SpendingCap.Value)
            {
                var pct = decimal.Round((projectedSpend - project.SpendingCap.Value) / project.SpendingCap.Value * 100m, 2);
                anomalies.Add(new ProjectBudgetAnomaly(
                    "SpendingCapProjectedBreach",
                    "warning",
                    $"Posted + pending draft spend ({projectedSpend:N2}) will exceed Spending Cap ({project.SpendingCap.Value:N2}) by {pct:N2}%.",
                    pct,
                    projectedSpend,
                    project.SpendingCap.Value));
            }
            else if (actualCost >= project.SpendingCap.Value * 0.85m)
            {
                var pct = decimal.Round(actualCost / project.SpendingCap.Value * 100m, 2);
                anomalies.Add(new ProjectBudgetAnomaly(
                    "SpendingCapNearLimit",
                    "warning",
                    $"Posted spend has reached {pct:N2}% of Spending Cap ({project.SpendingCap.Value:N2}).",
                    pct,
                    actualCost,
                    project.SpendingCap.Value));
            }
        }

        var varianceThreshold = await GetVarianceThresholdPercentAsync();

        // Total forecast overrun check (> configured threshold, default 5%)
        if (forecastTotal > 0 && actualCost > forecastTotal)
        {
            var variancePct = decimal.Round((actualCost - forecastTotal) / forecastTotal * 100m, 2);
            if (variancePct > varianceThreshold)
            {
                anomalies.Add(new ProjectBudgetAnomaly(
                    "BudgetForecastOverrun",
                    "danger",
                    $"Actual project cost ({actualCost:N2}) exceeds forecast budget ({forecastTotal:N2}) by {variancePct:N2}%.",
                    variancePct,
                    actualCost,
                    forecastTotal));
            }
        }

        // Hardware unit-price procurement variance check (Template 8: > configured threshold vs planned/forecast unit price)
        var hardwareLines = lineSummaries.Where(l => l.Category == BudgetCategory.Hardware).ToList();
        if (hardwareLines.Count > 0)
        {
            var projectAssets = await db.AssetRegisterItems
                .Where(a => a.ProjectTagId == projectTagId)
                .ToListAsync(cancellationToken);

            foreach (var asset in projectAssets)
            {
                var matchedLine = hardwareLines.FirstOrDefault(l =>
                    asset.Name.Contains(l.ItemName, StringComparison.OrdinalIgnoreCase) ||
                    l.ItemName.Contains(asset.Name, StringComparison.OrdinalIgnoreCase));

                if (matchedLine is null)
                {
                    continue;
                }

                var referenceUnitPrice = matchedLine.LatestForecastUnitPrice ?? matchedLine.PlannedUnitPrice;
                if (referenceUnitPrice > 0 && asset.UnitCost > referenceUnitPrice)
                {
                    var variancePct = decimal.Round((asset.UnitCost - referenceUnitPrice) / referenceUnitPrice * 100m, 2);
                    if (variancePct > varianceThreshold)
                    {
                        anomalies.Add(new ProjectBudgetAnomaly(
                            "HardwareUnitPriceVariance",
                            "warning",
                            $"Hardware '{asset.Name}' actual unit cost ({asset.UnitCost:N2}) exceeded budgeted unit price ({referenceUnitPrice:N2}) by {variancePct:N2}%.",
                            variancePct,
                            asset.UnitCost,
                            referenceUnitPrice));
                    }
                }
            }
        }

        decimal? utilization = forecastTotal > 0
            ? decimal.Round(actualCost / forecastTotal * 100m, 2)
            : null;

        return new ProjectBudgetVarianceReport(
            project.Id,
            project.Code,
            project.Name,
            baselineTotal,
            revisionDeltaTotal,
            forecastTotal,
            actualCost,
            pendingDraftCost,
            project.SpendingCap,
            utilization,
            lineSummaries,
            anomalies);
    }

    public async Task<decimal> GetVarianceThresholdPercentAsync()
    {
        if (globalSettings is null)
        {
            return ProcurementVarianceThresholdPercent;
        }

        var raw = await globalSettings.GetSettingValueAsync(SettingsMap.ProcurementVarianceAlertPercent);
        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0m)
        {
            return parsed;
        }

        return ProcurementVarianceThresholdPercent;
    }

    private static string NormalizeColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return "#3b7ddd";
        }

        var trimmed = hex.Trim();
        if (!trimmed.StartsWith('#') || trimmed.Length is not (4 or 7))
        {
            return "#3b7ddd";
        }

        for (var i = 1; i < trimmed.Length; i++)
        {
            if (!Uri.IsHexDigit(trimmed[i]))
            {
                return "#3b7ddd";
            }
        }

        return trimmed;
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
