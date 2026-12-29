using Aiursoft.FMC.Services.Ledger;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.FMC.Models.ReportsViewModels;

public class TrialBalanceViewModel : UiStackLayoutViewModel
{
    public TrialBalanceViewModel()
    {
        PageTitle = "Trial Balance";
    }

    public required TrialBalanceReport Report { get; init; }
    public bool CanExport { get; init; }
    public bool CanCreateClosingDraft { get; init; }
}

public class IncomeStatementViewModel : UiStackLayoutViewModel
{
    public IncomeStatementViewModel()
    {
        PageTitle = "Income Statement";
    }

    public required IncomeStatementReport Report { get; init; }
    public bool CanExport { get; init; }
    public bool CanCreateClosingDraft { get; init; }
}

public class BalanceSheetViewModel : UiStackLayoutViewModel
{
    public BalanceSheetViewModel()
    {
        PageTitle = "Balance Sheet";
    }

    public required BalanceSheetReport Report { get; init; }
    public bool CanExport { get; init; }
}

public class VoucherJournalViewModel : UiStackLayoutViewModel
{
    public VoucherJournalViewModel()
    {
        PageTitle = "Voucher Journal";
    }

    public required string StartPeriod { get; init; }
    public required string EndPeriod { get; init; }
    public IReadOnlyList<VoucherJournalLine> Lines { get; init; } = [];
    public decimal TotalDebit { get; init; }
    public decimal TotalCredit { get; init; }
    public bool CanExport { get; init; }
}
