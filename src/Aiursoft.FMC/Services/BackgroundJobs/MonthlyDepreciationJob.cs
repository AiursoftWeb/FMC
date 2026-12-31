using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Assets;
using Aiursoft.FMC.Services.Ledger;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Services.BackgroundJobs;

/// <summary>
/// Scheduled monthly job that generates Draft depreciation vouchers for all active FixedAsset items
/// eligible in the current China Standard Time accounting period. Never auto-posts; drafts await accountant review.
/// </summary>
public class MonthlyDepreciationJob(
    TemplateDbContext db,
    AssetRegisterService assetRegisterService,
    ILogger<MonthlyDepreciationJob> logger) : IBackgroundJob
{
    public string Name => "Monthly Fixed-Asset Depreciation Drafts";

    public string Description =>
        "Checks all active FixedAsset cards and generates idempotent monthly depreciation Draft vouchers " +
        "for the current period (CST). Drafts are never auto-posted and await human accountant review.";

    public async Task ExecuteAsync()
    {
        var period = ChinaCalendar.CurrentPeriod();
        logger.LogInformation("MonthlyDepreciationJob started for period {Period}.", period);

        var actorUserId = await db.Users
            .OrderBy(u => u.CreationTime)
            .Select(u => u.Id)
            .FirstOrDefaultAsync();
        if (string.IsNullOrWhiteSpace(actorUserId))
        {
            logger.LogWarning("MonthlyDepreciationJob skipped: no users exist to attribute depreciation drafts.");
            return;
        }

        var fixedAssets = await db.AssetRegisterItems
            .Where(a => a.State == AssetLifecycleState.FixedAsset &&
                        a.UsefulLifeMonths != null &&
                        a.InServiceDate != null)
            .Select(a => a.Id)
            .ToListAsync();

        var createdCount = 0;
        foreach (var assetId in fixedAssets)
        {
            try
            {
                var draft = await assetRegisterService.GenerateMonthlyDepreciationDraftAsync(assetId, period, actorUserId);
                if (draft is not null)
                {
                    createdCount++;
                }
            }
            catch (AccountingInvariantException ex) when (ex.Code is "DuplicateDepreciationPeriod" or "OverDepreciationForbidden")
            {
                logger.LogDebug("MonthlyDepreciationJob skipped asset #{AssetId}: {Code}", assetId, ex.Code);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "MonthlyDepreciationJob failed for asset #{AssetId} in period {Period}.", assetId, period);
            }
        }

        logger.LogInformation("MonthlyDepreciationJob finished for period {Period}. Created {Count} draft(s).", period, createdCount);
    }
}
