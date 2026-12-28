using Aiursoft.FMC.Entities;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.FMC.Services.Ledger;

public static class StandardAccountCodes
{
    public const string Cash = "1001";
    public const string Bank = "1002";
    public const string AccountsReceivable = "1122";
    public const string Prepayments = "1123";
    public const string OtherReceivables = "1221";
    public const string Inventory = "1405";
    public const string FixedAssets = "1601";
    public const string AccumulatedDepreciation = "1602";
    public const string IntangibleAssets = "1701";
    public const string AccumulatedAmortization = "1702";
    public const string LongTermDeferredExpenses = "1801";

    public const string AccountsPayable = "2202";
    public const string UnearnedRevenue = "2203";
    public const string EmployeePayrollPayable = "2211";
    public const string TaxesPayable = "2221";
    public const string OtherPayables = "2241";

    public const string PaidInCapital = "3001";
    public const string CurrentYearProfit = "3103";
    public const string RetainedEarnings = "3104";

    public const string ProjectFulfillmentCost = "4001";

    public const string PrimaryOperatingRevenue = "5001";
    public const string OtherOperatingRevenue = "5051";
    public const string PrimaryOperatingCost = "5401";
    public const string SellingExpenses = "5601";
    public const string AdministrativeExpenses = "5602";
    public const string FinancialExpenses = "5603";
    public const string IncomeTaxExpense = "5801";
}

public sealed record PresetAccountDefinition(
    string Code,
    string Name,
    AccountCategory Category,
    EntryDirection NormalBalance,
    bool AllowNegativeBalance = false);

public class ChartOfAccountsSeeder(TemplateDbContext db) : IScopedDependency
{
    public static readonly IReadOnlyList<PresetAccountDefinition> Presets =
    [
        // Asset (11 accounts, including 1123 Prepayments)
        new(StandardAccountCodes.Cash, "库存现金", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.Bank, "银行存款", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.AccountsReceivable, "应收账款", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.Prepayments, "预付账款", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.OtherReceivables, "其他应收款", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.Inventory, "库存商品", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.FixedAssets, "固定资产", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.AccumulatedDepreciation, "累计折旧", AccountCategory.Asset, EntryDirection.Credit),
        new(StandardAccountCodes.IntangibleAssets, "无形资产", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.AccumulatedAmortization, "累计摊销", AccountCategory.Asset, EntryDirection.Credit),
        new(StandardAccountCodes.LongTermDeferredExpenses, "长期待摊费用", AccountCategory.Asset, EntryDirection.Debit),

        // Liability (5 accounts)
        new(StandardAccountCodes.AccountsPayable, "应付账款", AccountCategory.Liability, EntryDirection.Credit),
        new(StandardAccountCodes.UnearnedRevenue, "预收账款", AccountCategory.Liability, EntryDirection.Credit),
        new(StandardAccountCodes.EmployeePayrollPayable, "应付职工薪酬", AccountCategory.Liability, EntryDirection.Credit),
        new(StandardAccountCodes.TaxesPayable, "应交税费", AccountCategory.Liability, EntryDirection.Credit, AllowNegativeBalance: true),
        new(StandardAccountCodes.OtherPayables, "其他应付款", AccountCategory.Liability, EntryDirection.Credit),

        // Equity (3 accounts)
        new(StandardAccountCodes.PaidInCapital, "实收资本", AccountCategory.Equity, EntryDirection.Credit),
        new(StandardAccountCodes.CurrentYearProfit, "本年利润", AccountCategory.Equity, EntryDirection.Credit, AllowNegativeBalance: true),
        new(StandardAccountCodes.RetainedEarnings, "利润分配", AccountCategory.Equity, EntryDirection.Credit, AllowNegativeBalance: true),

        // Cost (1 account)
        new(StandardAccountCodes.ProjectFulfillmentCost, "生产成本（项目履约成本）", AccountCategory.Cost, EntryDirection.Debit),

        // Revenue & Expense / P&L (7 accounts)
        new(StandardAccountCodes.PrimaryOperatingRevenue, "主营业务收入", AccountCategory.Revenue, EntryDirection.Credit),
        new(StandardAccountCodes.OtherOperatingRevenue, "其他业务收入", AccountCategory.Revenue, EntryDirection.Credit),
        new(StandardAccountCodes.PrimaryOperatingCost, "主营业务成本", AccountCategory.Expense, EntryDirection.Debit),
        new(StandardAccountCodes.SellingExpenses, "销售费用", AccountCategory.Expense, EntryDirection.Debit),
        new(StandardAccountCodes.AdministrativeExpenses, "管理费用", AccountCategory.Expense, EntryDirection.Debit),
        new(StandardAccountCodes.FinancialExpenses, "财务费用", AccountCategory.Expense, EntryDirection.Debit, AllowNegativeBalance: true),
        new(StandardAccountCodes.IncomeTaxExpense, "所得税费用", AccountCategory.Expense, EntryDirection.Debit)
    ];

    public async Task<int> SeedAsync(CancellationToken cancellationToken = default)
    {
        var existingCodes = await db.Accounts
            .Select(a => a.Code)
            .ToHashSetAsync(cancellationToken);

        var added = 0;
        foreach (var preset in Presets)
        {
            if (existingCodes.Contains(preset.Code))
            {
                continue;
            }

            db.Accounts.Add(new Account
            {
                Code = preset.Code,
                Name = preset.Name,
                Category = preset.Category,
                NormalBalance = preset.NormalBalance,
                ParentId = null,
                IsEnabled = true,
                IsSystemPreset = true,
                AllowNegativeBalance = preset.AllowNegativeBalance
            });
            added++;
        }

        if (added > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return added;
    }

    public async Task<Dictionary<string, Account>> GetByCodesAsync(
        IEnumerable<string> codes,
        CancellationToken cancellationToken = default)
    {
        var codeSet = codes.Distinct(StringComparer.Ordinal).ToArray();
        return await db.Accounts
            .Where(a => codeSet.Contains(a.Code))
            .ToDictionaryAsync(a => a.Code, StringComparer.Ordinal, cancellationToken);
    }
}
