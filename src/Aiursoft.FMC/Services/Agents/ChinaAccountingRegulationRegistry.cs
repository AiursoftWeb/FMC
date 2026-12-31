namespace Aiursoft.FMC.Services.Agents;

public sealed record AccountingRegulationClause(
    string Id,
    string Topic,
    string Citation,
    string EffectiveDate,
    string OriginalText,
    IReadOnlyList<string> Keywords,
    bool AutoDiscloseInReminder = true);

public sealed record AccountingRegulationIndexItem(
    string Id,
    string Topic,
    string Citation,
    string EffectiveDate);

/// <summary>
/// Immutable, versioned registry of authoritative Chinese accounting standards and tax regulation texts
/// used for tiered progressive disclosure: high-risk daily rules via ephemeral turn-level &lt;system-reminder&gt;
/// blocks (Push), and full statutory lookup via query_accounting_regulations (Pull).
/// </summary>
public static class ChinaAccountingRegulationRegistry
{
    public const string RegistryVersion = "CN-FMC-REG-2026.2";

    public static IReadOnlyList<AccountingRegulationClause> Clauses { get; } =
    [
        new(
            Id: "CN-ACCT-LAW-ART9",
            Topic: "authenticity_and_accrual",
            Citation: "《中华人民共和国会计法》第九条",
            EffectiveDate: "2024-07-01",
            OriginalText: "各单位必须根据实际发生的经济业务事项进行会计核算，填制会计凭证，登记会计账簿，编制财务会计报告。任何单位不得以虚假的经济业务事项或者资料进行会计核算。",
            Keywords: ["预算", "计划", "打算", "未发生", "没发生", "没有发票", "无发票", "拟", "将要", "budget", "plan", "future"]),

        new(
            Id: "CN-ASBE-SE-ART65",
            Topic: "expense_recognition_and_classification",
            Citation: "《小企业会计准则》（财会〔2011〕17号）第六十五条",
            EffectiveDate: "2013-01-01",
            OriginalText: "小企业的费用应当在发生时按照其发生额计入当期损益。销售费用是指小企业在销售商品或提供劳务过程中发生的各种费用（含销售业务招待费、差旅费等）；管理费用是指小企业为组织和管理生产经营发生的其他费用（含管理部门业务招待费等）。",
            Keywords: ["费用", "报销", "差旅", "招待", "餐", "饭", "销售费用", "管理费用", "reimbursement", "expense", "travel", "dinner", "meal"]),

        new(
            Id: "CN-VAT-2016-36-ART27",
            Topic: "vat_non_deductible_input",
            Citation: "《财政部 国家税务总局关于全面推开营业税改征增值税试点的通知》（财税〔2016〕36号）附件1第二十七条",
            EffectiveDate: "2016-05-01",
            OriginalText: "下列项目的进项税额不得从销项税额中抵扣：（一）用于简易计税方法计税项目、免征增值税项目、集体福利或者个人消费的购进货物、加工修理修配劳务、服务、无形资产和不动产；……（六）购进的贷款服务、餐饮服务、居民日常服务和娱乐服务。",
            Keywords: ["招待", "餐", "饭", "宴请", "请客", "福利", "娱乐", "进项", "专票", "抵扣", "增值税", "vat", "dinner", "meal", "catering", "entertainment"]),

        new(
            Id: "CN-CIT-ART43",
            Topic: "cit_entertainment_deduction_limit",
            Citation: "《中华人民共和国企业所得税法实施条例》第四十三条",
            EffectiveDate: "2025-01-20",
            OriginalText: "企业发生的与生产经营活动有关的业务招待费支出，按照发生额的60%扣除，但最高不得超过当年销售（营业）收入的5‰。",
            Keywords: ["招待", "餐", "饭", "宴请", "请客", "用餐", "吃饭", "entertainment", "dinner", "hospitality"]),

        new(
            Id: "CN-VAT-2016-22",
            Topic: "vat_taxpayer_accounting_rules",
            Citation: "《增值税会计处理规定》（财会〔2016〕22号）",
            EffectiveDate: "2016-12-03",
            OriginalText: "一般纳税人应在“应交税费”科目下设置“应交增值税（进项税额、销项税额等）”明细科目，取得合法有效增值税专用发票且不属于不得抵扣项目的进项税额可予抵扣；小规模纳税人只需在“应交税费”科目下设置“应交增值税”明细科目，不需要设置上述专栏，购进货物、服务等支付的增值税直接计入相关成本费用，不得抵扣进项税额。",
            Keywords: ["增值税", "专票", "税额", "含税", "不含税", "抵扣", "进项", "销项", "一般纳税人", "小规模", "采购", "硬件", "服务器", "收入", "开票", "vat", "tax", "invoice"]),

        new(
            Id: "CN-ASBE-SE-ART43",
            Topic: "prepaid_vs_long_term_deferred",
            Citation: "《小企业会计准则》（财会〔2011〕17号）第四十三条及应用指南",
            EffectiveDate: "2013-01-01",
            OriginalText: "长期待摊费用包括已提足折旧的固定资产的改建支出、经营租入固定资产的改建支出、固定资产的大修理支出和其他长期待摊费用（摊销期限在1年以上）。摊销期限在1年以内（含1年）的预付房租等支出属于流动资产，应计入“1123 预付账款”并按受益期分期摊销，不得计入“1801 长期待摊费用”。",
            Keywords: ["房租", "租金", "租赁", "预付", "待摊", "摊销", "长期待摊", "1801", "1123", "rent", "lease", "prepaid", "amortiz"]),

        new(
            Id: "CN-CIT-ART60",
            Topic: "fixed_asset_depreciation_minimum_life",
            Citation: "《中华人民共和国企业所得税法实施条例》第六十条 及 《小企业会计准则》第二十七条至第三十四条",
            EffectiveDate: "2025-01-20",
            OriginalText: "除国务院财政、税务主管部门另有规定外，固定资产计算折旧的最低年限如下：（一）房屋、建筑物，为20年；（二）飞机、火车、轮船、机器、机械和其他生产设备，为10年；（三）与生产经营活动有关的器具、工具、家具等，为5年（60个月）；（四）飞机、火车、轮船以外的运输工具，为4年（48个月）；（五）电子设备，为3年（36个月）。固定资产处置、报废应通过“1606 固定资产清理”核算。",
            Keywords: ["固定资产", "转固", "折旧", "年限", "残值", "电子设备", "电脑", "笔记本", "服务器", "报废", "处置", "asset", "capitalize", "depreciation", "fixed", "dispose"]),

        new(
            Id: "CN-VAT-2019-39-ART6",
            Topic: "domestic_passenger_transport_vat",
            Citation: "《财政部 税务总局 海关总署关于深化增值税改革有关政策的公告》（2019年第39号）第六条",
            EffectiveDate: "2019-04-01",
            OriginalText: "增值税一般纳税人购进国内旅客运输服务，其进项税额允许从销项税额中抵扣：取得增值税电子普通发票的，为发票上注明的税额；取得注明旅客身份信息的航空运输电子客票行程单或铁路车票的，按票面金额的9%计算进项税额；取得公路、水路等其他客票的按3%计算进项税额。",
            Keywords: ["差旅", "机票", "高铁", "火车", "车票", "客票", "旅客运输", "travel", "flight", "train"]),

        new(
            Id: "CN-ASBE-SE-COA-2241",
            Topic: "coa_2241_vs_2211",
            Citation: "《小企业会计准则—会计科目、主要账务处理和财务报表》（财会〔2011〕17号）",
            EffectiveDate: "2013-01-01",
            OriginalText: "“2241 其他应付款”核算小企业除应付票据、应付账款、预收账款、应付职工薪酬、应交税费、应付利息等以外的其他各项应付、暂收的款项（含员工个人垫付待报销款项）；“2211 应付职工薪酬”专用于核算应付给职工的各种薪酬，二者法定名称与核算范围应严格区分。",
            Keywords: ["垫付", "报销", "其他应付款", "2241", "2211", "工资", "薪酬", "advance", "reimburse", "payroll"]),

        // Specialized clauses kept out of default <system-reminder> push to avoid context bloat;
        // retrieved on-demand via query_accounting_regulations (Pull).
        new(
            Id: "CN-ASBE-SE-ART30",
            Topic: "fixed_asset_depreciation_start_stop_timing",
            Citation: "《小企业会计准则》（财会〔2011〕17号）第三十条",
            EffectiveDate: "2013-01-01",
            OriginalText: "小企业应当按月计提折旧，当月增加的固定资产，当月不计提折旧，从下月起计提折旧；当月减少的固定资产，当月仍计提折旧，从下月起不计提折旧。固定资产的折旧方法一经确定，不得随意变更。",
            Keywords: ["折旧", "当月", "下月", "次月", "起提", "停提", "转固", "投入使用", "depreciation", "timing"],
            AutoDiscloseInReminder: false),

        new(
            Id: "CN-ASBE-SE-ART59",
            Topic: "revenue_recognition_and_customer_advances",
            Citation: "《小企业会计准则》（财会〔2011〕17号）第五十九条及应用指南",
            EffectiveDate: "2013-01-01",
            OriginalText: "小企业通常应当在发出商品且收到货款或取得收款权利时，确认销售商品收入；销售商品采用预收款方式的，在发出商品时确认收入。尚未交付商品或完成验收前提前收到的客户定金或预收款，应计入“2203 预收账款”（负债类科目），不得提前确认“5001 主营业务收入”。",
            Keywords: ["预收", "定金", "订金", "收入确认", "交付", "验收", "2203", "5001", "advance", "deposit", "revenue"],
            AutoDiscloseInReminder: false),

        new(
            Id: "CN-ASBE-SE-ART64",
            Topic: "project_wip_cost_and_cogs_matching",
            Citation: "《小企业会计准则》（财会〔2011〕17号）第六十四条及成本配比原则",
            EffectiveDate: "2013-01-01",
            OriginalText: "小企业为履行项目合同发生的直接材料、硬件交付及外包实施成本，归集于“4001 生产成本（项目履约成本）”；在项目交付验收并确认相应“5001 主营业务收入”时，应当按照配比原则将对应的未结转成本结转计入“5401 主营业务成本”。",
            Keywords: ["履约成本", "结转", "主营业务成本", "4001", "5401", "配比", "wip", "cogs"],
            AutoDiscloseInReminder: false),

        new(
            Id: "CN-CIT-ART40",
            Topic: "cit_employee_welfare_deduction_limit",
            Citation: "《中华人民共和国企业所得税法实施条例》第四十条",
            EffectiveDate: "2025-01-20",
            OriginalText: "企业发生的职工福利费支出，不超过工资薪金总额14%的部分，准予扣除。超过14%的部分属于永久性差异，不得在以后纳税年度结转扣除。",
            Keywords: ["职工福利", "福利费", "中秋", "月饼", "过节", "礼盒", "节日", "14%", "welfare", "gift"],
            AutoDiscloseInReminder: false),

        new(
            Id: "CN-CIT-ART44",
            Topic: "cit_advertising_and_promotion_deduction_limit",
            Citation: "《中华人民共和国企业所得税法实施条例》第四十四条",
            EffectiveDate: "2025-01-20",
            OriginalText: "企业发生的符合条件的广告费和业务宣传费支出，除国务院财政、税务主管部门另有规定外，不超过当年销售（营业）收入15%的部分，准予扣除；超过部分，准予在以后纳税年度结转扣除。",
            Keywords: ["广告", "宣传", "推广", "品牌", "广宣", "营销", "15%", "advertising", "promotion"],
            AutoDiscloseInReminder: false)
    ];

