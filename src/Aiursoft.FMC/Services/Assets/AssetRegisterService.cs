using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Services.Assets;

public sealed record RegisterInventoryItemRequest(
    string Name,
    string? SpecOrSerial,
    int Quantity,
    decimal UnitCost,
    int PurchaseVoucherId,
    int? ProjectTagId = null);

public sealed record AssetTransitionResult(
    AssetRegisterItem Asset,
    Voucher? GeneratedDraftVoucher,
    IReadOnlyList<VoucherWarning>? Warnings = null);

public class AssetRegisterService(
    TemplateDbContext db,
    ChartOfAccountsSeeder coaSeeder,
    VoucherService voucherService) : IScopedDependency
{
    public async Task<AssetRegisterItem> RegisterInventoryItemAsync(
        RegisterInventoryItemRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new AccountingInvariantException("AssetNameRequired", "Hardware item name is required.");
        }

        if (request.Quantity <= 0 || request.UnitCost <= 0)
        {
            throw new AccountingInvariantException("InvalidAssetCost", "Quantity and unit cost must be strictly positive.");
        }

        var purchaseVoucherExists = await db.Vouchers.AnyAsync(v => v.Id == request.PurchaseVoucherId, cancellationToken);
        if (!purchaseVoucherExists)
        {
            throw new AccountingInvariantException("PurchaseVoucherNotFound", "Linked purchase voucher not found.");
        }

        if (request.ProjectTagId.HasValue &&
            !await db.ProjectTags.AnyAsync(p => p.Id == request.ProjectTagId.Value, cancellationToken))
        {
            throw new AccountingInvariantException("ProjectNotFound", "Project tag not found.");
        }

        var item = new AssetRegisterItem
        {
            Name = request.Name.Trim(),
            SpecOrSerial = string.IsNullOrWhiteSpace(request.SpecOrSerial) ? null : request.SpecOrSerial.Trim(),
            Quantity = request.Quantity,
            UnitCost = decimal.Round(request.UnitCost, 2, MidpointRounding.AwayFromZero),
            State = AssetLifecycleState.InInventory,
            PurchaseVoucherId = request.PurchaseVoucherId,
            ProjectTagId = request.ProjectTagId,
            UsefulLifeMonths = null,
            ResidualValue = 0m,
            AccumulatedDepreciation = 0m,
            InServiceDate = null,
            StateChangedVoucherId = null
        };

        db.AssetRegisterItems.Add(item);
        await db.SaveChangesAsync(cancellationToken);
        return item;
    }

    public async Task<AssetTransitionResult> DeliverToProjectAsync(
        int assetId,
        int projectTagId,
        DateOnly deliveryDate,
        string actorUserId,
        CancellationToken cancellationToken = default,
        VoucherSourceType sourceType = VoucherSourceType.Manual)
    {
        var item = await db.AssetRegisterItems
                       .Include(a => a.StateChangedVoucher)
                       .FirstOrDefaultAsync(a => a.Id == assetId, cancellationToken)
                   ?? throw new AccountingInvariantException("AssetNotFound", "Asset register item not found.");

        // Invariant 6: One-Way Hardware Lifecycle — FixedAsset cannot transition to DeliveredToProject
        if (item.State != AssetLifecycleState.InInventory)
        {
            throw new AccountingInvariantException("InvalidAssetTransition",
                $"Cannot deliver item '{item.Name}' to a project from state '{item.State}'. Only InInventory items can be delivered.");
        }

        if (item.StateChangedVoucher is { Status: VoucherStatus.Draft })
        {
            throw new AccountingInvariantException("PendingTransitionDraftExists",
                $"Asset '{item.Name}' already has a pending transition draft ({item.StateChangedVoucher.WordNo}). Post or delete that draft first.");
        }

        var project = await db.ProjectTags.FirstOrDefaultAsync(p => p.Id == projectTagId, cancellationToken)
                      ?? throw new AccountingInvariantException("ProjectNotFound", "Target project tag not found.");

        var accounts = await coaSeeder.GetByCodesAsync(
            [StandardAccountCodes.PrimaryOperatingCost, StandardAccountCodes.Inventory],
            cancellationToken);
        var cogsAcc = accounts[StandardAccountCodes.PrimaryOperatingCost];
        var invAcc = accounts[StandardAccountCodes.Inventory];
        var totalCost = decimal.Round(item.Quantity * item.UnitCost, 2, MidpointRounding.AwayFromZero);

        var draftResult = await voucherService.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                deliveryDate,
                $"Deliver hardware '{item.Name}' (x{item.Quantity}) to project {project.Code}",
                sourceType,
                [
                    new(cogsAcc.Id, EntryDirection.Debit, totalCost, project.Id, project.CustomerName, null, null, $"[Asset#{item.Id}] COGS for {item.Name}"),
                    new(invAcc.Id, EntryDirection.Credit, totalCost, project.Id, project.CustomerName, null, null, $"[Asset#{item.Id}] Inventory relief for {item.Name}")
                ]),
            actorUserId,
            cancellationToken);

        // State and final ProjectTagId are synced atomically when the transition draft is Posted in VoucherService.PostVoucherAsync
        item.StateChangedVoucherId = draftResult.Voucher.Id;
        await db.SaveChangesAsync(cancellationToken);

        return new AssetTransitionResult(item, draftResult.Voucher);
    }

    public async Task<AssetTransitionResult> CapitalizeToFixedAssetAsync(
        int assetId,
        int usefulLifeMonths,
        decimal residualValue,
        DateOnly inServiceDate,
        string actorUserId,
        CancellationToken cancellationToken = default,
        VoucherSourceType sourceType = VoucherSourceType.Manual)
    {
        var item = await db.AssetRegisterItems
                       .Include(a => a.StateChangedVoucher)
                       .FirstOrDefaultAsync(a => a.Id == assetId, cancellationToken)
                   ?? throw new AccountingInvariantException("AssetNotFound", "Asset register item not found.");

        // Invariant 6: Only InInventory -> FixedAsset
        if (item.State != AssetLifecycleState.InInventory)
        {
            throw new AccountingInvariantException("InvalidAssetTransition",
                $"Cannot capitalize item '{item.Name}' from state '{item.State}'. Only InInventory items can become FixedAsset.");
        }

        if (item.StateChangedVoucher is { Status: VoucherStatus.Draft })
        {
            throw new AccountingInvariantException("PendingTransitionDraftExists",
                $"Asset '{item.Name}' already has a pending transition draft ({item.StateChangedVoucher.WordNo}). Post or delete that draft first.");
        }

        if (usefulLifeMonths <= 0)
        {
            throw new AccountingInvariantException("InvalidUsefulLife", "Useful life in months must be positive.");
        }

        var originalCost = decimal.Round(item.Quantity * item.UnitCost, 2, MidpointRounding.AwayFromZero);
        if (residualValue < 0 || residualValue >= originalCost)
        {
            throw new AccountingInvariantException("InvalidResidualValue",
                "Residual value must be non-negative and strictly less than original cost.");
        }

        var accounts = await coaSeeder.GetByCodesAsync(
            [StandardAccountCodes.FixedAssets, StandardAccountCodes.Inventory],
            cancellationToken);

        var draftResult = await voucherService.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                inServiceDate,
                $"Capitalize self-use fixed asset '{item.Name}' (x{item.Quantity})",
                sourceType,
                [
                    new(accounts[StandardAccountCodes.FixedAssets].Id, EntryDirection.Debit, originalCost, item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Fixed asset capitalization: {item.Name}"),
                    new(accounts[StandardAccountCodes.Inventory].Id, EntryDirection.Credit, originalCost, item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Inventory transfer to fixed asset: {item.Name}")
                ]),
            actorUserId,
            cancellationToken);

        // State transitions to FixedAsset atomically when the draft voucher is Posted
        item.UsefulLifeMonths = usefulLifeMonths;
        item.ResidualValue = decimal.Round(residualValue, 2, MidpointRounding.AwayFromZero);
        item.InServiceDate = inServiceDate;
        item.StateChangedVoucherId = draftResult.Voucher.Id;
        await db.SaveChangesAsync(cancellationToken);

        // Article 60 of Enterprise Income Tax Implementation Regulations: minimum tax useful life is 36 months for electronics (60 months for office equipment/furniture)
        var warnings = new List<VoucherWarning>();
        if (usefulLifeMonths < 36)
        {
            warnings.Add(new VoucherWarning(
                "ShortUsefulLifeTaxWarning",
                $"{usefulLifeMonths}"));
        }

        return new AssetTransitionResult(item, draftResult.Voucher, warnings);
    }

    public async Task<AssetTransitionResult> DisposeFixedAssetAsync(
        int assetId,
        DateOnly disposalDate,
        string actorUserId,
        decimal disposalProceeds = 0m,
        decimal disposalVatAmount = 0m,
        CancellationToken cancellationToken = default,
        VoucherSourceType sourceType = VoucherSourceType.Manual)
    {
        if (disposalProceeds < 0m || disposalVatAmount < 0m || disposalVatAmount > disposalProceeds)
        {
            throw new AccountingInvariantException("InvalidDisposalProceeds",
                "Disposal proceeds and VAT must be non-negative, and VAT cannot exceed gross proceeds.");
        }

        var item = await db.AssetRegisterItems
                       .Include(a => a.StateChangedVoucher)
                       .FirstOrDefaultAsync(a => a.Id == assetId, cancellationToken)
                   ?? throw new AccountingInvariantException("AssetNotFound", "Asset register item not found.");

        if (item.State != AssetLifecycleState.FixedAsset)
        {
            throw new AccountingInvariantException("InvalidAssetTransition",
                $"Only FixedAsset items can be disposed. Current state is '{item.State}'.");
        }

        if (item.StateChangedVoucher is { Status: VoucherStatus.Draft })
        {
            throw new AccountingInvariantException("PendingTransitionDraftExists",
                $"Asset '{item.Name}' already has a pending disposal draft ({item.StateChangedVoucher.WordNo}).");
        }

        var originalCost = decimal.Round(item.Quantity * item.UnitCost, 2, MidpointRounding.AwayFromZero);
        var netBookValue = decimal.Round(originalCost - item.AccumulatedDepreciation, 2, MidpointRounding.AwayFromZero);
        var grossProceeds = decimal.Round(disposalProceeds, 2, MidpointRounding.AwayFromZero);
        var vatAmount = decimal.Round(disposalVatAmount, 2, MidpointRounding.AwayFromZero);
        var netProceeds = decimal.Round(grossProceeds - vatAmount, 2, MidpointRounding.AwayFromZero);

        // Article 30 compliance check: fixed assets disposed mid-month still require depreciation for the disposal month
        var warnings = new List<VoucherWarning>();
        var disposalPeriod = VoucherService.FormatPeriod(disposalDate);
        if (item.InServiceDate.HasValue &&
            new DateOnly(disposalDate.Year, disposalDate.Month, 1) > new DateOnly(item.InServiceDate.Value.Year, item.InServiceDate.Value.Month, 1) &&
            (originalCost - item.ResidualValue - item.AccumulatedDepreciation) > 0m)
        {
            var assetMarker = $"[Asset#{item.Id}]";
            var hasMonthDepreciation = await db.VoucherEntries.AnyAsync(
                e => e.Voucher.AccountingPeriod == disposalPeriod &&
                     e.Voucher.SourceType == VoucherSourceType.Depreciation &&
                     e.Voucher.Status != VoucherStatus.Reversed &&
                     e.Memo != null &&
                     e.Memo.Contains(assetMarker),
                cancellationToken);
            if (!hasMonthDepreciation)
            {
                warnings.Add(new VoucherWarning(
                    "DisposeWithoutMonthDepreciation",
                    $"{item.Name} ({disposalPeriod})"));
            }
        }

        var accounts = await coaSeeder.GetByCodesAsync(
            [
                StandardAccountCodes.Bank,
                StandardAccountCodes.FixedAssets,
                StandardAccountCodes.AccumulatedDepreciation,
                StandardAccountCodes.FixedAssetLiquidation,
                StandardAccountCodes.VatOutputTax,
                StandardAccountCodes.TaxesPayable,
                StandardAccountCodes.NonOperatingIncome,
                StandardAccountCodes.NonOperatingExpenses
            ],
            cancellationToken);
        var vatOutputAcc = accounts.TryGetValue(StandardAccountCodes.VatOutputTax, out var vo)
            ? vo
            : accounts[StandardAccountCodes.TaxesPayable];

        // Per Article 34 of China's Accounting Standards for Small Enterprises:
        // 1) Transfer cost & accumulated depreciation via 1606 固定资产清理
        // 2) Record gross proceeds (1002), separate disposal VAT (2221), credit net proceeds to 1606, and close net gain/loss to 5301 / 5711
        var entries = new List<VoucherEntryDraftInput>();
        if (item.AccumulatedDepreciation > 0m)
        {
            entries.Add(new(accounts[StandardAccountCodes.AccumulatedDepreciation].Id, EntryDirection.Debit, item.AccumulatedDepreciation,
                item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Clear accumulated depreciation on disposal"));
        }
        if (netBookValue > 0m)
        {
            entries.Add(new(accounts[StandardAccountCodes.FixedAssetLiquidation].Id, EntryDirection.Debit, netBookValue,
                item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Transfer net book value to liquidation (1606)"));
        }
        entries.Add(new(accounts[StandardAccountCodes.FixedAssets].Id, EntryDirection.Credit, originalCost,
            item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Retire fixed asset original cost: {item.Name}"));

        if (grossProceeds > 0m)
        {
            entries.Add(new(accounts[StandardAccountCodes.Bank].Id, EntryDirection.Debit, grossProceeds,
                item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Disposal salvage proceeds received (gross)"));
            if (vatAmount > 0m)
            {
                entries.Add(new(vatOutputAcc.Id, EntryDirection.Credit, vatAmount,
                    item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Output/simplified VAT on fixed-asset disposal"));
            }
            if (netProceeds > 0m)
            {
                entries.Add(new(accounts[StandardAccountCodes.FixedAssetLiquidation].Id, EntryDirection.Credit, netProceeds,
                    item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Credit net disposal proceeds to liquidation (1606)"));
            }
        }

        var netGainOrLoss = decimal.Round(netProceeds - netBookValue, 2, MidpointRounding.AwayFromZero);
        if (netGainOrLoss < 0m)
        {
            var loss = -netGainOrLoss;
            entries.Add(new(accounts[StandardAccountCodes.NonOperatingExpenses].Id, EntryDirection.Debit, loss,
                item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Net fixed-asset disposal loss (5711)"));
            entries.Add(new(accounts[StandardAccountCodes.FixedAssetLiquidation].Id, EntryDirection.Credit, loss,
                item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Close liquidation loss (1606)"));
        }
        else if (netGainOrLoss > 0m)
        {
            entries.Add(new(accounts[StandardAccountCodes.FixedAssetLiquidation].Id, EntryDirection.Debit, netGainOrLoss,
                item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Close liquidation gain (1606)"));
            entries.Add(new(accounts[StandardAccountCodes.NonOperatingIncome].Id, EntryDirection.Credit, netGainOrLoss,
                item.ProjectTagId, null, null, null, $"[Asset#{item.Id}] Net fixed-asset disposal gain (5301)"));
        }

        var draftResult = await voucherService.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                disposalDate,
                $"Dispose fixed asset '{item.Name}' (x{item.Quantity})",
                sourceType,
                entries),
            actorUserId,
            cancellationToken);

        item.StateChangedVoucherId = draftResult.Voucher.Id;
        await db.SaveChangesAsync(cancellationToken);

        return new AssetTransitionResult(item, draftResult.Voucher, warnings);
    }

    public async Task<Voucher?> GenerateMonthlyDepreciationDraftAsync(
        int assetId,
        string period,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        if (!DateOnly.TryParseExact(period + "-01", "yyyy-MM-dd", out var periodStart))
        {
            throw new AccountingInvariantException("InvalidPeriodFormat", "Period must be in YYYY-MM format.");
        }

        var item = await db.AssetRegisterItems.FirstOrDefaultAsync(a => a.Id == assetId, cancellationToken)
                   ?? throw new AccountingInvariantException("AssetNotFound", "Asset register item not found.");

        // Invariant 6: Strictly forbidden to depreciate InInventory or non-FixedAsset items
        if (item.State != AssetLifecycleState.FixedAsset)
        {
            throw new AccountingInvariantException("CannotDepreciateNonFixedAsset",
                $"Depreciation is forbidden for '{item.Name}' in state '{item.State}'. Only FixedAsset items may be depreciated.");
        }

        if (!item.UsefulLifeMonths.HasValue || item.UsefulLifeMonths.Value <= 0 || !item.InServiceDate.HasValue)
        {
            throw new AccountingInvariantException("IncompleteAssetDepreciationSetup",
                "FixedAsset must have UsefulLifeMonths and InServiceDate configured before depreciation.");
        }

        // Prevent duplicate depreciation in the same period (both Draft and Posted non-reversed vouchers)
        var assetMarker = $"[Asset#{item.Id}]";
        var alreadyBookedInPeriod = await db.VoucherEntries.AnyAsync(
            e => e.Voucher.AccountingPeriod == period &&
                 e.Voucher.SourceType == VoucherSourceType.Depreciation &&
                 e.Voucher.Status != VoucherStatus.Reversed &&
                 e.Account.Code.StartsWith(StandardAccountCodes.AccumulatedDepreciation) &&
                 e.Memo != null &&
                 e.Memo.Contains(assetMarker),
            cancellationToken);
        if (alreadyBookedInPeriod)
        {
            throw new AccountingInvariantException("DuplicateDepreciationPeriod",
                $"Depreciation for '{item.Name}' in period {period} has already been drafted or posted.");
        }

        // Depreciation starts the month following capitalization
        var firstDepreciableMonth = new DateOnly(item.InServiceDate.Value.Year, item.InServiceDate.Value.Month, 1).AddMonths(1);
        if (periodStart < firstDepreciableMonth)
        {
            return null;
        }

        var originalCost = decimal.Round(item.Quantity * item.UnitCost, 2, MidpointRounding.AwayFromZero);
        var depreciableBase = originalCost - item.ResidualValue;
        var remaining = depreciableBase - item.AccumulatedDepreciation;
        if (remaining <= 0m)
        {
            throw new AccountingInvariantException("OverDepreciationForbidden",
                $"Asset '{item.Name}' is already fully depreciated (accumulated {item.AccumulatedDepreciation:N2} of depreciable base {depreciableBase:N2}).");
        }

        var monthlyAmount = decimal.Round(depreciableBase / item.UsefulLifeMonths.Value, 2, MidpointRounding.AwayFromZero);
        var actualCharge = Math.Min(monthlyAmount, remaining);
        if (actualCharge <= 0m)
        {
            return null;
        }

        var accounts = await coaSeeder.GetByCodesAsync(
            [StandardAccountCodes.AdministrativeExpenses, StandardAccountCodes.AccumulatedDepreciation],
            cancellationToken);

        var periodEnd = periodStart.AddMonths(1).AddDays(-1);
        var draft = await voucherService.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                periodEnd,
                $"Monthly depreciation ({period}) for '{item.Name}'",
                VoucherSourceType.Depreciation,
                [
                    new(accounts[StandardAccountCodes.AdministrativeExpenses].Id, EntryDirection.Debit, actualCharge, item.ProjectTagId, null, null, null, $"{assetMarker} Depreciation {period}: {item.Name}"),
                    new(accounts[StandardAccountCodes.AccumulatedDepreciation].Id, EntryDirection.Credit, actualCharge, item.ProjectTagId, null, null, null, $"{assetMarker} Accumulated depreciation {period}: {item.Name}")
                ]),
            actorUserId,
            cancellationToken);

        // AccumulatedDepreciation is updated strictly upon VoucherService.PostVoucherAsync (not while Draft)
        return draft.Voucher;
    }

    public async Task<IReadOnlyList<AssetRegisterItem>> ListAssetsAsync(
        AssetLifecycleState? state = null,
        int? projectTagId = null,
        CancellationToken cancellationToken = default)
    {
        var query = db.AssetRegisterItems
            .Include(a => a.ProjectTag)
            .Include(a => a.PurchaseVoucher)
            .Include(a => a.StateChangedVoucher)
            .AsQueryable();

        if (state.HasValue)
        {
            query = query.Where(a => a.State == state.Value);
        }

        if (projectTagId.HasValue)
        {
            query = query.Where(a => a.ProjectTagId == projectTagId.Value);
        }

        return await query
            .OrderByDescending(a => a.CreatedAtUtc)
            .ToListAsync(cancellationToken);
    }
}
