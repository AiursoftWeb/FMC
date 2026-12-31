using System.Globalization;
using Aiursoft.AgentKit;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Assets;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.FMC.Services.Reports;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace Aiursoft.FMC.Services.Agents;

public sealed record FinanceAgentUserContext(
    string UserId,
    bool CanViewProjectFinance,
    bool CanManageProjects,
    bool CanCreateVoucherDrafts,
    bool CanManageAssets,
    int? CurrentProjectTagId = null,
    bool CanViewExecutiveDashboard = false);

public interface IFinanceAgentToolCatalog
{
    IReadOnlyList<IAgentTool> BuildTools(FinanceAgentUserContext userContext);
}

public sealed class FinanceAgentToolCatalog(
    TemplateDbContext db,
    ProjectFinanceQueryService financeQuery,
    ProjectManagementService projectManagement,
    VoucherService voucherService,
    AssetRegisterService assetService,
    TrialBalanceService trialBalance,
    ExecutiveReportService executiveReports,
    PeriodClosingService periodClosing) : IFinanceAgentToolCatalog
{
    public static IReadOnlySet<string> ReadOnlyToolNames { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "query_project_portfolio",
        "query_project_summary",
        "query_budget_variance",
        "query_open_balances",
        "query_trial_balance",
        "query_vouchers",
        "list_accounts_and_assets",
        "query_accounting_regulations",
        "query_cash_runway"
    };

    public static IReadOnlySet<string> WriteToolNames { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "create_voucher_draft",
        "update_voucher_draft",
        "delete_voucher_draft",
        "create_project_cogs_carry_forward_draft",
        "create_project_tag",
        "update_project_tag",
        "add_project_budget_line",
        "lock_project_budget_baseline",
        "create_budget_revision_draft",
        "register_asset_draft",
        "deliver_asset_to_project_draft",
        "capitalize_asset_to_fixed_asset_draft",
        "dispose_fixed_asset_draft"
    };

    public static IReadOnlySet<string> KnownToolNames { get; } = new HashSet<string>(
        ReadOnlyToolNames.Concat(WriteToolNames),
        StringComparer.Ordinal);

    public IReadOnlyList<IAgentTool> BuildTools(FinanceAgentUserContext userContext)
    {
        var tools = new List<IAgentTool>();

        if (userContext.CanViewProjectFinance)
        {
            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "query_project_portfolio",
                    "Query project portfolio metrics (contract, budget forecast, actual cost, receivables, overdue, margin, cash net flow) from the posted ledger. Never returns individual payroll details.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "properties": {
                        "mineOnly": { "type": "boolean", "description": "Filter only projects managed by the current user." },
                        "stage": { "type": "string", "enum": ["Lead", "Won", "Completed", "Lost", "Internal"] },
                        "search": { "type": "string", "description": "Optional search keyword on code, name, customer, or contract no." }
                      }
                    }
                    """)),
                async (args, ct) =>
                {
                    var mineOnly = args.Value<bool?>("mineOnly") ?? false;
                    ProjectStage? stage = Enum.TryParse<ProjectStage>(args.Value<string>("stage"), true, out var parsedStage) ? parsedStage : null;
                    var search = args.Value<string>("search");
                    var items = await financeQuery.GetPortfolioAsync(userContext.UserId, mineOnly, stage, search, cancellationToken: ct);
                    var totalInSystem = await db.ProjectTags.CountAsync(p => !p.IsArchived, ct);
                    object? existingHint = null;
                    if (items.Count == 0 && totalInSystem > 0 && !string.IsNullOrWhiteSpace(search))
                    {
                        existingHint = await db.ProjectTags
                            .Where(p => !p.IsArchived)
                            .OrderByDescending(p => p.CreatedAtUtc)
                            .Take(5)
                            .Select(p => new { p.Id, p.Code, p.Name, Stage = p.Stage.ToString() })
                            .ToListAsync(ct);
                    }
                    return JToken.FromObject(new
                    {
                        count = items.Count,
                        totalProjectsInSystem = totalInSystem,
                        caseInsensitiveSearch = true,
                        projects = items,
                        existingProjectsHint = existingHint
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "query_project_summary",
                    "Get full single-project financial dashboard metrics, three-layer budget summary, and alerts from the posted ledger.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["projectTagId"],
                      "properties": {
                        "projectTagId": { "type": "integer", "description": "ProjectTag Id." }
                      }
                    }
                    """)),
                async (args, ct) =>
                {
                    var id = args.Value<int>("projectTagId");
                    var report = await financeQuery.GetProjectDashboardAsync(id, ct);
                    return JToken.FromObject(new
                    {
                        report.ProjectTagId,
                        report.Code,
                        report.Name,
                        Stage = report.Stage.ToString(),
                        report.CustomerName,
                        report.ExternalContractNo,
                        report.ContractAmount,
                        report.SpendingCap,
                        report.BudgetBaseline,
                        report.BudgetRevisionDelta,
                        report.BudgetForecast,
                        report.BudgetAvailable,
                        report.BudgetUtilizationPercent,
                        report.RecognizedRevenue,
                        report.InvoicedTotal,
                        report.OutstandingReceivable,
                        report.OverdueReceivable,
                        report.CashReceived,
                        report.PrepaymentOpen,
                        report.OutstandingPayable,
                        report.CashPaid,
                        report.ActualCost,
                        report.PendingDraftCost,
                        report.GrossMargin,
                        report.GrossMarginPercent,
                        report.CashNetFlow,
                        report.Anomalies
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "query_budget_variance",
                    "Inspect project budget baseline vs forecast revisions vs actual spend, SpendingCap alerts, and procurement unit-price anomalies (>5%).",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["projectTagId"],
                      "properties": {
                        "projectTagId": { "type": "integer" }
                      }
                    }
                    """)),
                async (args, ct) =>
                {
                    var id = args.Value<int>("projectTagId");
                    var variance = await projectManagement.EvaluateBudgetAnomaliesAsync(id, ct);
                    return JToken.FromObject(variance);
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "query_open_balances",
                    "Query open Receivables (1122), Payables (2202), or Supplier Prepayments (1123), including overdue days.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["kind"],
                      "properties": {
                        "kind": { "type": "string", "enum": ["Receivables1122", "Payables2202", "Prepayments1123"] },
                        "projectTagId": { "type": "integer" },
                        "overdueOnly": { "type": "boolean" }
                      }
                    }
                    """)),
                async (args, ct) =>
                {
                    if (!Enum.TryParse<OpenBalanceKind>(args.Value<string>("kind"), true, out var kind))
                    {
                        return JToken.FromObject(new { error = "Invalid kind. Use Receivables1122, Payables2202, or Prepayments1123." });
                    }
                    var projectTagId = args.Value<int?>("projectTagId");
                    var overdueOnly = args.Value<bool?>("overdueOnly") ?? false;
                    var items = await financeQuery.GetOpenBalancesAsync(kind, projectTagId, overdueOnly, ct);
                    return JToken.FromObject(new
                    {
                        kind = kind.ToString(),
                        count = items.Count,
                        totalOutstanding = items.Sum(x => x.OutstandingAmount),
                        items
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "query_trial_balance",
                    "Query deterministic statutory trial balance (opening, period debit/credit, ending, balance verification) for a YYYY-MM period.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["period"],
                      "properties": {
                        "period": { "type": "string", "description": "Accounting period in YYYY-MM format." }
                      }
                    }
                    """)),
                async (args, ct) =>
                {
                    var period = args.Value<string>("period") ?? ChinaCalendar.CurrentPeriod();
                    var tb = await trialBalance.GetTrialBalanceAsync(period, ct);
                    return JToken.FromObject(tb);
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "query_vouchers",
                    "Query non-payroll accounting vouchers (including pending Draft vouchers awaiting accountant posting, Posted vouchers, or Reversed vouchers), or inspect a single voucher's full double-entry lines and attachments by voucherId. Strictly excludes confidential payroll vouchers and 2211* entries.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "properties": {
                        "voucherId": { "type": "integer", "description": "Optional exact voucher ID to inspect full details, entries, and attachments." },
                        "status": { "type": "string", "enum": ["Draft", "Posted", "Reversed"], "description": "Optional status filter when listing vouchers (e.g. 'Draft' for pending unposted drafts)." },
                        "period": { "type": "string", "description": "Optional accounting period in YYYY-MM format." },
                        "projectTagId": { "type": "integer", "description": "Optional ProjectTag Id filter." },
                        "take": { "type": "integer", "description": "Maximum vouchers to return in list mode (default 30, max 100)." }
                      }
                    }
                    """)),
                async (args, ct) =>
                {
                    var voucherId = args.Value<int?>("voucherId");
                    if (voucherId.HasValue)
                    {
                        var single = await voucherService.GetVoucherByIdAsync(voucherId.Value, ct);
                        if (single is null || VoucherService.IsConfidentialPayrollVoucher(single))
                        {
                            return JToken.FromObject(new { errorCode = "VoucherNotFound", error = "Voucher not found." });
                        }

                        return JToken.FromObject(new { voucher = BuildVoucherDetailPayload(single) });
                    }

                    VoucherStatus? status = null;
                    var rawStatus = args.Value<string>("status");
                    if (!string.IsNullOrWhiteSpace(rawStatus))
                    {
                        if (!Enum.TryParse<VoucherStatus>(rawStatus, true, out var parsedStatus))
                        {
                            return JToken.FromObject(new { errorCode = "InvalidStatus", error = "Invalid status. Use Draft, Posted, or Reversed." });
                        }
                        status = parsedStatus;
                    }

                    var period = CleanOptionalText(args.Value<string>("period"));
                    var projectTagId = args.Value<int?>("projectTagId");
                    var take = Math.Clamp(args.Value<int?>("take") ?? 30, 1, 100);
                    var list = await voucherService.ListVouchersAsync(
                        status: status,
                        period: period,
                        projectTagId: projectTagId,
                        includeConfidentialPayroll: false,
                        take: take,
                        cancellationToken: ct);

                    return JToken.FromObject(new
                    {
                        count = list.Count,
                        filter = new
                        {
                            status = status?.ToString(),
                            period,
                            projectTagId
                        },
                        vouchers = list.Select(BuildVoucherDetailPayload).ToArray()
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "list_accounts_and_assets",
                    "List enabled statutory chart-of-accounts entries and hardware/fixed-asset cards.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "properties": {
                        "projectTagId": { "type": "integer" }
                      }
                    }
                    """)),
                async (args, ct) =>
                {
                    var projectTagId = args.Value<int?>("projectTagId");
                    var accounts = await db.Accounts
                        .Where(a => a.IsEnabled)
                        .OrderBy(a => a.Code)
                        .Select(a => new { a.Id, a.Code, a.Name, Category = a.Category.ToString(), NormalBalance = a.NormalBalance.ToString() })
                        .ToListAsync(ct);
                    var assets = await assetService.ListAssetsAsync(state: null, projectTagId: projectTagId, cancellationToken: ct);
                    return JToken.FromObject(new
                    {
                        accounts,
                        assets = assets.Select(a => new
                        {
                            a.Id,
                            a.Name,
                            a.SpecOrSerial,
                            a.Quantity,
                            a.UnitCost,
                            State = a.State.ToString(),
                            a.ProjectTagId,
                            a.AccumulatedDepreciation
                        })
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "query_accounting_regulations",
                    "Look up authoritative, fixed-version Chinese Accounting Standards for Small Enterprises and PRC tax regulation clauses (original statutory texts and citations). Supports lookup by exact clauseId, keyword query, or listIndex=true to browse all available topics (such as depreciation timing, revenue recognition & customer advances, WIP-to-COGS matching, employee welfare, advertising & promotion, VAT, prepaid rent, and entertainment rules).",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "properties": {
                        "clauseId": { "type": "string", "description": "Optional exact clause ID (e.g. CN-ASBE-SE-ART30, CN-CIT-ART40, CN-CIT-ART44, CN-ASBE-SE-ART59)." },
                        "query": { "type": "string", "description": "Optional keyword or topic query (e.g. 折旧 当月, 预收账款 定金, 职工福利, 广告 宣传, 结转 成本)." },
                        "listIndex": { "type": "boolean", "description": "When true, returns the compact index of all registered regulation topics without full clause bodies." }
                      }
                    }
                    """)),
                (args, _) =>
                {
                    var listIndex = args.Value<bool?>("listIndex") ?? false;
                    if (listIndex)
                    {
                        var index = ChinaAccountingRegulationRegistry.GetCatalogIndex();
                        return Task.FromResult(JToken.FromObject(new
                        {
                            registryVersion = ChinaAccountingRegulationRegistry.RegistryVersion,
                            totalClauses = index.Count,
                            availableIndex = index
                        }));
                    }

                    var clauseId = args.Value<string>("clauseId");
                    var queryText = args.Value<string>("query");
                    var matched = ChinaAccountingRegulationRegistry.Search(clauseId, queryText);
                    if (matched.Count == 0)
                    {
                        return Task.FromResult(JToken.FromObject(new
                        {
                            registryVersion = ChinaAccountingRegulationRegistry.RegistryVersion,
                            count = 0,
                            clauses = Array.Empty<object>(),
                            hint = "No direct match found. Review availableIndex below and re-query by clauseId or topic keyword.",
                            availableIndex = ChinaAccountingRegulationRegistry.GetCatalogIndex()
                        }));
                    }

                    return Task.FromResult(JToken.FromObject(new
                    {
                        registryVersion = ChinaAccountingRegulationRegistry.RegistryVersion,
                        count = matched.Count,
                        clauses = matched.Select(c => new
                        {
                            c.Id,
                            c.Topic,
                            c.Citation,
                            c.EffectiveDate,
                            c.OriginalText
                        })
                    }));
                }));
        }

        if (userContext.CanViewExecutiveDashboard)
        {
            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "query_cash_runway",
                    "Query executive cash runway metrics (available 1001+1002 cash, trailing 3-month average net burn, runway months, company net profit vs project contributions vs unallocated overhead, and 30-day AR maturity schedule).",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "properties": {
                        "period": { "type": "string", "description": "Optional YYYY-MM period (defaults to current China Standard Time month)." }
                      }
                    }
                    """)),
                async (args, ct) =>
                {
                    var period = args.Value<string>("period");
                    var report = await executiveReports.GetExecutiveDashboardAsync(period, ct);
                    return JToken.FromObject(report);
                }));
        }

        // Draft-Only write boundary: ALL database-mutating tools MUST declare requiresApproval: true
        // so AgentKit pauses at a checkpoint until the signed-in user explicitly approves execution.
        // NEVER registers Post, Reverse, ClosePeriod, or Payroll tools.
        if (userContext.CanCreateVoucherDrafts)
        {
            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "create_voucher_draft",
                    "Create a DRAFT double-entry voucher using a standard template (always SourceType=AiDraft, Status=Draft; NEVER posts to the ledger). Requires explicit user approval before writing to the database. Returns voucher WordNo, Id, persisted double-entry lines (entries), and any duplicate invoice warnings.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["template", "voucherDate", "amount", "summary"],
                      "properties": {
                        "template": {
                          "type": "string",
                          "description": "Accounting voucher template. Choose strictly by transaction economics: ProjectRevenueRecognition (recognize revenue: Dr 1122 AR / Cr 5001 Revenue [+ 2221/222102 VAT]); CustomerCollection (receive customer cash: Dr 1002 Bank / Cr 1122 AR); PreSalesReimbursement (record incurred business/sales/admin/travel/entertainment expense reimbursement — use paidByEmployeeAdvance=true when paid personally by an employee: Dr Expense e.g. 5601/560101/5602 / Cr 2241 Other Payables or 1002 Bank); PrepaidRentUpfront (prepay office rent: Dr 1123 <=1yr or 1801 >1yr / Cr 1002 Bank); PrepaidRentAmortization (monthly rent amortization: Dr 5602 / Cr 1123 or 1801); HardwarePurchaseToInventory (purchase hardware into stock: Dr 1405 [+ 222101 VAT if deductible] / Cr 1002 Bank); SupplierPrepayment (prepay supplier: Dr 1123 / Cr 1002); SupplierInvoiceOffset (book supplier invoice & offset prepayment: Dr 4001 or 1405 [+ 222101] / Cr 1123 + 2202); SupplierFinalPayment (pay open supplier payable: Dr 2202 / Cr 1002); EmployeeReimbursementSettlement (ONLY when the company later pays bank cash to settle an ALREADY-BOOKED 2241 employee payable: Dr 2241 Other Payables / Cr 1002 Bank — NEVER use this to record a new expense or employee advance).",
                          "enum": [
                            "ProjectRevenueRecognition",
                            "CustomerCollection",
                            "PreSalesReimbursement",
                            "PrepaidRentUpfront",
                            "PrepaidRentAmortization",
                            "HardwarePurchaseToInventory",
                            "SupplierPrepayment",
                            "SupplierInvoiceOffset",
                            "SupplierFinalPayment",
                            "EmployeeReimbursementSettlement"
                          ]
                        },
                        "voucherDate": { "type": "string", "description": "YYYY-MM-DD" },
                        "amount": { "type": "number", "description": "Positive monetary amount in CNY. When taxAmount > 0 (VAT split), pass the net-of-VAT amount so gross total = amount + taxAmount; when taxAmount is 0 or omitted, pass the full gross amount." },
                        "summary": { "type": "string" },
                        "projectTagId": { "type": "integer" },
                        "counterparty": { "type": "string", "description": "Actual external merchant/vendor/customer on the invoice (e.g. restaurant name). Omit if unknown; NEVER pass placeholder text." },
                        "employeeReimbursementPayee": { "type": "string", "description": "Optional employee name owed reimbursement when paidByEmployeeAdvance=true or template=EmployeeReimbursementSettlement (defaults to current signed-in user)." },
                        "dueDate": { "type": "string", "description": "Optional YYYY-MM-DD" },
                        "invoiceNo": { "type": "string" },
                        "taxAmount": { "type": "number", "description": "Optional VAT amount in CNY when splitting VAT (gross total = amount + taxAmount). Leave 0/omitted when VAT is not deductible or not split." },
                        "prepaymentOffsetAmount": { "type": "number" },
                        "paidByEmployeeAdvance": { "type": "boolean", "description": "For PreSalesReimbursement: true when an employee paid personally and should be credited in 2241 Other Payables; false when paid directly from 1002 Bank." },
                        "chargeToInventory": { "type": "boolean" },
                        "isLongTermOverOneYear": { "type": "boolean", "description": "For prepaid rent: true only when amortization term exceeds 1 year (1801); false uses 1123." },
                        "isInputVatDeductible": { "type": "boolean", "description": "True ONLY for General Taxpayer holding a legally deductible VAT special invoice (never true for catering, hospitality, welfare, or Small-Scale Taxpayers)." },
                        "expenseAccountCode": { "type": "string", "description": "For PreSalesReimbursement only: Expense/Cost account code, e.g. 560101 (Sales Entertainment) or 560201 (Admin Entertainment) for business meals, 5601 for general sales expenses, 5602 for admin expenses." },
                        "attachmentStoragePath": { "type": "string", "description": "Optional Vault staged path returned when the user uploaded an invoice/receipt in chat. Omit if no file was uploaded." },
                        "attachmentFileName": { "type": "string", "description": "Original filename of the uploaded attachment. Omit if no file was uploaded." },
                        "attachmentKind": { "type": "string", "enum": ["Invoice", "BankSlip", "Contract", "Receipt", "Other"], "description": "Only provide when attachmentStoragePath is set." }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    if (!Enum.TryParse<VoucherTemplateKind>(args.Value<string>("template"), true, out var template))
                    {
                        return JToken.FromObject(new { errorCode = "UnsupportedTemplate", error = "Unsupported template name." });
                    }

                    var paidByEmployeeAdvance = args.Value<bool?>("paidByEmployeeAdvance") ?? false;
                    var isInputVatDeductible = args.Value<bool?>("isInputVatDeductible") ?? false;
                    var expenseAccountCode = CleanOptionalText(args.Value<string>("expenseAccountCode"));

                    // Fail-closed guard against silently booking Dr 2241 / Cr 1002 when caller intended an expense reimbursement draft.
                    if (template == VoucherTemplateKind.EmployeeReimbursementSettlement &&
                        (expenseAccountCode is not null || paidByEmployeeAdvance || isInputVatDeductible))
                    {
                        return JToken.FromObject(new
                        {
                            errorCode = "TemplateParameterMismatch",
                            error = "EmployeeReimbursementSettlement ONLY settles an already-booked 2241 payable via bank payment (Dr 2241 / Cr 1002) and cannot take expenseAccountCode, paidByEmployeeAdvance=true, or isInputVatDeductible=true. To record an incurred expense paid personally by an employee (Dr Expense / Cr 2241 Other Payables), use template='PreSalesReimbursement' with paidByEmployeeAdvance=true."
                        });
                    }

                    if (!DateOnly.TryParse(args.Value<string>("voucherDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var voucherDate))
                    {
                        return JToken.FromObject(new { errorCode = "InvalidVoucherDate", error = "Invalid voucherDate. Expected YYYY-MM-DD." });
                    }

                    DateOnly? dueDate = DateOnly.TryParse(args.Value<string>("dueDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDue) ? parsedDue : null;
                    var request = new VoucherTemplateRequest(
                        Template: template,
                        VoucherDate: voucherDate,
                        Amount: args.Value<decimal>("amount"),
                        Summary: args.Value<string>("summary") ?? string.Empty,
                        ProjectTagId: args.Value<int?>("projectTagId"),
                        Counterparty: CleanOptionalText(args.Value<string>("counterparty")),
                        DueDate: dueDate,
                        InvoiceNo: CleanOptionalText(args.Value<string>("invoiceNo")),
                        TaxAmount: args.Value<decimal?>("taxAmount") ?? 0m,
                        PrepaymentOffsetAmount: args.Value<decimal?>("prepaymentOffsetAmount") ?? 0m,
                        PaidByEmployeeAdvance: paidByEmployeeAdvance,
                        ChargeToInventory: args.Value<bool?>("chargeToInventory") ?? false,
                        IsLongTermOverOneYear: args.Value<bool?>("isLongTermOverOneYear") ?? false,
                        IsInputVatDeductible: isInputVatDeductible,
                        ExpenseAccountCode: expenseAccountCode,
                        EmployeeReimbursementPayee: CleanOptionalText(args.Value<string>("employeeReimbursementPayee")),
                        SourceType: VoucherSourceType.AiDraft);

                    var result = await voucherService.CreateFromTemplateAsync(request, userContext.UserId, ct);
                    var allWarnings = result.Warnings.ToList();
                    string? attachedFileName = null;

                    var stagedPath = CleanOptionalText(args.Value<string>("attachmentStoragePath"));
                    if (stagedPath is not null)
                    {
                        var fileName = CleanOptionalText(args.Value<string>("attachmentFileName")) ?? Path.GetFileName(stagedPath);
                        var kind = Enum.TryParse<AttachmentKind>(args.Value<string>("attachmentKind"), true, out var parsedKind)
                            ? parsedKind
                            : AttachmentKind.Invoice;
                        var (att, attWarnings) = await voucherService.AttachStagedUserFileToDraftAsync(
                            result.Voucher.Id,
                            userContext.UserId,
                            stagedPath,
                            fileName,
                            kind,
                            ct);
                        attachedFileName = att.FileName;
                        allWarnings.AddRange(attWarnings);
                    }

                    var persistedEntries = await LoadVoucherEntriesPayloadAsync(result.Voucher.Id, ct);
                    return JToken.FromObject(new
                    {
                        approvedAndSaved = true,
                        voucherId = result.Voucher.Id,
                        wordNo = result.Voucher.WordNo,
                        status = result.Voucher.Status.ToString(),
                        sourceType = result.Voucher.SourceType.ToString(),
                        detailUrl = $"/Vouchers/Details/{result.Voucher.Id}",
                        entries = persistedEntries,
                        attachedFileName,
                        warnings = allWarnings,
                        nextStep = "Draft voucher is already approved and saved in the database. It now awaits accountant review and posting."
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "update_voucher_draft",
                    "Update an existing unposted DRAFT accounting voucher's date, summary, balanced double-entry lines, or attach an uploaded invoice/receipt. Cannot modify Posted/Reversed vouchers, system-generated Depreciation drafts, or confidential payroll vouchers (2211*). Requires explicit user approval before writing to the database.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["voucherId"],
                      "properties": {
                        "voucherId": { "type": "integer", "description": "Existing Draft voucher ID (obtain via query_vouchers first)." },
                        "voucherDate": { "type": "string", "description": "Optional updated voucher date in YYYY-MM-DD format (omit to keep current date)." },
                        "summary": { "type": "string", "description": "Optional updated voucher summary (omit to keep current summary)." },
                        "entries": {
                          "type": "array",
                          "description": "Optional full replacement list of balanced double-entry lines (at least 2 lines; total Debit must equal total Credit; omit to keep existing lines unchanged).",
                          "items": {
                            "type": "object",
                            "required": ["direction", "amount"],
                            "properties": {
                              "accountCode": { "type": "string", "description": "Statutory account code (e.g. '560101', '2241', '1002'). Preferred over accountId." },
                              "accountId": { "type": "integer", "description": "Account Id if accountCode is not provided." },
                              "direction": { "type": "string", "enum": ["Debit", "Credit"] },
                              "amount": { "type": "number", "description": "Strictly positive amount in CNY." },
                              "projectTagId": { "type": "integer" },
                              "counterparty": { "type": "string" },
                              "dueDate": { "type": "string", "description": "Optional YYYY-MM-DD" },
                              "invoiceNo": { "type": "string" },
                              "memo": { "type": "string" }
                            }
                          }
                        },
                        "attachmentStoragePath": { "type": "string", "description": "Optional Vault staged path returned when the user uploaded an invoice/receipt in chat." },
                        "attachmentFileName": { "type": "string", "description": "Original filename of the uploaded attachment." },
                        "attachmentKind": { "type": "string", "enum": ["Invoice", "BankSlip", "Contract", "Receipt", "Other"] }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    var voucherId = args.Value<int>("voucherId");
                    var existing = await voucherService.GetVoucherByIdAsync(voucherId, ct);
                    if (existing is null || VoucherService.IsConfidentialPayrollVoucher(existing))
                    {
                        return JToken.FromObject(new { errorCode = "VoucherNotFound", error = "Voucher not found." });
                    }

                    if (existing.Status != VoucherStatus.Draft)
                    {
                        return JToken.FromObject(new
                        {
                            errorCode = "PostedVoucherImmutable",
                            error = "Posted or reversed vouchers are immutable. Ask an accountant to create a reversing voucher instead."
                        });
                    }

                    if (existing.SourceType == VoucherSourceType.Depreciation)
                    {
                        return JToken.FromObject(new
                        {
                            errorCode = "DepreciationDraftImmutable",
                            error = "System-generated depreciation draft vouchers cannot be manually edited. Delete the draft or update the asset register instead."
                        });
                    }

                    var voucherDate = existing.VoucherDate;
                    var rawDate = args.Value<string>("voucherDate");
                    if (!string.IsNullOrWhiteSpace(rawDate))
                    {
                        if (!DateOnly.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out voucherDate))
                        {
                            return JToken.FromObject(new { errorCode = "InvalidVoucherDate", error = "Invalid voucherDate. Expected YYYY-MM-DD." });
                        }
                    }

                    var summary = args["summary"] is not null
                        ? (args.Value<string>("summary") ?? string.Empty).Trim()
                        : existing.Summary;
                    if (string.IsNullOrWhiteSpace(summary))
                    {
                        return JToken.FromObject(new { errorCode = "SummaryRequired", error = "Voucher summary cannot be empty." });
                    }

                    List<VoucherEntryDraftInput> entryInputs;
                    if (args["entries"] is JArray rawEntries)
                    {
                        if (rawEntries.Count < 2)
                        {
                            return JToken.FromObject(new
                            {
                                errorCode = "InsufficientEntries",
                                error = "A double-entry voucher must contain at least 2 entry lines."
                            });
                        }

                        var enabledAccounts = await db.Accounts
                            .AsNoTracking()
                            .Where(a => a.IsEnabled)
                            .ToListAsync(ct);
                        var accountByCode = enabledAccounts.ToDictionary(a => a.Code, StringComparer.OrdinalIgnoreCase);
                        var accountById = enabledAccounts.ToDictionary(a => a.Id);

                        entryInputs = new List<VoucherEntryDraftInput>(rawEntries.Count);
                        decimal totalDebit = 0m;
                        decimal totalCredit = 0m;

                        foreach (var item in rawEntries)
                        {
                            if (item is not JObject lineObj)
                            {
                                return JToken.FromObject(new { errorCode = "InvalidEntryFormat", error = "Each entry in 'entries' must be a JSON object." });
                            }

                            Account? account = null;
                            var code = CleanOptionalText(lineObj.Value<string>("accountCode"));
                            var accId = lineObj.Value<int?>("accountId");
                            if (code is not null)
                            {
                                accountByCode.TryGetValue(code, out account);
                            }
                            else if (accId.HasValue)
                            {
                                accountById.TryGetValue(accId.Value, out account);
                            }

                            if (account is null)
                            {
                                return JToken.FromObject(new
                                {
                                    errorCode = "InvalidAccount",
                                    error = $"Enabled account not found for accountCode='{code}' / accountId='{accId}'. Call list_accounts_and_assets to verify valid codes."
                                });
                            }

                            if (StandardAccountCodes.IsPayrollPayable(account.Code))
                            {
                                return JToken.FromObject(new
                                {
                                    errorCode = "ConfidentialPayrollForbidden",
                                    error = "Draft vouchers touching confidential 2211 payroll payable accounts cannot be edited via the AI assistant."
                                });
                            }

                            if (!Enum.TryParse<EntryDirection>(lineObj.Value<string>("direction"), true, out var direction))
                            {
                                return JToken.FromObject(new { errorCode = "InvalidDirection", error = "Entry direction must be 'Debit' or 'Credit'." });
                            }

                            var amount = decimal.Round(lineObj.Value<decimal?>("amount") ?? 0m, 2, MidpointRounding.AwayFromZero);
                            if (amount <= 0m)
                            {
                                return JToken.FromObject(new { errorCode = "NonPositiveEntryAmount", error = "Every entry amount must be strictly greater than zero." });
                            }

                            if (direction == EntryDirection.Debit)
                            {
                                totalDebit += amount;
                            }
                            else
                            {
                                totalCredit += amount;
                            }

                            DateOnly? dueDate = null;
                            var rawDue = lineObj.Value<string>("dueDate");
                            if (!string.IsNullOrWhiteSpace(rawDue))
                            {
                                if (!DateOnly.TryParse(rawDue, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDue))
                                {
                                    return JToken.FromObject(new { errorCode = "InvalidDueDate", error = $"Invalid dueDate '{rawDue}'. Expected YYYY-MM-DD." });
                                }
                                dueDate = parsedDue;
                            }

                            entryInputs.Add(new VoucherEntryDraftInput(
                                AccountId: account.Id,
                                Direction: direction,
                                Amount: amount,
                                ProjectTagId: lineObj.Value<int?>("projectTagId"),
                                Counterparty: CleanOptionalText(lineObj.Value<string>("counterparty")),
                                DueDate: dueDate,
                                InvoiceNo: CleanOptionalText(lineObj.Value<string>("invoiceNo")),
                                Memo: CleanOptionalText(lineObj.Value<string>("memo"))));
                        }

                        if (totalDebit != totalCredit || totalDebit <= 0m)
                        {
                            return JToken.FromObject(new
                            {
                                errorCode = "UnbalancedVoucher",
                                error = $"Updated entries must be balanced: total Debit ({totalDebit:0.00}) does not equal total Credit ({totalCredit:0.00})."
                            });
                        }
                    }
                    else
                    {
                        entryInputs = existing.Entries
                            .OrderBy(e => e.LineNo)
                            .Select(e => new VoucherEntryDraftInput(
                                e.AccountId,
                                e.Direction,
                                e.Amount,
                                e.ProjectTagId,
                                e.Counterparty,
                                e.DueDate,
                                e.InvoiceNo,
                                e.Memo))
                            .ToList();
                    }

                    var result = await voucherService.UpdateDraftAsync(
                        voucherId,
                        new UpdateVoucherDraftRequest(voucherDate, summary, entryInputs),
                        ct);

                    // Record the latest editor as the draft maker so Maker-Checker separation stays intact
                    if (!string.Equals(result.Voucher.CreatedByUserId, userContext.UserId, StringComparison.Ordinal))
                    {
                        var trackedVoucher = await db.Vouchers.FirstOrDefaultAsync(v => v.Id == voucherId, ct);
                        if (trackedVoucher is not null)
                        {
                            trackedVoucher.CreatedByUserId = userContext.UserId;
                            await db.SaveChangesAsync(ct);
                        }
                    }

                    var allWarnings = result.Warnings.ToList();
                    string? attachedFileName = null;
                    var stagedPath = CleanOptionalText(args.Value<string>("attachmentStoragePath"));
                    if (stagedPath is not null)
                    {
                        var fileName = CleanOptionalText(args.Value<string>("attachmentFileName")) ?? Path.GetFileName(stagedPath);
                        var kind = Enum.TryParse<AttachmentKind>(args.Value<string>("attachmentKind"), true, out var parsedKind)
                            ? parsedKind
                            : AttachmentKind.Invoice;
                        var (att, attWarnings) = await voucherService.AttachStagedUserFileToDraftAsync(
                            result.Voucher.Id,
                            userContext.UserId,
                            stagedPath,
                            fileName,
                            kind,
                            ct);
                        attachedFileName = att.FileName;
                        allWarnings.AddRange(attWarnings);
                    }

                    var persistedEntries = await LoadVoucherEntriesPayloadAsync(result.Voucher.Id, ct);
                    return JToken.FromObject(new
                    {
                        approvedAndSaved = true,
                        voucherId = result.Voucher.Id,
                        wordNo = result.Voucher.WordNo,
                        voucherDate = result.Voucher.VoucherDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        summary = result.Voucher.Summary,
                        status = result.Voucher.Status.ToString(),
                        sourceType = result.Voucher.SourceType.ToString(),
                        detailUrl = $"/Vouchers/Details/{result.Voucher.Id}",
                        editUrl = $"/Vouchers/Edit/{result.Voucher.Id}",
                        entries = persistedEntries,
                        attachedFileName,
                        warnings = allWarnings,
                        nextStep = "Draft voucher update is already approved and saved in the database. It still awaits accountant review and posting."
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "delete_voucher_draft",
                    "Permanently delete an unposted DRAFT accounting voucher (cannot delete Posted/Reversed vouchers, closed-period drafts, purchase vouchers referenced by asset cards, or confidential payroll vouchers). Requires explicit user approval before deleting from the database.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["voucherId"],
                      "properties": {
                        "voucherId": { "type": "integer", "description": "Existing Draft voucher ID to delete (verify via query_vouchers first)." }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    var voucherId = args.Value<int>("voucherId");
                    var existing = await voucherService.GetVoucherByIdAsync(voucherId, ct);
                    if (existing is null || VoucherService.IsConfidentialPayrollVoucher(existing))
                    {
                        return JToken.FromObject(new { errorCode = "VoucherNotFound", error = "Voucher not found." });
                    }

                    var wordNo = existing.WordNo;
                    var summary = existing.Summary;
                    await voucherService.DeleteDraftAsync(voucherId, ct);
                    return JToken.FromObject(new
                    {
                        approvedAndSaved = true,
                        deleted = true,
                        voucherId,
                        wordNo,
                        summary,
                        nextStep = "Draft voucher has been permanently deleted from the review queue."
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "create_project_cogs_carry_forward_draft",
                    "Generate a DRAFT voucher carrying forward a project's remaining 4001 WIP balance into statutory 5401 COGS. Requires explicit user approval and awaits accountant posting.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["projectTagId"],
                      "properties": {
                        "projectTagId": { "type": "integer" },
                        "voucherDate": { "type": "string", "description": "Optional YYYY-MM-DD (defaults to today in CST)." }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    var date = DateOnly.TryParse(args.Value<string>("voucherDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                        ? parsed
                        : ChinaCalendar.Today();
                    var draft = await periodClosing.GenerateProjectCogsCarryForwardDraftAsync(
                        args.Value<int>("projectTagId"),
                        date,
                        userContext.UserId,
                        ct,
                        sourceType: VoucherSourceType.AiDraft);
                    if (draft is null)
                    {
                        return JToken.FromObject(new { created = false, message = "No remaining 4001 WIP balance to carry forward." });
                    }
                    var entries = await LoadVoucherEntriesPayloadAsync(draft.Id, ct);
                    return JToken.FromObject(new
                    {
                        approvedAndSaved = true,
                        created = true,
                        voucherId = draft.Id,
                        wordNo = draft.WordNo,
                        status = draft.Status.ToString(),
                        sourceType = draft.SourceType.ToString(),
                        detailUrl = $"/Vouchers/Details/{draft.Id}",
                        entries,
                        nextStep = "COGS carry-forward draft is already approved and saved in the database. It now awaits accountant review and posting."
                    });
                }));
        }

        if (userContext.CanManageProjects)
        {
            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "create_project_tag",
                    "Create a new ProjectTag card (Lead/Won/Completed/Lost/Internal) with optional code (auto-generated as PRJ-YYYY-0001 if omitted), customer, external contract no., contract amount, and soft SpendingCap. Defaults ManagerUserId to the current user. Requires explicit user approval.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["name"],
                      "properties": {
                        "code": { "type": "string", "description": "Optional unique project code; leave empty to auto-generate PRJ-YYYY-0001." },
                        "name": { "type": "string" },
                        "stage": { "type": "string", "enum": ["Lead", "Won", "Completed", "Lost", "Internal"] },
                        "colorHex": { "type": "string", "description": "Optional hex color like #2563eb" },
                        "customerName": { "type": "string" },
                        "externalContractNo": { "type": "string" },
                        "contractAmount": { "type": "number" },
                        "spendingCap": { "type": "number", "description": "Soft alert threshold in CNY; never blocks legitimate expense recording." }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    var stage = Enum.TryParse<ProjectStage>(args.Value<string>("stage"), true, out var parsedStage)
                        ? parsedStage
                        : ProjectStage.Lead;
                    var created = await projectManagement.CreateProjectAsync(
                        new UpsertProjectTagRequest(
                            Code: args.Value<string>("code"),
                            Name: args.Value<string>("name") ?? string.Empty,
                            ColorHex: args.Value<string>("colorHex"),
                            Stage: stage,
                            CustomerName: args.Value<string>("customerName"),
                            ExternalContractNo: args.Value<string>("externalContractNo"),
                            ManagerUserId: userContext.UserId,
                            ContractAmount: args.Value<decimal?>("contractAmount"),
                            SpendingCap: args.Value<decimal?>("spendingCap")),
                        ct);
                    return JToken.FromObject(new
                    {
                        approvedAndSaved = true,
                        projectTagId = created.Id,
                        created.Code,
                        created.Name,
                        Stage = created.Stage.ToString(),
                        created.ContractAmount,
                        created.SpendingCap,
                        dashboardUrl = $"/Projects/Dashboard/{created.Id}"
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "update_project_tag",
                    "Update an existing ProjectTag's stage (e.g. Lead -> Won -> Completed), customer, external contract no., contract amount, or soft SpendingCap. Requires explicit user approval.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["projectTagId"],
                      "properties": {
                        "projectTagId": { "type": "integer" },
                        "code": { "type": "string" },
                        "name": { "type": "string" },
                        "stage": { "type": "string", "enum": ["Lead", "Won", "Completed", "Lost", "Internal"] },
                        "colorHex": { "type": "string" },
                        "customerName": { "type": "string" },
                        "externalContractNo": { "type": "string" },
                        "contractAmount": { "type": "number" },
                        "spendingCap": { "type": "number" }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    var id = args.Value<int>("projectTagId");
                    var existing = await db.ProjectTags.FirstOrDefaultAsync(p => p.Id == id, ct);
                    if (existing is null)
                    {
                        return JToken.FromObject(new { errorCode = "ProjectNotFound", error = "Project tag not found." });
                    }

                    var stage = Enum.TryParse<ProjectStage>(args.Value<string>("stage"), true, out var parsedStage)
                        ? parsedStage
                        : existing.Stage;
                    var updated = await projectManagement.UpdateProjectAsync(
                        id,
                        new UpsertProjectTagRequest(
                            Code: args.Value<string>("code") ?? existing.Code,
                            Name: args.Value<string>("name") ?? existing.Name,
                            ColorHex: args.Value<string>("colorHex") ?? existing.ColorHex,
                            Stage: stage,
                            CustomerName: args["customerName"] is not null ? args.Value<string>("customerName") : existing.CustomerName,
                            ExternalContractNo: args["externalContractNo"] is not null ? args.Value<string>("externalContractNo") : existing.ExternalContractNo,
                            ManagerUserId: existing.ManagerUserId,
                            ContractAmount: args["contractAmount"] is not null ? args.Value<decimal?>("contractAmount") : existing.ContractAmount,
                            SpendingCap: args["spendingCap"] is not null ? args.Value<decimal?>("spendingCap") : existing.SpendingCap),
                        ct);
                    return JToken.FromObject(new
                    {
                        approvedAndSaved = true,
                        projectTagId = updated.Id,
                        updated.Code,
                        updated.Name,
                        Stage = updated.Stage.ToString(),
                        updated.ContractAmount,
                        updated.SpendingCap,
                        dashboardUrl = $"/Projects/Dashboard/{updated.Id}"
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "add_project_budget_line",
                    "Add an initial baseline ProjectBudgetLine (Hardware/Labor/Travel/Outsource/Other) to a project. Requires explicit user approval.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["projectTagId", "category", "itemName", "plannedQuantity", "plannedUnitPrice"],
                      "properties": {
                        "projectTagId": { "type": "integer" },
                        "category": { "type": "string", "enum": ["Hardware", "Labor", "Travel", "Outsource", "Other"] },
                        "itemName": { "type": "string" },
                        "plannedQuantity": { "type": "number" },
                        "plannedUnitPrice": { "type": "number" }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    if (!Enum.TryParse<BudgetCategory>(args.Value<string>("category"), true, out var category))
                    {
                        return JToken.FromObject(new { error = "Invalid category. Use Hardware, Labor, Travel, Outsource, or Other." });
                    }

                    var line = await projectManagement.AddBudgetLineAsync(
                        new CreateBudgetLineRequest(
                            args.Value<int>("projectTagId"),
                            category,
                            args.Value<string>("itemName") ?? string.Empty,
                            args.Value<decimal>("plannedQuantity"),
                            args.Value<decimal>("plannedUnitPrice")),
                        ct);
                    return JToken.FromObject(new
                    {
                        approvedAndSaved = true,
                        budgetLineId = line.Id,
                        line.ProjectTagId,
                        Category = line.Category.ToString(),
                        line.ItemName,
                        line.PlannedQuantity,
                        line.PlannedUnitPrice,
                        line.PlannedAmount
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "lock_project_budget_baseline",
                    "Permanently lock all currently unlocked baseline budget lines of a project (once locked, baseline numbers become immutable and future changes must be appended via create_budget_revision_draft). Requires explicit user approval.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["projectTagId"],
                      "properties": {
                        "projectTagId": { "type": "integer" }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    var projectId = args.Value<int>("projectTagId");
                    var lockedCount = await projectManagement.LockBaselineAsync(projectId, ct);
                    return JToken.FromObject(new
                    {
                        approvedAndSaved = true,
                        projectTagId = projectId,
                        lockedLinesCount = lockedCount,
                        dashboardUrl = $"/Projects/Dashboard/{projectId}"
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "create_budget_revision_draft",
                    "Append a forward-looking forecast revision to an existing ProjectBudgetLine without modifying the locked baseline. Requires explicit user approval before writing to the database.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["projectBudgetLineId", "effectiveDate", "deltaAmount", "reason"],
                      "properties": {
                        "projectBudgetLineId": { "type": "integer" },
                        "effectiveDate": { "type": "string", "description": "YYYY-MM-DD" },
                        "deltaAmount": { "type": "number" },
                        "newForecastUnitPrice": { "type": "number" },
                        "reason": { "type": "string" }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    if (!DateOnly.TryParse(args.Value<string>("effectiveDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var effDate))
                    {
                        return JToken.FromObject(new { error = "Invalid effectiveDate. Expected YYYY-MM-DD." });
                    }

                    var rev = await projectManagement.AddBudgetRevisionAsync(
                        new CreateBudgetRevisionRequest(
                            args.Value<int>("projectBudgetLineId"),
                            effDate,
                            args.Value<decimal>("deltaAmount"),
                            args.Value<decimal?>("newForecastUnitPrice"),
                            args.Value<string>("reason") ?? string.Empty),
                        userContext.UserId,
                        expectedProjectTagId: null,
                        cancellationToken: ct);
                    return JToken.FromObject(new { approvedAndSaved = true, revisionId = rev.Id, rev.ProjectBudgetLineId, rev.DeltaAmount, rev.Reason });
                }));
        }

        if (userContext.CanManageAssets)
        {
            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "register_asset_draft",
                    "Register purchased hardware into InInventory linked to a purchase voucher id. Requires explicit user approval before writing to the database.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["name", "quantity", "unitCost", "purchaseVoucherId"],
                      "properties": {
                        "name": { "type": "string" },
                        "specOrSerial": { "type": "string" },
                        "quantity": { "type": "integer" },
                        "unitCost": { "type": "number" },
                        "purchaseVoucherId": { "type": "integer" },
                        "projectTagId": { "type": "integer" }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    var asset = await assetService.RegisterInventoryItemAsync(
                        new RegisterInventoryItemRequest(
                            args.Value<string>("name") ?? string.Empty,
                            args.Value<string>("specOrSerial"),
                            args.Value<int>("quantity"),
                            args.Value<decimal>("unitCost"),
                            args.Value<int>("purchaseVoucherId"),
                            args.Value<int?>("projectTagId")),
                        ct);
                    return JToken.FromObject(new { approvedAndSaved = true, assetId = asset.Id, asset.Name, State = asset.State.ToString(), asset.Quantity, asset.UnitCost });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "deliver_asset_to_project_draft",
                    "Create a COGS delivery DRAFT voucher transferring an InInventory hardware item to a client project (state updates to DeliveredToProject upon accountant posting). Requires explicit user approval.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["assetId", "projectTagId"],
                      "properties": {
                        "assetId": { "type": "integer" },
                        "projectTagId": { "type": "integer" },
                        "deliveryDate": { "type": "string", "description": "Optional YYYY-MM-DD (defaults to today in CST)." }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    var date = DateOnly.TryParse(args.Value<string>("deliveryDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                        ? parsed
                        : ChinaCalendar.Today();
                    var res = await assetService.DeliverToProjectAsync(
                        args.Value<int>("assetId"),
                        args.Value<int>("projectTagId"),
                        date,
                        userContext.UserId,
                        ct,
                        sourceType: VoucherSourceType.AiDraft);
                    var entries = res.GeneratedDraftVoucher is not null
                        ? await LoadVoucherEntriesPayloadAsync(res.GeneratedDraftVoucher.Id, ct)
                        : null;
                    return JToken.FromObject(new
                    {
                        approvedAndSaved = true,
                        assetId = res.Asset.Id,
                        state = res.Asset.State.ToString(),
                        draftVoucherId = res.GeneratedDraftVoucher?.Id,
                        wordNo = res.GeneratedDraftVoucher?.WordNo,
                        sourceType = res.GeneratedDraftVoucher?.SourceType.ToString(),
                        detailUrl = res.GeneratedDraftVoucher is not null ? $"/Vouchers/Details/{res.GeneratedDraftVoucher.Id}" : null,
                        entries,
                        nextStep = "COGS delivery draft voucher is already approved and saved in the database. Asset state updates to DeliveredToProject upon accountant posting."
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "capitalize_asset_to_fixed_asset_draft",
                    "Create a Fixed Asset capitalization DRAFT voucher for an InInventory hardware item (state updates to FixedAsset upon accountant posting). Requires explicit user approval.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["assetId", "usefulLifeMonths"],
                      "properties": {
                        "assetId": { "type": "integer" },
                        "usefulLifeMonths": { "type": "integer", "description": "Depreciation useful life in months (e.g. 36 for electronics)." },
                        "residualValue": { "type": "number", "description": "Salvage value in CNY (default 0)." },
                        "inServiceDate": { "type": "string", "description": "Optional YYYY-MM-DD (defaults to today in CST)." }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    var date = DateOnly.TryParse(args.Value<string>("inServiceDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                        ? parsed
                        : ChinaCalendar.Today();
                    var res = await assetService.CapitalizeToFixedAssetAsync(
                        args.Value<int>("assetId"),
                        args.Value<int>("usefulLifeMonths"),
                        args.Value<decimal?>("residualValue") ?? 0m,
                        date,
                        userContext.UserId,
                        ct,
                        sourceType: VoucherSourceType.AiDraft);
                    var entries = res.GeneratedDraftVoucher is not null
                        ? await LoadVoucherEntriesPayloadAsync(res.GeneratedDraftVoucher.Id, ct)
                        : null;
                    return JToken.FromObject(new
                    {
                        approvedAndSaved = true,
                        assetId = res.Asset.Id,
                        state = res.Asset.State.ToString(),
                        draftVoucherId = res.GeneratedDraftVoucher?.Id,
                        wordNo = res.GeneratedDraftVoucher?.WordNo,
                        sourceType = res.GeneratedDraftVoucher?.SourceType.ToString(),
                        detailUrl = res.GeneratedDraftVoucher is not null ? $"/Vouchers/Details/{res.GeneratedDraftVoucher.Id}" : null,
                        entries,
                        warnings = res.Warnings,
                        nextStep = "Fixed-asset capitalization draft voucher is already approved and saved in the database. Asset state updates to FixedAsset upon accountant posting."
                    });
                }));

            tools.Add(new DelegateAgentTool(
                new ToolDefinition(
                    "dispose_fixed_asset_draft",
                    "Create a statutory 1606 Fixed Asset liquidation/disposal DRAFT voucher (state updates to Disposed upon accountant posting). Requires explicit user approval.",
                    JObject.Parse("""
                    {
                      "type": "object",
                      "required": ["assetId"],
                      "properties": {
                        "assetId": { "type": "integer" },
                        "disposalProceeds": { "type": "number", "description": "Gross salvage proceeds in CNY (default 0)." },
                        "disposalVatAmount": { "type": "number", "description": "VAT portion of proceeds in CNY (default 0)." },
                        "disposalDate": { "type": "string", "description": "Optional YYYY-MM-DD (defaults to today in CST)." }
                      }
                    }
                    """),
                    requiresApproval: true),
                async (args, ct) =>
                {
                    var date = DateOnly.TryParse(args.Value<string>("disposalDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                        ? parsed
                        : ChinaCalendar.Today();
                    var res = await assetService.DisposeFixedAssetAsync(
                        args.Value<int>("assetId"),
                        date,
                        userContext.UserId,
                        args.Value<decimal?>("disposalProceeds") ?? 0m,
                        args.Value<decimal?>("disposalVatAmount") ?? 0m,
                        ct,
                        sourceType: VoucherSourceType.AiDraft);
                    var entries = res.GeneratedDraftVoucher is not null
                        ? await LoadVoucherEntriesPayloadAsync(res.GeneratedDraftVoucher.Id, ct)
                        : null;
                    return JToken.FromObject(new
                    {
                        approvedAndSaved = true,
                        assetId = res.Asset.Id,
                        state = res.Asset.State.ToString(),
                        draftVoucherId = res.GeneratedDraftVoucher?.Id,
                        wordNo = res.GeneratedDraftVoucher?.WordNo,
                        sourceType = res.GeneratedDraftVoucher?.SourceType.ToString(),
                        detailUrl = res.GeneratedDraftVoucher is not null ? $"/Vouchers/Details/{res.GeneratedDraftVoucher.Id}" : null,
                        entries,
                        warnings = res.Warnings,
                        nextStep = "Fixed-asset disposal draft voucher is already approved and saved in the database. Asset state updates to Disposed upon accountant posting."
                    });
                }));
        }

        return tools;
    }

    private static object BuildVoucherDetailPayload(Voucher v)
    {
        var orderedEntries = v.Entries.OrderBy(e => e.LineNo).ToList();
        var totalDebit = orderedEntries
            .Where(e => e.Direction == EntryDirection.Debit)
            .Sum(e => e.Amount);
        var totalCredit = orderedEntries
            .Where(e => e.Direction == EntryDirection.Credit)
            .Sum(e => e.Amount);
        var canEditDraft = v.Status == VoucherStatus.Draft && v.SourceType != VoucherSourceType.Depreciation;

        return new
        {
            voucherId = v.Id,
            wordNo = v.WordNo,
            voucherDate = v.VoucherDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            accountingPeriod = v.AccountingPeriod,
            summary = v.Summary,
            status = v.Status.ToString(),
            sourceType = v.SourceType.ToString(),
            canEditDraft,
            totalDebit,
            totalCredit,
            detailUrl = $"/Vouchers/Details/{v.Id}",
            editUrl = canEditDraft ? $"/Vouchers/Edit/{v.Id}" : null,
            entries = orderedEntries.Select(e => new
            {
                lineNo = e.LineNo,
                direction = e.Direction.ToString(),
                accountId = e.AccountId,
                accountCode = e.Account.Code,
                accountName = e.Account.Name,
                amount = e.Amount,
                projectTagId = e.ProjectTagId,
                projectCode = e.ProjectTag?.Code,
                counterparty = e.Counterparty,
                dueDate = e.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                invoiceNo = e.InvoiceNo,
                memo = e.Memo
            }).ToArray(),
            attachments = v.Attachments.Select(a => new
            {
                id = a.Id,
                fileName = a.FileName,
                kind = a.Kind.ToString()
            }).ToArray()
        };
    }

    private async Task<object[]> LoadVoucherEntriesPayloadAsync(int voucherId, CancellationToken cancellationToken)
    {
        var lines = await db.VoucherEntries
            .AsNoTracking()
            .Include(e => e.Account)
            .Where(e => e.VoucherId == voucherId)
            .OrderBy(e => e.LineNo)
            .Select(e => new
            {
                direction = e.Direction.ToString(),
                accountCode = e.Account.Code,
                accountName = e.Account.Name,
                amount = e.Amount,
                counterparty = e.Counterparty,
                invoiceNo = e.InvoiceNo
            })
            .ToArrayAsync(cancellationToken);
        return lines.Cast<object>().ToArray();
    }

    private static string? CleanOptionalText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Contains("待补充", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("待填", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "TBD", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "TODO", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "N/A", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "未知", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed;
    }

    private sealed class DelegateAgentTool(
        ToolDefinition definition,
        Func<JToken, CancellationToken, Task<JToken>> handler) : IAgentTool
    {
        public ToolDefinition Definition { get; } = definition;

        public async ValueTask<JToken> ExecuteAsync(JToken arguments, CancellationToken cancellationToken)
        {
            try
            {
                return await handler(arguments, cancellationToken);
            }
            catch (AccountingInvariantException ex)
            {
                return JToken.FromObject(new { errorCode = ex.Code, error = ex.Message });
            }
        }
    }
}
