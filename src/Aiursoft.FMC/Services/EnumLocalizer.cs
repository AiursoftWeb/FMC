using Aiursoft.FMC.Entities;
using Aiursoft.Scanner.Abstractions;
using Microsoft.Extensions.Localization;

namespace Aiursoft.FMC.Services;

public class EnumLocalizer(IStringLocalizer<EnumLocalizer> localizer) : IScopedDependency
{
    public string Localize(ProjectStage stage) => stage switch
    {
        ProjectStage.Lead => localizer["Lead"],
        ProjectStage.Won => localizer["Won"],
        ProjectStage.Completed => localizer["Completed"],
        ProjectStage.Lost => localizer["Lost"],
        ProjectStage.Internal => localizer["Internal"],
        _ => localizer["Unknown"]
    };

    public string Localize(BudgetCategory category) => category switch
    {
        BudgetCategory.Hardware => localizer["Hardware"],
        BudgetCategory.Labor => localizer["Labor"],
        BudgetCategory.Travel => localizer["Travel"],
        BudgetCategory.Outsource => localizer["Outsource"],
        BudgetCategory.Other => localizer["Other"],
        _ => localizer["Unknown"]
    };

    public string Localize(VoucherStatus status) => status switch
    {
        VoucherStatus.Draft => localizer["Draft"],
        VoucherStatus.Posted => localizer["Posted"],
        VoucherStatus.Reversed => localizer["Reversed"],
        _ => localizer["Unknown"]
    };

    public string Localize(VoucherSourceType sourceType) => sourceType switch
    {
        VoucherSourceType.Manual => localizer["Manual"],
        VoucherSourceType.AiDraft => localizer["AI Draft"],
        VoucherSourceType.Depreciation => localizer["Depreciation"],
        VoucherSourceType.Payroll => localizer["Payroll"],
        VoucherSourceType.Reversal => localizer["Reversal"],
        _ => localizer["Unknown"]
    };

    public string Localize(EntryDirection direction) => direction switch
    {
        EntryDirection.Debit => localizer["Debit"],
        EntryDirection.Credit => localizer["Credit"],
        _ => localizer["Unknown"]
    };

    public string Localize(AttachmentKind kind) => kind switch
    {
        AttachmentKind.Invoice => localizer["Invoice"],
        AttachmentKind.BankSlip => localizer["Bank Slip"],
        AttachmentKind.Contract => localizer["Contract"],
        AttachmentKind.Receipt => localizer["Receipt"],
        AttachmentKind.Other => localizer["Other"],
        _ => localizer["Unknown"]
    };

    public string Localize(AssetLifecycleState state) => state switch
    {
        AssetLifecycleState.InInventory => localizer["In Inventory"],
        AssetLifecycleState.DeliveredToProject => localizer["Delivered to Project"],
        AssetLifecycleState.FixedAsset => localizer["Fixed Asset"],
        AssetLifecycleState.Disposed => localizer["Disposed"],
        _ => localizer["Unknown"]
    };

    public string Localize(AccountCategory category) => category switch
    {
        AccountCategory.Asset => localizer["Asset"],
        AccountCategory.Liability => localizer["Liability"],
        AccountCategory.Equity => localizer["Equity"],
        AccountCategory.Cost => localizer["Cost"],
        AccountCategory.Revenue => localizer["Revenue"],
        AccountCategory.Expense => localizer["Expense"],
        _ => localizer["Unknown"]
    };
}
