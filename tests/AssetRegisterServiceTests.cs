using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Assets;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Tests;

[TestClass]
public class AssetRegisterServiceTests
{
    [TestMethod]
    public async Task Invariant6_SyncsStateStrictlyOnPosting_BlocksInventoryOrDuplicateOrOverDepreciation()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(200000m, new DateOnly(2026, 10, 1));

        var pmService = new ProjectManagementService(h.Db);
        var assetService = new AssetRegisterService(h.Db, h.CoaSeeder, h.Vouchers);
        var project = await pmService.CreateProjectAsync(new UpsertProjectTagRequest(
            "PRJ-HW-01", "Hardware Delivery Project", null, ProjectStage.Won, "Client A", null, h.MakerUser.Id, 50000m, null));

        // Purchase 2 laptops into inventory (1405): 12,000 + 6,000 = 18,000
        var purchase = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.HardwarePurchaseToInventory,
                new DateOnly(2026, 10, 10),
                18000m,
                "Purchase laptops into inventory",
                Counterparty: "Lenovo"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(purchase.Voucher.Id, h.CheckerUser.Id);

        var laptopForOffice = await assetService.RegisterInventoryItemAsync(new RegisterInventoryItemRequest(
            "ThinkPad X1", "SN-001", 1, 12000m, purchase.Voucher.Id));
        var laptopForClient = await assetService.RegisterInventoryItemAsync(new RegisterInventoryItemRequest(
            "ThinkPad T14", "SN-002", 1, 6000m, purchase.Voucher.Id));

