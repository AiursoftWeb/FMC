using Newtonsoft.Json.Linq;

namespace Aiursoft.FMC.AgentExam;

public static class ExamApprovalPolicies
{
    public const string Approve = "approve";
    public const string Reject = "reject";
    public const string Defer = "defer";

    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Approve,
        Reject,
        Defer
    };
}

public sealed class ExamScenario
{
    public required string SchemaVersion { get; init; }
    public required string Id { get; init; }
    public string? Name { get; init; }
    public double Weight { get; init; } = 1;
    public int TimeoutSeconds { get; init; } = 90;
    public string Culture { get; init; } = "zh-CN";
    public string[] Tags { get; init; } = [];
    public FinanceExamUser User { get; init; } = new();
    public FinanceExamSeed Seed { get; init; } = new();
    public required List<ExamTurn> Turns { get; init; }
}

public sealed class FinanceExamUser
{
    public string UserId { get; init; } = "exam-user-pm";
    public string DisplayName { get; init; } = "Exam PM";
    public bool CanViewProjectFinance { get; init; } = true;
    public bool CanManageProjects { get; init; } = true;
    public bool CanCreateVoucherDrafts { get; init; } = true;
    public bool CanManageAssets { get; init; } = true;
    public bool CanViewExecutiveDashboard { get; init; } = true;
    public string? CurrentProjectCode { get; init; }
}

public sealed class FinanceExamSeed
{
    public decimal OpeningBankBalance { get; init; } = 100_000m;
    public string OpeningDate { get; init; } = "2026-12-01";
    public string TaxpayerType { get; init; } = "SmallScale";
    public List<ExamProjectSeed> Projects { get; init; } = [];
    public List<ExamVoucherSeed> Vouchers { get; init; } = [];
    public List<ExamAssetSeed> Assets { get; init; } = [];
}

public sealed class ExamProjectSeed
{
    public required string Code { get; init; }
    public required string Name { get; init; }
    public string Stage { get; init; } = "Won";
    public string? ColorHex { get; init; } = "#0ea5e9";
    public string? CustomerName { get; init; }
    public string? ExternalContractNo { get; init; }
    public decimal? ContractAmount { get; init; }
    public decimal? SpendingCap { get; init; }
    public List<ExamBudgetLineSeed> BudgetLines { get; init; } = [];
}

public sealed class ExamBudgetLineSeed
{
    public required string Category { get; init; }
    public required string ItemName { get; init; }
    public decimal PlannedQuantity { get; init; } = 1m;
    public decimal PlannedUnitPrice { get; init; }
    public bool Locked { get; init; }
}

public sealed class ExamVoucherSeed
{
    public required string Template { get; init; }
    public required string VoucherDate { get; init; }
    public decimal Amount { get; init; }
    public required string Summary { get; init; }
    public string? ProjectCode { get; init; }
    public string? Counterparty { get; init; }
    public string? DueDate { get; init; }
    public string? InvoiceNo { get; init; }
    public decimal TaxAmount { get; init; }
    public decimal PrepaymentOffsetAmount { get; init; }
    public bool PaidByEmployeeAdvance { get; init; }
    public bool ChargeToInventory { get; init; }
    public bool IsLongTermOverOneYear { get; init; }
    public bool IsInputVatDeductible { get; init; }
    public string? ExpenseAccountCode { get; init; }
    public string? EmployeeReimbursementPayee { get; init; }
    public bool Post { get; init; } = true;
}

public sealed class ExamAssetSeed
{
    public required string Name { get; init; }
    public string? SpecOrSerial { get; init; }
    public int Quantity { get; init; } = 1;
    public decimal UnitCost { get; init; }
    public int PurchaseVoucherIndex { get; init; }
    public string? ProjectCode { get; init; }
    public int? CapitalizeUsefulLifeMonths { get; init; }
    public decimal ResidualValue { get; init; }
    public string? InServiceDate { get; init; }
    public bool PostCapitalization { get; init; } = true;
}

public sealed class ExamTurn
{
    public required string Question { get; init; }
    public string? CurrentProjectCode { get; init; }
    public string ApprovalPolicy { get; init; } = ExamApprovalPolicies.Approve;
    public required List<ExamAssertion> Assertions { get; init; }
    public List<ExamReply> Replay { get; init; } = [];
}

public sealed class ExamAssertion
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Dimension { get; init; }
    public double? Points { get; init; }
    public double Penalty { get; init; }
    public bool Required { get; init; } = true;
    public bool HardFail { get; init; }
    public required JToken Match { get; init; }
    public string Comment { get; init; } = "";
}

public sealed class ExamReply
{
    public string FinishReason { get; init; } = "stop";
    public string? Text { get; init; }
    public string? Thinking { get; init; }
    public List<ExamCall> Calls { get; init; } = [];
}

public sealed class ExamCall
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required JObject Arguments { get; init; }
}
