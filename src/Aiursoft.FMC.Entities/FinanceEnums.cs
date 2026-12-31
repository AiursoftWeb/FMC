namespace Aiursoft.FMC.Entities;

public enum AccountCategory
{
    Asset = 1,
    Liability = 2,
    Equity = 3,
    Cost = 4,
    Revenue = 5,
    Expense = 6
}

public enum EntryDirection
{
    Debit = 1,
    Credit = 2
}

public enum VoucherStatus
{
    Draft = 1,
    Posted = 2,
    Reversed = 3
}

public enum VoucherSourceType
{
    Manual = 1,
    AiDraft = 2,
    Depreciation = 3,
    Payroll = 4,
    Reversal = 5
}

public enum AttachmentKind
{
    Invoice = 1,
    BankSlip = 2,
    Contract = 3,
    Receipt = 4,
    Other = 5
}

public enum ProjectStage
{
    Lead = 1,
    Won = 2,
    Completed = 3,
    Lost = 4,
    Internal = 5
}

public enum BudgetCategory
{
    Hardware = 1,
    Labor = 2,
    Travel = 3,
    Outsource = 4,
    Other = 5
}

public enum AssetLifecycleState
{
    InInventory = 1,
    DeliveredToProject = 2,
    FixedAsset = 3,
    Disposed = 4
}