        // Forbidden: Depreciating InInventory item
        var invDepEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            assetService.GenerateMonthlyDepreciationDraftAsync(laptopForOffice.Id, "2026-11", h.MakerUser.Id));
        Assert.AreEqual("CannotDepreciateNonFixedAsset", invDepEx.Code);

        // Path A: InInventory -> DeliveredToProject stays InInventory while Draft, transitions only upon Post
        var delivered = await assetService.DeliverToProjectAsync(
            laptopForClient.Id, project.Id, new DateOnly(2026, 10, 15), h.MakerUser.Id);
        Assert.AreEqual(AssetLifecycleState.InInventory, delivered.Asset.State);
        Assert.IsNotNull(delivered.GeneratedDraftVoucher);

        // Deleting a rejected transition draft cleanly releases the asset back to InInventory
        await h.Vouchers.DeleteDraftAsync(delivered.GeneratedDraftVoucher.Id);
        var releasedClientLaptop = await h.Db.AssetRegisterItems.SingleAsync(a => a.Id == laptopForClient.Id);
        Assert.AreEqual(AssetLifecycleState.InInventory, releasedClientLaptop.State);
        Assert.IsNull(releasedClientLaptop.StateChangedVoucherId);

        // Re-deliver and post -> now transitions to DeliveredToProject
        var delivered2 = await assetService.DeliverToProjectAsync(
            laptopForClient.Id, project.Id, new DateOnly(2026, 10, 15), h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(delivered2.GeneratedDraftVoucher!.Id, h.CheckerUser.Id);
        var postedClientLaptop = await h.Db.AssetRegisterItems.SingleAsync(a => a.Id == laptopForClient.Id);
        Assert.AreEqual(AssetLifecycleState.DeliveredToProject, postedClientLaptop.State);

        // Path B: InInventory -> FixedAsset (2-month useful life < 36 emits statutory tax-life warning; 2,000 residual -> 5,000/month)
        var cap = await assetService.CapitalizeToFixedAssetAsync(
            laptopForOffice.Id, usefulLifeMonths: 2, residualValue: 2000m,
            inServiceDate: new DateOnly(2026, 10, 18), actorUserId: h.MakerUser.Id);
        Assert.AreEqual(AssetLifecycleState.InInventory, cap.Asset.State);
        Assert.IsNotNull(cap.Warnings);
        Assert.IsNotEmpty(cap.Warnings);
        await h.Vouchers.PostVoucherAsync(cap.GeneratedDraftVoucher!.Id, h.CheckerUser.Id);
        var fixedLaptop = await h.Db.AssetRegisterItems.SingleAsync(a => a.Id == laptopForOffice.Id);
        Assert.AreEqual(AssetLifecycleState.FixedAsset, fixedLaptop.State);

        // Forbidden: FixedAsset -> DeliveredToProject
        var illegalDeliverEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            assetService.DeliverToProjectAsync(laptopForOffice.Id, project.Id, new DateOnly(2026, 11, 1), h.MakerUser.Id));
        Assert.AreEqual("InvalidAssetTransition", illegalDeliverEx.Code);

        // Same month as InServiceDate (2026-10) produces null (depreciation starts the following month)
        var sameMonthDraft = await assetService.GenerateMonthlyDepreciationDraftAsync(laptopForOffice.Id, "2026-10", h.MakerUser.Id);
        Assert.IsNull(sameMonthDraft);

        // Month 1 (2026-11): 5,000 — AccumulatedDepreciation remains 0 while Draft, duplicate period blocked
        var dep1 = await assetService.GenerateMonthlyDepreciationDraftAsync(laptopForOffice.Id, "2026-11", h.MakerUser.Id);
        Assert.IsNotNull(dep1);
        Assert.AreEqual(VoucherSourceType.Depreciation, dep1.SourceType);
        Assert.AreEqual(0m, (await h.Db.AssetRegisterItems.SingleAsync(a => a.Id == laptopForOffice.Id)).AccumulatedDepreciation);

        var dupPeriodEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            assetService.GenerateMonthlyDepreciationDraftAsync(laptopForOffice.Id, "2026-11", h.MakerUser.Id));
        Assert.AreEqual("DuplicateDepreciationPeriod", dupPeriodEx.Code);

        await h.Vouchers.PostVoucherAsync(dep1.Id, h.CheckerUser.Id);
        Assert.AreEqual(5000m, (await h.Db.AssetRegisterItems.SingleAsync(a => a.Id == laptopForOffice.Id)).AccumulatedDepreciation);

        // Month 2 (2026-12): 5,000 (total 10,000 == 12,000 - 2,000 residual)
        var dep2 = await assetService.GenerateMonthlyDepreciationDraftAsync(laptopForOffice.Id, "2026-12", h.MakerUser.Id);
        Assert.IsNotNull(dep2);
        await h.Vouchers.PostVoucherAsync(dep2.Id, h.CheckerUser.Id);
        Assert.AreEqual(10000m, (await h.Db.AssetRegisterItems.SingleAsync(a => a.Id == laptopForOffice.Id)).AccumulatedDepreciation);

        // Month 3 (2027-01): over-depreciation strictly blocked
        var overDepEx = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            assetService.GenerateMonthlyDepreciationDraftAsync(laptopForOffice.Id, "2027-01", h.MakerUser.Id));
        Assert.AreEqual("OverDepreciationForbidden", overDepEx.Code);

        // Dispose FixedAsset draft can be deleted cleanly without FK crash
        var discardedDispose = await assetService.DisposeFixedAssetAsync(laptopForOffice.Id, new DateOnly(2027, 1, 5), h.MakerUser.Id);
        Assert.IsNotNull(discardedDispose.GeneratedDraftVoucher);
        await h.Vouchers.DeleteDraftAsync(discardedDispose.GeneratedDraftVoucher.Id);
        var stillFixed = await h.Db.AssetRegisterItems.SingleAsync(a => a.Id == laptopForOffice.Id);
        Assert.AreEqual(AssetLifecycleState.FixedAsset, stillFixed.State);
        Assert.IsNull(stillFixed.StateChangedVoucherId);

        // Dispose FixedAsset via statutory 1606 Liquidation -> 2221 Disposal VAT + 5711 Non-Operating Expense (never 5602)
        // Net book value = 2,000; gross proceeds = 550 with 50 VAT -> net proceeds = 500 -> net loss = 1,500
        var disposeRes = await assetService.DisposeFixedAssetAsync(laptopForOffice.Id, new DateOnly(2027, 1, 6), h.MakerUser.Id, disposalProceeds: 550m, disposalVatAmount: 50m);
        Assert.IsNotNull(disposeRes.GeneratedDraftVoucher);
        Assert.IsTrue(disposeRes.GeneratedDraftVoucher.Entries.Any(e => e.Account.Code == StandardAccountCodes.FixedAssetLiquidation));
        Assert.IsTrue(disposeRes.GeneratedDraftVoucher.Entries.Any(e => e.Account.Code == StandardAccountCodes.VatOutputTax && e.Direction == EntryDirection.Credit && e.Amount == 50m));
        Assert.IsTrue(disposeRes.GeneratedDraftVoucher.Entries.Any(e => e.Account.Code == StandardAccountCodes.NonOperatingExpenses && e.Amount == 1500m));
        Assert.IsFalse(disposeRes.GeneratedDraftVoucher.Entries.Any(e => e.Account.Code == StandardAccountCodes.AdministrativeExpenses));

        await h.Vouchers.PostVoucherAsync(disposeRes.GeneratedDraftVoucher.Id, h.CheckerUser.Id);
        var disposed = await h.Db.AssetRegisterItems.SingleAsync(a => a.Id == laptopForOffice.Id);
        Assert.AreEqual(AssetLifecycleState.Disposed, disposed.State);

        // Reversing disposal voucher reverts state cleanly back to FixedAsset; reversing depreciation reverts AccumulatedDepreciation
        await h.Vouchers.ReverseVoucherAsync(disposeRes.GeneratedDraftVoucher.Id, new DateOnly(2027, 1, 7), "Reversal test", h.CheckerUser.Id);
        var revertedToFixed = await h.Db.AssetRegisterItems.SingleAsync(a => a.Id == laptopForOffice.Id);
        Assert.AreEqual(AssetLifecycleState.FixedAsset, revertedToFixed.State);
        Assert.IsNull(revertedToFixed.StateChangedVoucherId);

        // Reversing capitalization while depreciation is still posted must be blocked
        var capRevBlocked = await Assert.ThrowsExactlyAsync<AccountingInvariantException>(() =>
            h.Vouchers.ReverseVoucherAsync(cap.GeneratedDraftVoucher.Id, new DateOnly(2027, 1, 8), "Blocked while depreciated", h.CheckerUser.Id));
        Assert.AreEqual("CannotReverseCapitalizationWithDepreciation", capRevBlocked.Code);

        // Reversing depreciation reduces AccumulatedDepreciation back to 5,000
        await h.Vouchers.ReverseVoucherAsync(dep2.Id, new DateOnly(2027, 1, 8), "Reverse Dec depreciation", h.CheckerUser.Id);
        Assert.AreEqual(5000m, (await h.Db.AssetRegisterItems.SingleAsync(a => a.Id == laptopForOffice.Id)).AccumulatedDepreciation);
    }
}
