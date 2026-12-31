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
    public const string FixedAssetLiquidation = "1606";
    public const string IntangibleAssets = "1701";
    public const string AccumulatedAmortization = "1702";
    public const string LongTermDeferredExpenses = "1801";

    public const string AccountsPayable = "2202";
    public const string UnearnedRevenue = "2203";
    public const string EmployeePayrollPayable = "2211";
    public const string TaxesPayable = "2221";
    public const string VatInputTax = "222101";
    public const string VatOutputTax = "222102";
    public const string PersonalIncomeTaxPayable = "222103";
    public const string CorporateIncomeTaxPayable = "222104";
    public const string OtherPayables = "2241";

    public const string PaidInCapital = "3001";
    public const string CurrentYearProfit = "3103";
    public const string RetainedEarnings = "3104";

    public const string ProjectFulfillmentCost = "4001";

    public const string PrimaryOperatingRevenue = "5001";
    public const string OtherOperatingRevenue = "5051";
    public const string NonOperatingIncome = "5301";
    public const string PrimaryOperatingCost = "5401";
    public const string TaxesAndSurcharges = "5403";
    public const string SellingExpenses = "5601";
    public const string SellingEntertainmentExpenses = "560101";
    public const string AdministrativeExpenses = "5602";
    public const string AdministrativeEntertainmentExpenses = "560201";
    public const string FinancialExpenses = "5603";
    public const string NonOperatingExpenses = "5711";
    public const string IncomeTaxExpense = "5801";

    public static bool Matches(string code, string prefix) =>
        code.StartsWith(prefix, StringComparison.Ordinal);

    public static bool IsPayrollPayable(string code) => Matches(code, EmployeePayrollPayable);

    public static bool IsCash(string code) =>
        Matches(code, Cash) || Matches(code, Bank);

    public static bool IsProjectCost(string code) =>
        Matches(code, ProjectFulfillmentCost) ||
        Matches(code, PrimaryOperatingCost) ||
        Matches(code, SellingExpenses) ||
        Matches(code, AdministrativeExpenses);

    public static bool IsOperatingRevenue(string code) =>
        Matches(code, PrimaryOperatingRevenue) || Matches(code, OtherOperatingRevenue);

    public static bool IsOverhead(string code) =>
        Matches(code, SellingExpenses) ||
        Matches(code, AdministrativeExpenses) ||
        Matches(code, FinancialExpenses) ||
        Matches(code, TaxesAndSurcharges);
}

public sealed record PresetAccountDefinition(
    string Code,
    string Name,
    AccountCategory Category,
    EntryDirection NormalBalance,
    bool AllowNegativeBalance = false,
    string? ParentCode = null);

