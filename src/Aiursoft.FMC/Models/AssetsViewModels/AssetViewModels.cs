using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Aiursoft.FMC.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.FMC.Models.AssetsViewModels;

public class AssetIndexViewModel : UiStackLayoutViewModel
{
    public AssetIndexViewModel()
    {
        PageTitle = "Hardware & Fixed Assets";
    }

    public IReadOnlyList<AssetRegisterItem> Assets { get; init; } = [];
    public AssetLifecycleState? SelectedState { get; init; }
    public IReadOnlyList<AssetProjectOption> Projects { get; init; } = [];
    public IReadOnlyList<AssetVoucherOption> RecentVouchers { get; init; } = [];
    public string CurrentPeriod { get; init; } = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM", CultureInfo.InvariantCulture);
    public bool CanManageAssets { get; init; }
}

public sealed record AssetProjectOption(int Id, string Code, string Name);
public sealed record AssetVoucherOption(int Id, string WordNo, string Summary);

public class RegisterAssetInput
{
    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(200)]
    public string? SpecOrSerial { get; set; }

    [Range(1, 100000)]
    public int Quantity { get; set; } = 1;

    [Range(0.01, 999999999999.99)]
    public decimal UnitCost { get; set; }

    [Required]
    public int PurchaseVoucherId { get; set; }

    public int? ProjectTagId { get; set; }
}