    public static IReadOnlyList<AccountingRegulationIndexItem> GetCatalogIndex() =>
        Clauses
            .Select(c => new AccountingRegulationIndexItem(c.Id, c.Topic, c.Citation, c.EffectiveDate))
            .ToArray();

    /// <summary>
    /// Selects the most relevant high-frequency statutory clauses for progressive disclosure in the current turn.
    /// Specialized clauses (AutoDiscloseInReminder = false) are intentionally omitted from automatic push
    /// and remain available via query_accounting_regulations (Pull).
    /// </summary>
    public static IReadOnlyList<AccountingRegulationClause> MatchForProgressiveDisclosure(string? userInput, int maxClauses = 5)
    {
        if (string.IsNullOrWhiteSpace(userInput) || maxClauses <= 0)
        {
            return [];
        }

        return Clauses
            .Where(clause => clause.AutoDiscloseInReminder)
            .Select(clause => new
            {
                Clause = clause,
                Score = clause.Keywords.Count(keyword => userInput.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            })
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Clause.Id, StringComparer.Ordinal)
            .Take(maxClauses)
            .Select(item => item.Clause)
            .ToArray();
    }

    /// <summary>
    /// On-demand search for the query_accounting_regulations tool across all registered statutory clauses.
    /// </summary>
    public static IReadOnlyList<AccountingRegulationClause> Search(string? clauseId, string? query)
    {
        if (!string.IsNullOrWhiteSpace(clauseId))
        {
            var trimmedId = clauseId.Trim();
            return Clauses
                .Where(c => string.Equals(c.Id, trimmedId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return Clauses;
        }

        var trimmedQuery = query.Trim();
        var tokens = trimmedQuery
            .Split([' ', '　', ',', '，', '、', ';', '；', '/', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return Clauses;
        }

        return Clauses
            .Select(clause => new
            {
                Clause = clause,
                Score = tokens.Sum(token =>
                    (clause.Id.Contains(token, StringComparison.OrdinalIgnoreCase) ? 4 : 0) +
                    (clause.Topic.Contains(token, StringComparison.OrdinalIgnoreCase) ? 3 : 0) +
                    (clause.Citation.Contains(token, StringComparison.OrdinalIgnoreCase) ? 3 : 0) +
                    (clause.OriginalText.Contains(token, StringComparison.OrdinalIgnoreCase) ? 2 : 0) +
                    (clause.Keywords.Any(k => k.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                                              token.Contains(k, StringComparison.OrdinalIgnoreCase)) ? 3 : 0))
            })
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Clause.Id, StringComparer.Ordinal)
            .Select(item => item.Clause)
            .ToArray();
    }
}