public class ChartOfAccountsSeeder(TemplateDbContext db) : IScopedDependency
{
    public static readonly IReadOnlyList<PresetAccountDefinition> Presets =
    [
        // Asset (12 accounts)
        new(StandardAccountCodes.Cash, "库存现金", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.Bank, "银行存款", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.AccountsReceivable, "应收账款", AccountCategory.Asset, EntryDirection.Debit, AllowNegativeBalance: true),
        new(StandardAccountCodes.Prepayments, "预付账款", AccountCategory.Asset, EntryDirection.Debit, AllowNegativeBalance: true),
        new(StandardAccountCodes.OtherReceivables, "其他应收款", AccountCategory.Asset, EntryDirection.Debit, AllowNegativeBalance: true),
        new(StandardAccountCodes.Inventory, "库存商品", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.FixedAssets, "固定资产", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.AccumulatedDepreciation, "累计折旧", AccountCategory.Asset, EntryDirection.Credit),
        new(StandardAccountCodes.FixedAssetLiquidation, "固定资产清理", AccountCategory.Asset, EntryDirection.Debit, AllowNegativeBalance: true),
        new(StandardAccountCodes.IntangibleAssets, "无形资产", AccountCategory.Asset, EntryDirection.Debit),
        new(StandardAccountCodes.AccumulatedAmortization, "累计摊销", AccountCategory.Asset, EntryDirection.Credit),
        new(StandardAccountCodes.LongTermDeferredExpenses, "长期待摊费用", AccountCategory.Asset, EntryDirection.Debit),

        // Liability (5 top-level + 4 statutory tax sub-accounts under 2221 per 财会〔2016〕22号)
        new(StandardAccountCodes.AccountsPayable, "应付账款", AccountCategory.Liability, EntryDirection.Credit, AllowNegativeBalance: true),
        new(StandardAccountCodes.UnearnedRevenue, "预收账款", AccountCategory.Liability, EntryDirection.Credit, AllowNegativeBalance: true),
        new(StandardAccountCodes.EmployeePayrollPayable, "应付职工薪酬", AccountCategory.Liability, EntryDirection.Credit),
        new(StandardAccountCodes.TaxesPayable, "应交税费", AccountCategory.Liability, EntryDirection.Credit, AllowNegativeBalance: true),
        new(StandardAccountCodes.VatInputTax, "应交税费—应交增值税（进项税额）", AccountCategory.Liability, EntryDirection.Credit, AllowNegativeBalance: true, ParentCode: StandardAccountCodes.TaxesPayable),
        new(StandardAccountCodes.VatOutputTax, "应交税费—应交增值税（销项税额）", AccountCategory.Liability, EntryDirection.Credit, AllowNegativeBalance: true, ParentCode: StandardAccountCodes.TaxesPayable),
        new(StandardAccountCodes.PersonalIncomeTaxPayable, "应交税费—应交个人所得税", AccountCategory.Liability, EntryDirection.Credit, AllowNegativeBalance: true, ParentCode: StandardAccountCodes.TaxesPayable),
        new(StandardAccountCodes.CorporateIncomeTaxPayable, "应交税费—应交企业所得税", AccountCategory.Liability, EntryDirection.Credit, AllowNegativeBalance: true, ParentCode: StandardAccountCodes.TaxesPayable),
        new(StandardAccountCodes.OtherPayables, "其他应付款", AccountCategory.Liability, EntryDirection.Credit, AllowNegativeBalance: true),

        // Equity (3 accounts)
        new(StandardAccountCodes.PaidInCapital, "实收资本", AccountCategory.Equity, EntryDirection.Credit),
        new(StandardAccountCodes.CurrentYearProfit, "本年利润", AccountCategory.Equity, EntryDirection.Credit, AllowNegativeBalance: true),
        new(StandardAccountCodes.RetainedEarnings, "利润分配", AccountCategory.Equity, EntryDirection.Credit, AllowNegativeBalance: true),

        // Cost (1 account)
        new(StandardAccountCodes.ProjectFulfillmentCost, "生产成本（项目履约成本）", AccountCategory.Cost, EntryDirection.Debit),

        // Revenue & Expense / P&L (10 accounts)
        new(StandardAccountCodes.PrimaryOperatingRevenue, "主营业务收入", AccountCategory.Revenue, EntryDirection.Credit),
        new(StandardAccountCodes.OtherOperatingRevenue, "其他业务收入", AccountCategory.Revenue, EntryDirection.Credit),
        new(StandardAccountCodes.NonOperatingIncome, "营业外收入", AccountCategory.Revenue, EntryDirection.Credit),
        new(StandardAccountCodes.PrimaryOperatingCost, "主营业务成本", AccountCategory.Expense, EntryDirection.Debit),
        new(StandardAccountCodes.TaxesAndSurcharges, "税金及附加", AccountCategory.Expense, EntryDirection.Debit),
        new(StandardAccountCodes.SellingExpenses, "销售费用", AccountCategory.Expense, EntryDirection.Debit),
        new(StandardAccountCodes.SellingEntertainmentExpenses, "销售费用—业务招待费", AccountCategory.Expense, EntryDirection.Debit, ParentCode: StandardAccountCodes.SellingExpenses),
        new(StandardAccountCodes.AdministrativeExpenses, "管理费用", AccountCategory.Expense, EntryDirection.Debit),
        new(StandardAccountCodes.AdministrativeEntertainmentExpenses, "管理费用—业务招待费", AccountCategory.Expense, EntryDirection.Debit, ParentCode: StandardAccountCodes.AdministrativeExpenses),
        new(StandardAccountCodes.FinancialExpenses, "财务费用", AccountCategory.Expense, EntryDirection.Debit, AllowNegativeBalance: true),
        new(StandardAccountCodes.NonOperatingExpenses, "营业外支出", AccountCategory.Expense, EntryDirection.Debit),
        new(StandardAccountCodes.IncomeTaxExpense, "所得税费用", AccountCategory.Expense, EntryDirection.Debit)
    ];

    public async Task<int> SeedAsync(CancellationToken cancellationToken = default)
    {
        var existingByCode = await db.Accounts
            .ToDictionaryAsync(a => a.Code, StringComparer.Ordinal, cancellationToken);

        var added = 0;
        var updated = false;

        // Pass 1: Top-level accounts (ParentCode == null)
        foreach (var preset in Presets.Where(p => p.ParentCode is null))
        {
            if (existingByCode.TryGetValue(preset.Code, out var existing))
            {
                if (existing.IsSystemPreset && existing.AllowNegativeBalance != preset.AllowNegativeBalance)
                {
                    existing.AllowNegativeBalance = preset.AllowNegativeBalance;
                    updated = true;
                }
                continue;
            }

            var entity = new Account
            {
                Code = preset.Code,
                Name = preset.Name,
                Category = preset.Category,
                NormalBalance = preset.NormalBalance,
                ParentId = null,
                IsEnabled = true,
                IsSystemPreset = true,
                AllowNegativeBalance = preset.AllowNegativeBalance
            };
            db.Accounts.Add(entity);
            existingByCode[preset.Code] = entity;
            added++;
        }

        if (added > 0 || updated)
        {
            await db.SaveChangesAsync(cancellationToken);
            updated = false;
        }

        // Pass 2: Child sub-accounts linked via ParentId
        var addedChildren = 0;
        foreach (var preset in Presets.Where(p => p.ParentCode is not null))
        {
            var parentId = existingByCode.TryGetValue(preset.ParentCode!, out var parent) ? parent.Id : (int?)null;
            if (existingByCode.TryGetValue(preset.Code, out var existing))
            {
                if (existing.IsSystemPreset &&
                    (existing.AllowNegativeBalance != preset.AllowNegativeBalance || existing.ParentId != parentId))
                {
                    existing.AllowNegativeBalance = preset.AllowNegativeBalance;
                    existing.ParentId = parentId;
                    updated = true;
                }
                continue;
            }

            var child = new Account
            {
                Code = preset.Code,
                Name = preset.Name,
                Category = preset.Category,
                NormalBalance = preset.NormalBalance,
                ParentId = parentId,
                IsEnabled = true,
                IsSystemPreset = true,
                AllowNegativeBalance = preset.AllowNegativeBalance
            };
            db.Accounts.Add(child);
            existingByCode[preset.Code] = child;
            addedChildren++;
        }

        if (addedChildren > 0 || updated)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return added + addedChildren;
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
