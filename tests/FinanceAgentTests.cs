using Aiursoft.AgentKit;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.AgentKit.Messages;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Agents;
using Aiursoft.FMC.Services.Assets;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.FMC.Services.Reports;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace Aiursoft.FMC.Tests;

[TestClass]
public class FinanceAgentTests
{
    private sealed class ScriptedModelClient(Func<AgentModelRequest, int, AgentModelResponse> handler) : IAgentModelClient
    {
        private int _callCount;

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken)
        {
            _callCount++;
            return ValueTask.FromResult(handler(request, _callCount));
        }
    }

    [TestMethod]
    [DataRow("https://api.openai.com/v1", "https://api.openai.com/v1/chat/completions")]
    [DataRow("https://api.openai.com/v1/", "https://api.openai.com/v1/chat/completions")]
    [DataRow("https://api.openai.com/v1/chat/completions", "https://api.openai.com/v1/chat/completions")]
    [DataRow("http://localhost:11434/v1", "http://localhost:11434/v1/chat/completions")]
    [DataRow("https://proxy.example.com/custom/chat", "https://proxy.example.com/custom/chat")]
    public void NormalizeChatCompletionsEndpoint_AppendsPathOnlyWhenEndingWithV1(string input, string expected)
    {
        Assert.AreEqual(expected, OpenAiCompatibleAgentModelClient.NormalizeChatCompletionsEndpoint(input));
    }

    [TestMethod]
    public async Task ToolCatalog_EnforcesRbacAndNeverExposesPostReverseLockOrPayrollTools()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        var pm = new ProjectManagementService(h.Db);
        var query = new ProjectFinanceQueryService(h.Db, pm);
        var assets = new AssetRegisterService(h.Db, h.CoaSeeder, h.Vouchers);
        var statutory = new StatutoryReportsService(h.Db);
        var executive = new ExecutiveReportService(h.Db, statutory, query);
        var closing = new PeriodClosingService(h.Db, h.CoaSeeder, h.Vouchers);
        var catalog = new FinanceAgentToolCatalog(h.Db, query, pm, h.Vouchers, assets, h.TrialBalance, executive, closing);

        // Full-permission user still must NEVER receive Post, Reverse, Close/Lock Period, or Payroll tools
        var fullTools = catalog.BuildTools(new FinanceAgentUserContext(
            h.MakerUser.Id,
            CanViewProjectFinance: true,
            CanManageProjects: true,
            CanCreateVoucherDrafts: true,
            CanManageAssets: true,
            CanViewExecutiveDashboard: true));
        var fullNames = fullTools.Select(t => t.Definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("query_project_portfolio", fullNames);
        Assert.Contains("query_project_summary", fullNames);
        Assert.Contains("query_budget_variance", fullNames);
        Assert.Contains("query_open_balances", fullNames);
        Assert.Contains("query_trial_balance", fullNames);
        Assert.Contains("query_vouchers", fullNames);
        Assert.Contains("query_cash_runway", fullNames);
        Assert.Contains("create_project_tag", fullNames);
        Assert.Contains("update_project_tag", fullNames);
        Assert.Contains("add_project_budget_line", fullNames);
        Assert.Contains("lock_project_budget_baseline", fullNames);
        Assert.Contains("create_budget_revision_draft", fullNames);
        Assert.Contains("create_voucher_draft", fullNames);
        Assert.Contains("update_voucher_draft", fullNames);
        Assert.Contains("delete_voucher_draft", fullNames);
        Assert.Contains("create_project_cogs_carry_forward_draft", fullNames);
        Assert.Contains("register_asset_draft", fullNames);
        Assert.Contains("deliver_asset_to_project_draft", fullNames);
        Assert.Contains("capitalize_asset_to_fixed_asset_draft", fullNames);
        Assert.Contains("dispose_fixed_asset_draft", fullNames);

        Assert.IsFalse(fullNames.Any(n => n.Contains("post", StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(fullNames.Any(n => n.Contains("reverse", StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(fullNames.Any(n => n.Contains("close_period", StringComparison.OrdinalIgnoreCase)
                                          || n.Contains("reopen_period", StringComparison.OrdinalIgnoreCase)
                                          || n.Contains("lock_period", StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(fullNames.Any(n => n.Contains("payroll", StringComparison.OrdinalIgnoreCase)));

        // Every database-mutating tool MUST require explicit user approval; read-only tools execute automatically
        var writeToolNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "create_project_tag",
            "update_project_tag",
            "add_project_budget_line",
            "lock_project_budget_baseline",
            "create_budget_revision_draft",
            "create_voucher_draft",
            "update_voucher_draft",
            "delete_voucher_draft",
            "create_project_cogs_carry_forward_draft",
            "register_asset_draft",
            "deliver_asset_to_project_draft",
            "capitalize_asset_to_fixed_asset_draft",
            "dispose_fixed_asset_draft"
        };
        Assert.IsTrue(writeToolNames.SetEquals(FinanceAgentToolCatalog.WriteToolNames));
        foreach (var tool in fullTools)
        {
            if (writeToolNames.Contains(tool.Definition.Name))
            {
                Assert.IsTrue(tool.Definition.RequiresApproval, $"Write tool '{tool.Definition.Name}' must require user approval.");
            }
            else
            {
                Assert.IsFalse(tool.Definition.RequiresApproval, $"Read-only tool '{tool.Definition.Name}' should not require approval.");
            }
        }

        // Read-only viewer gets only deterministic query tools, zero write or executive tools
        var readOnlyContext = new FinanceAgentUserContext(
            h.MakerUser.Id,
            CanViewProjectFinance: true,
            CanManageProjects: false,
            CanCreateVoucherDrafts: false,
            CanManageAssets: false,
            CanViewExecutiveDashboard: false);
        var readOnlyTools = catalog.BuildTools(readOnlyContext);
        var readOnlyNames = readOnlyTools.Select(t => t.Definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("query_project_summary", readOnlyNames);
        Assert.Contains("query_vouchers", readOnlyNames);
        Assert.DoesNotContain("query_cash_runway", readOnlyNames);
        Assert.IsFalse(readOnlyNames.Any(writeToolNames.Contains));
        Assert.IsFalse(FinanceConversationService.IsUserAuthorizedForTool("update_voucher_draft", readOnlyContext));
        Assert.IsFalse(FinanceConversationService.IsUserAuthorizedForTool("delete_voucher_draft", readOnlyContext));
        Assert.IsTrue(FinanceConversationService.IsUserAuthorizedForTool("query_vouchers", readOnlyContext));
    }

    [TestMethod]
    public async Task BoundedAgentRunner_QueriesLiveLedgerAndCreatesStrictAiDraftWithDuplicateWarning()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(100000m, new DateOnly(2026, 12, 1));

        var pm = new ProjectManagementService(h.Db);
        var query = new ProjectFinanceQueryService(h.Db, pm);
        var assets = new AssetRegisterService(h.Db, h.CoaSeeder, h.Vouchers);
        var statutory = new StatutoryReportsService(h.Db);
        var executive = new ExecutiveReportService(h.Db, statutory, query);
        var closing = new PeriodClosingService(h.Db, h.CoaSeeder, h.Vouchers);
        var catalog = new FinanceAgentToolCatalog(h.Db, query, pm, h.Vouchers, assets, h.TrialBalance, executive, closing);

        var project = await pm.CreateProjectAsync(new UpsertProjectTagRequest(
            "PRJ-AI-01", "AI Copilot Integration", "#0ea5e9", ProjectStage.Won, "Beta Corp", null, h.MakerUser.Id, 90000m, 30000m));

        // Book real posted revenue + invoice FP-EXIST-01
        var rev = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.ProjectRevenueRecognition,
                new DateOnly(2026, 12, 5),
                45000m,
                "Initial milestone",
                ProjectTagId: project.Id,
                Counterparty: "Beta Corp",
                InvoiceNo: "FP-EXIST-01"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(rev.Voucher.Id, h.CheckerUser.Id);

        JToken? capturedSummaryOutput = null;
        JToken? capturedDraftOutput = null;

        var fakeModel = new ScriptedModelClient((req, turn) =>
        {
            if (turn == 1)
            {
                // Turn 1: model emits an intermediate explanation alongside deterministic query + write tool calls
                return new AgentModelResponse(
                [
                    new TextBlock("Let me check project PRJ-AI-01 and prepare the reimbursement draft for your approval."),
                    new ToolCallBlock(new ToolCall("call-1", "query_project_summary", JObject.FromObject(new { projectTagId = project.Id }))),
                    new ToolCallBlock(new ToolCall("call-2", "create_voucher_draft", JObject.FromObject(new
                    {
                        template = "PreSalesReimbursement",
                        voucherDate = "2026-12-12",
                        amount = 1500m,
                        summary = "Client onsite dinner",
                        projectTagId = project.Id,
                        counterparty = "Beta Corp",
                        invoiceNo = "FP-EXIST-01"
                    })))
                ], AgentFinishReason.ToolCalls);
            }

            // Capture tool outputs fed back to model on turn 2
            var toolResults = req.Transcript
                .Where(m => m.Role == TranscriptRole.Tool)
                .SelectMany(m => m.ToolResults)
                .ToDictionary(r => r.CallId, r => r.Output);
            capturedSummaryOutput = toolResults["call-1"];
            capturedDraftOutput = toolResults["call-2"];

            var wordNo = capturedDraftOutput?["wordNo"]?.Value<string>() ?? "unknown";
            return new AgentModelResponse(
                [new TextBlock($"Project PRJ-AI-01 has 45,000.00 recognized revenue. Created draft {wordNo} awaiting accountant posting.")]);
        });

        var runner = AgentRunnerFactory.CreateBounded(fakeModel);
        var executor = new FinanceAgentTurnExecutor(runner, catalog, h.GlobalSettings);
        var userContext = new FinanceAgentUserContext(h.MakerUser.Id, true, true, true, true, project.Id);

        // Step 1: Turn 1 runs read-only query automatically, DEFERS write tool at checkpoint -> ZERO AI drafts in DB yet!
        var deferredResult = await executor.ExecuteTurnAsync(
            "Check this project and draft a 1500 CNY dinner reimbursement on invoice FP-EXIST-01",
            history: [],
            userContext: userContext,
            culture: "zh-CN",
            onToolEvent: null,
            cancellationToken: CancellationToken.None);

        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, deferredResult.Outcome);
        Assert.Contains("prepare the reimbursement draft", deferredResult.Answer);
        Assert.IsTrue(deferredResult.ToolTraces.Any(t =>
            t.Status == "Note" &&
            t.NoteText == "Let me check project PRJ-AI-01 and prepare the reimbursement draft for your approval."));
        Assert.IsNotNull(deferredResult.Checkpoint);
        Assert.IsNotNull(deferredResult.PendingApprovals);
        Assert.HasCount(1, deferredResult.PendingApprovals);
        Assert.AreEqual("call-2", deferredResult.PendingApprovals[0].CallId);
        Assert.AreEqual("create_voucher_draft", deferredResult.PendingApprovals[0].ToolName);
        Assert.AreEqual(1500m, decimal.Parse(deferredResult.PendingApprovals[0].Arguments["amount"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.AreEqual(0, await h.Db.Vouchers.CountAsync(v => v.SourceType == VoucherSourceType.AiDraft));

        // Step 2: Rejecting halts the ReAct loop immediately with ZERO model calls, ZERO DB writes, and a valid closed transcript
        var rejectedTranscript = FinanceAgentTurnExecutor.BuildRejectedTranscript(deferredResult.Checkpoint.DeepCopy());
        TranscriptValidator.Validate(rejectedTranscript);
        var rejectedToolResult = rejectedTranscript
            .Where(m => m.Role == TranscriptRole.Tool)
            .SelectMany(m => m.ToolResults)
            .Single(r => r.CallId == "call-2");
        Assert.AreEqual(ToolOutcome.Rejected, rejectedToolResult.Outcome);
        Assert.AreEqual(0, await h.Db.Vouchers.CountAsync(v => v.SourceType == VoucherSourceType.AiDraft));

        // Step 3: Approving the checkpoint executes create_voucher_draft, creates AiDraft, and returns duplicate warning
        var result = await executor.ResolveApprovalAsync(
            deferredResult.Checkpoint,
            "call-2",
            ApprovalDecision.Execute,
            userContext,
            onToolEvent: null,
            cancellationToken: CancellationToken.None);

        Assert.AreEqual(AgentRunOutcome.Completed, result.Outcome);
        Assert.Contains("45,000.00", result.Answer);
        Assert.IsTrue(deferredResult.ToolTraces.Any(t => t.ToolName == "query_project_summary" && t.Status == "Proposed" && !string.IsNullOrWhiteSpace(t.ArgumentsSummary)));
        Assert.IsTrue(deferredResult.ToolTraces.Any(t => t.ToolName == "query_project_summary" && t.Status == "Succeeded"));
        Assert.IsTrue(result.ToolTraces.Any(t => t.ToolName == "create_voucher_draft" && t.Status == "Succeeded"));
        Assert.IsNotNull(capturedSummaryOutput);
        Assert.AreEqual(45000m, capturedSummaryOutput["RecognizedRevenue"]!.Value<decimal>());

        // Verify AI-created voucher is strictly Draft + AiDraft and surfaced the duplicate invoice warning
        Assert.IsNotNull(capturedDraftOutput);
        Assert.AreEqual("Draft", capturedDraftOutput["status"]!.Value<string>());
        Assert.AreEqual("AiDraft", capturedDraftOutput["sourceType"]!.Value<string>());
        var warnings = capturedDraftOutput["warnings"] as JArray;
        Assert.IsNotNull(warnings);
        Assert.IsTrue(warnings.Any(w => w["Code"]?.Value<string>() == "DuplicateInvoiceNo"));

        var createdVoucherId = capturedDraftOutput["voucherId"]!.Value<int>();
        var dbVoucher = await h.Db.Vouchers.SingleAsync(v => v.Id == createdVoucherId);
        Assert.AreEqual(VoucherStatus.Draft, dbVoucher.Status);
        Assert.AreEqual(VoucherSourceType.AiDraft, dbVoucher.SourceType);

        // Posted project actual cost must still be 0 (AI draft did NOT auto-post!)
        var postCheck = await query.GetProjectDashboardAsync(project.Id);
        Assert.AreEqual(0m, postCheck.ActualCost);
        Assert.AreEqual(1500m, postCheck.PendingDraftCost);
    }

    [TestMethod]
    public async Task AgentProjectLifecycle_CreateAddBudgetAndLockBaseline_AllRequireApprovalAndPersistCleanly()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        var pm = new ProjectManagementService(h.Db);
        var query = new ProjectFinanceQueryService(h.Db, pm);
        var assets = new AssetRegisterService(h.Db, h.CoaSeeder, h.Vouchers);
        var statutory = new StatutoryReportsService(h.Db);
        var executive = new ExecutiveReportService(h.Db, statutory, query);
        var closing = new PeriodClosingService(h.Db, h.CoaSeeder, h.Vouchers);
        var catalog = new FinanceAgentToolCatalog(h.Db, query, pm, h.Vouchers, assets, h.TrialBalance, executive, closing);
        var userContext = new FinanceAgentUserContext(h.MakerUser.Id, true, true, true, true);

        int createdProjectId = 0;
        var model = new ScriptedModelClient((req, turn) =>
        {
            if (turn == 1)
            {
                // Intentionally omit "code" to verify auto-generation via Agent tool
                return new AgentModelResponse([
                    new ToolCallBlock(new ToolCall("c-proj", "create_project_tag", JObject.FromObject(new
                    {
                        name = "Chat Created Project",
                        stage = "Won",
                        customerName = "Delta Corp",
                        contractAmount = 200000m,
                        spendingCap = 120000m
                    })))
                ], AgentFinishReason.ToolCalls);
            }
            if (turn == 2)
            {
                var projOut = req.Transcript.Where(m => m.Role == TranscriptRole.Tool).SelectMany(m => m.ToolResults).Single(r => r.CallId == "c-proj").Output!;
                createdProjectId = projOut["projectTagId"]!.Value<int>();
                return new AgentModelResponse([
                    new ToolCallBlock(new ToolCall("c-line", "add_project_budget_line", JObject.FromObject(new
                    {
                        projectTagId = createdProjectId,
                        category = "Hardware",
                        itemName = "GPU Node",
                        plannedQuantity = 2,
                        plannedUnitPrice = 30000m
                    })))
                ], AgentFinishReason.ToolCalls);
            }
            if (turn == 3)
            {
                return new AgentModelResponse([
                    new ToolCallBlock(new ToolCall("c-lock", "lock_project_budget_baseline", JObject.FromObject(new
                    {
                        projectTagId = createdProjectId
                    })))
                ], AgentFinishReason.ToolCalls);
            }
            return new AgentModelResponse([new TextBlock("Created project, added budget line, and locked baseline.")]);
        });

        var executor = new FinanceAgentTurnExecutor(AgentRunnerFactory.CreateBounded(model), catalog, h.GlobalSettings, streamingModelClient: null, db: h.Db);

        // Turn 1 deferred -> project NOT created until approved
        var step1 = await executor.ExecuteTurnAsync("Create PRJ-CHAT-01 with GPU Node budget and lock it", [], userContext, "zh-CN", null, CancellationToken.None);
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, step1.Outcome);
        Assert.AreEqual("create_project_tag", step1.PendingApprovals![0].ToolName);
        Assert.AreEqual(0, await h.Db.ProjectTags.CountAsync());

        // Approve create_project_tag -> proceeds to add_project_budget_line and defers again
        var step2 = await executor.ResolveApprovalAsync(step1.Checkpoint!, "c-proj", ApprovalDecision.Execute, userContext, null, CancellationToken.None);
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, step2.Outcome);
        Assert.AreEqual("add_project_budget_line", step2.PendingApprovals![0].ToolName);
        Assert.AreEqual(1, await h.Db.ProjectTags.CountAsync());
        Assert.AreEqual(0, await h.Db.ProjectBudgetLines.CountAsync());

        // Approve add_project_budget_line -> proceeds to lock_project_budget_baseline and enriches approval card with project name & unlocked lines count
        var step3 = await executor.ResolveApprovalAsync(step2.Checkpoint!, "c-line", ApprovalDecision.Execute, userContext, null, CancellationToken.None);
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, step3.Outcome);
        Assert.AreEqual("lock_project_budget_baseline", step3.PendingApprovals![0].ToolName);
        Assert.Contains($"PRJ-{ChinaCalendar.Today().Year:D4}-0001", step3.PendingApprovals[0].Arguments["project"]);
        Assert.AreEqual("1", step3.PendingApprovals[0].Arguments["unlockedLinesToLock"]);
        Assert.AreEqual("60,000.00", step3.PendingApprovals[0].Arguments["totalBaselineAmount"]);
        Assert.IsNull((await h.Db.ProjectBudgetLines.SingleAsync()).LockedAtUtc);

        // Live RBAC check denies executing lock_project_budget_baseline when CanManageProjects has been revoked
        var revokedContext = userContext with { CanManageProjects = false };
        Assert.IsFalse(FinanceConversationService.IsUserAuthorizedForTool("lock_project_budget_baseline", revokedContext));

        // Approve lock_project_budget_baseline with valid permissions -> baseline is now locked & turn completes
        var step4 = await executor.ResolveApprovalAsync(step3.Checkpoint!, "c-lock", ApprovalDecision.Execute, userContext, null, CancellationToken.None);
        Assert.AreEqual(AgentRunOutcome.Completed, step4.Outcome);
        var lockedLine = await h.Db.ProjectBudgetLines.SingleAsync();
        Assert.IsNotNull(lockedLine.LockedAtUtc);
        Assert.AreEqual(60000m, lockedLine.PlannedAmount);
    }

    [TestMethod]
    public async Task OpenAiCompatibleAgentModelClient_StreamsSseTextDeltasAndToolCalls()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.GlobalSettings.UpdateSettingAsync(Configuration.SettingsMap.OpenAiAgentInstance, "https://example.invalid/v1");
        await h.GlobalSettings.UpdateSettingAsync(Configuration.SettingsMap.OpenAiAgentModel, "test-model");

        const string ssePayload =
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hello \"},\"finish_reason\":null}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"**Jimmy**!\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";

        var handler = new StubHttpMessageHandler(ssePayload, "text/event-stream");
        var factory = new StubHttpClientFactory(new HttpClient(handler));
        var client = new OpenAiCompatibleAgentModelClient(
            factory,
            h.GlobalSettings,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var receivedDeltas = new List<(string Text, bool Reset)>();
        client.ConfigureTextDeltaObserver((text, reset, _) =>
        {
            receivedDeltas.Add((text, reset));
            return ValueTask.CompletedTask;
        });

        var resp = await client.CompleteAsync(
            new AgentModelRequest([new TranscriptMessage(TranscriptRole.User, [new TextBlock("hi")])], []),
            CancellationToken.None);

        Assert.AreEqual(AgentFinishReason.Stop, resp.FinishReason);
        Assert.AreEqual("Hello **Jimmy**!", resp.Text);
        Assert.HasCount(2, receivedDeltas);
        Assert.IsTrue(receivedDeltas[0].Reset);
        Assert.AreEqual("Hello ", receivedDeltas[0].Text);
        Assert.IsFalse(receivedDeltas[1].Reset);
        Assert.AreEqual("**Jimmy**!", receivedDeltas[1].Text);
    }

    [TestMethod]
    public async Task QueryVouchersTool_ListsDraftsAndStrictlyIsolatesConfidentialPayroll()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(50000m, new DateOnly(2026, 12, 1));

        var pm = new ProjectManagementService(h.Db);
        var query = new ProjectFinanceQueryService(h.Db, pm);
        var assets = new AssetRegisterService(h.Db, h.CoaSeeder, h.Vouchers);
        var statutory = new StatutoryReportsService(h.Db);
        var executive = new ExecutiveReportService(h.Db, statutory, query);
        var closing = new PeriodClosingService(h.Db, h.CoaSeeder, h.Vouchers);
        var catalog = new FinanceAgentToolCatalog(h.Db, query, pm, h.Vouchers, assets, h.TrialBalance, executive, closing);

        var project = await pm.CreateProjectAsync(new UpsertProjectTagRequest(
            "PRJ-QV-01", "Voucher Query Project", "#2563eb", ProjectStage.Won, "Client X", null, h.MakerUser.Id, 60000m, null));

        // 1. Create a pending Draft voucher
        var draft = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.PreSalesReimbursement,
                new DateOnly(2026, 12, 10),
                880m,
                "Pending client meal draft",
                ProjectTagId: project.Id,
                Counterparty: "Lantern Bistro",
                PaidByEmployeeAdvance: true,
                ExpenseAccountCode: StandardAccountCodes.SellingEntertainmentExpenses,
                SourceType: VoucherSourceType.AiDraft),
            h.MakerUser.Id);

        // 2. Create a confidential Payroll draft voucher (2211) — MUST be invisible to query_vouchers
        var accounts = await h.CoaSeeder.GetByCodesAsync([StandardAccountCodes.AdministrativeExpenses, StandardAccountCodes.EmployeePayrollPayable]);
        var adminAcc = accounts[StandardAccountCodes.AdministrativeExpenses];
        var payrollAcc = accounts[StandardAccountCodes.EmployeePayrollPayable];
        var payrollDraft = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 15),
                "December confidential payroll accrual",
                VoucherSourceType.Payroll,
                [
                    new VoucherEntryDraftInput(adminAcc.Id, EntryDirection.Debit, 20000m, null, null, null, null, "Salary"),
                    new VoucherEntryDraftInput(payrollAcc.Id, EntryDirection.Credit, 20000m, null, "Alice", null, null, "Salary")
                ]),
            h.MakerUser.Id);

        var tools = catalog.BuildTools(new FinanceAgentUserContext(h.MakerUser.Id, true, false, false, false));
        var queryTool = tools.Single(t => t.Definition.Name == "query_vouchers");

        // List Draft vouchers -> returns ONLY the non-payroll draft
        var draftList = await queryTool.ExecuteAsync(JObject.FromObject(new { status = "Draft" }), CancellationToken.None);
        Assert.AreEqual(1, draftList["count"]!.Value<int>());
        var returned = draftList["vouchers"]![0]!;
        Assert.AreEqual(draft.Voucher.Id, returned["voucherId"]!.Value<int>());
        Assert.AreEqual("Draft", returned["status"]!.Value<string>());
        Assert.AreEqual(880m, returned["totalDebit"]!.Value<decimal>());
        Assert.IsTrue(returned["canEditDraft"]!.Value<bool>());
        Assert.AreEqual($"/Vouchers/Edit/{draft.Voucher.Id}", returned["editUrl"]!.Value<string>());

        // Single voucher detail lookup works for non-payroll draft
        var singleDraft = await queryTool.ExecuteAsync(JObject.FromObject(new { voucherId = draft.Voucher.Id }), CancellationToken.None);
        Assert.AreEqual(draft.Voucher.WordNo, singleDraft["voucher"]!["wordNo"]!.Value<string>());
        Assert.AreEqual(2, ((JArray)singleDraft["voucher"]!["entries"]!).Count);

        // Single voucher lookup on confidential payroll voucher returns VoucherNotFound without leaking existence
        var blockedPayroll = await queryTool.ExecuteAsync(JObject.FromObject(new { voucherId = payrollDraft.Voucher.Id }), CancellationToken.None);
        Assert.AreEqual("VoucherNotFound", blockedPayroll["errorCode"]!.Value<string>());
    }

    [TestMethod]
    public async Task UpdateAndDeleteVoucherDraftTools_EnforceApprovalGuardrailsAndMutateDrafts()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(50000m, new DateOnly(2026, 12, 1));

        var pm = new ProjectManagementService(h.Db);
        var query = new ProjectFinanceQueryService(h.Db, pm);
        var assets = new AssetRegisterService(h.Db, h.CoaSeeder, h.Vouchers);
        var statutory = new StatutoryReportsService(h.Db);
        var executive = new ExecutiveReportService(h.Db, statutory, query);
        var closing = new PeriodClosingService(h.Db, h.CoaSeeder, h.Vouchers);
        var catalog = new FinanceAgentToolCatalog(h.Db, query, pm, h.Vouchers, assets, h.TrialBalance, executive, closing);

        // Draft voucher created by CheckerUser; MakerUser will update it via approved agent tool
        var draftRes = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.PreSalesReimbursement,
                new DateOnly(2026, 12, 10),
                1000m,
                "Original travel draft",
                Counterparty: "Old Airline",
                PaidByEmployeeAdvance: true,
                ExpenseAccountCode: StandardAccountCodes.SellingExpenses,
                SourceType: VoucherSourceType.AiDraft),
            h.CheckerUser.Id);
        var draftId = draftRes.Voucher.Id;

        // Posted voucher (immutable)
        var postedRes = await h.Vouchers.CreateFromTemplateAsync(
            new VoucherTemplateRequest(
                VoucherTemplateKind.PreSalesReimbursement,
                new DateOnly(2026, 12, 11),
                300m,
                "Already posted travel",
                PaidByEmployeeAdvance: false),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(postedRes.Voucher.Id, h.CheckerUser.Id);

        // System-generated Depreciation draft (immutable for manual editing)
        var accounts = await h.CoaSeeder.GetByCodesAsync([
            StandardAccountCodes.AdministrativeExpenses,
            StandardAccountCodes.AccumulatedDepreciation,
            StandardAccountCodes.EmployeePayrollPayable
        ]);
        var adminAcc = accounts[StandardAccountCodes.AdministrativeExpenses];
        var accumDepAcc = accounts[StandardAccountCodes.AccumulatedDepreciation];
        var depDraft = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 31),
                "Monthly depreciation draft",
                VoucherSourceType.Depreciation,
                [
                    new VoucherEntryDraftInput(adminAcc.Id, EntryDirection.Debit, 500m, null, null, null, null, "Dep"),
                    new VoucherEntryDraftInput(accumDepAcc.Id, EntryDirection.Credit, 500m, null, null, null, null, "Dep")
                ]),
            h.MakerUser.Id);

        // Confidential payroll draft
        var payrollAcc = accounts[StandardAccountCodes.EmployeePayrollPayable];
        var payrollDraft = await h.Vouchers.CreateDraftAsync(
            new CreateVoucherDraftRequest(
                new DateOnly(2026, 12, 15),
                "Confidential payroll",
                VoucherSourceType.Payroll,
                [
                    new VoucherEntryDraftInput(adminAcc.Id, EntryDirection.Debit, 12000m, null, null, null, null, "Salary"),
                    new VoucherEntryDraftInput(payrollAcc.Id, EntryDirection.Credit, 12000m, null, "Bob", null, null, "Salary")
                ]),
            h.MakerUser.Id);

        // 1. End-to-end Checkpointed Approval flow for update_voucher_draft (enriches preview card with wordNo, currentSummary, formatted entries)
        var updateModel = new ScriptedModelClient((_, turn) =>
        {
            if (turn == 1)
            {
                return new AgentModelResponse(
                [
                    new ToolCallBlock(new ToolCall("upd-1", "update_voucher_draft", JObject.FromObject(new
                    {
                        voucherId = draftId,
                        voucherDate = "2026-12-12",
                        summary = "Updated business meal draft",
                        entries = new object[]
                        {
                            new { accountCode = StandardAccountCodes.SellingEntertainmentExpenses, direction = "Debit", amount = 1280m, counterparty = "New Bistro", invoiceNo = "FP-UPD-01" },
                            new { accountCode = StandardAccountCodes.OtherPayables, direction = "Credit", amount = 1280m, counterparty = "Jimmy" }
                        }
                    })))
                ], AgentFinishReason.ToolCalls);
            }

            return new AgentModelResponse([new TextBlock("Draft voucher updated and saved.")]);
        });

        var executor = new FinanceAgentTurnExecutor(
            AgentRunnerFactory.CreateBounded(updateModel),
            catalog,
            h.GlobalSettings,
            streamingModelClient: null,
            db: h.Db);
        var userContext = new FinanceAgentUserContext(h.MakerUser.Id, true, false, true, false);

        var deferredUpdate = await executor.ExecuteTurnAsync(
            "Update that draft to 1280 CNY meal expense",
            history: [],
            userContext: userContext,
            culture: "zh-CN",
            onToolEvent: null,
            cancellationToken: CancellationToken.None);

        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, deferredUpdate.Outcome);
        Assert.IsNotNull(deferredUpdate.PendingApprovals);
        Assert.HasCount(1, deferredUpdate.PendingApprovals);
        var previewArgs = deferredUpdate.PendingApprovals[0].Arguments;
        Assert.AreEqual(draftRes.Voucher.WordNo, previewArgs["wordNo"]);
        Assert.AreEqual("Original travel draft", previewArgs["currentSummary"]);
        Assert.AreEqual("1,000.00", previewArgs["currentDebitTotal"]);
        StringAssert.Contains(previewArgs["entries"], "Dr 560101");
        StringAssert.Contains(previewArgs["entries"], "Cr 2241");

        // Approve the update -> persists new summary, date, entries, and resets CreatedByUserId to MakerUser
        var approvedUpdate = await executor.ResolveApprovalAsync(
            deferredUpdate.Checkpoint!,
            "upd-1",
            ApprovalDecision.Execute,
            userContext,
            onToolEvent: null,
            cancellationToken: CancellationToken.None);

        Assert.AreEqual(AgentRunOutcome.Completed, approvedUpdate.Outcome);
        var reloadedDraft = await h.Vouchers.GetVoucherByIdAsync(draftId);
        Assert.IsNotNull(reloadedDraft);
        Assert.AreEqual("Updated business meal draft", reloadedDraft.Summary);
        Assert.AreEqual(new DateOnly(2026, 12, 12), reloadedDraft.VoucherDate);
        Assert.AreEqual(h.MakerUser.Id, reloadedDraft.CreatedByUserId);
        Assert.AreEqual(1280m, reloadedDraft.Entries.Where(e => e.Direction == EntryDirection.Debit).Sum(e => e.Amount));
        Assert.IsTrue(reloadedDraft.Entries.Any(e => e.Account.Code == StandardAccountCodes.SellingEntertainmentExpenses && e.InvoiceNo == "FP-UPD-01"));

        // 2. Direct guardrail assertions on update_voucher_draft & delete_voucher_draft
        var tools = catalog.BuildTools(userContext);
        var updateTool = tools.Single(t => t.Definition.Name == "update_voucher_draft");
        var deleteTool = tools.Single(t => t.Definition.Name == "delete_voucher_draft");

        // Posted voucher cannot be updated or deleted
        var updPosted = await updateTool.ExecuteAsync(JObject.FromObject(new { voucherId = postedRes.Voucher.Id, summary = "Tamper" }), CancellationToken.None);
        Assert.AreEqual("PostedVoucherImmutable", updPosted["errorCode"]!.Value<string>());
        var delPosted = await deleteTool.ExecuteAsync(JObject.FromObject(new { voucherId = postedRes.Voucher.Id }), CancellationToken.None);
        Assert.AreEqual("PostedVoucherImmutable", delPosted["errorCode"]!.Value<string>());

        // System-generated Depreciation draft cannot be manually edited
        var updDep = await updateTool.ExecuteAsync(JObject.FromObject(new { voucherId = depDraft.Voucher.Id, summary = "Tamper dep" }), CancellationToken.None);
        Assert.AreEqual("DepreciationDraftImmutable", updDep["errorCode"]!.Value<string>());

        // Confidential payroll draft cannot be updated or deleted, and normal draft cannot be rewritten to touch 2211
        var updPayroll = await updateTool.ExecuteAsync(JObject.FromObject(new { voucherId = payrollDraft.Voucher.Id, summary = "Tamper payroll" }), CancellationToken.None);
        Assert.AreEqual("VoucherNotFound", updPayroll["errorCode"]!.Value<string>());
        var delPayroll = await deleteTool.ExecuteAsync(JObject.FromObject(new { voucherId = payrollDraft.Voucher.Id }), CancellationToken.None);
        Assert.AreEqual("VoucherNotFound", delPayroll["errorCode"]!.Value<string>());

        var updTo2211 = await updateTool.ExecuteAsync(JObject.FromObject(new
        {
            voucherId = draftId,
            entries = new object[]
            {
                new { accountCode = StandardAccountCodes.AdministrativeExpenses, direction = "Debit", amount = 500m },
                new { accountCode = StandardAccountCodes.EmployeePayrollPayable, direction = "Credit", amount = 500m }
            }
        }), CancellationToken.None);
        Assert.AreEqual("ConfidentialPayrollForbidden", updTo2211["errorCode"]!.Value<string>());

        // Unbalanced entries are rejected
        var updUnbalanced = await updateTool.ExecuteAsync(JObject.FromObject(new
        {
            voucherId = draftId,
            entries = new object[]
            {
                new { accountCode = StandardAccountCodes.SellingExpenses, direction = "Debit", amount = 500m },
                new { accountCode = StandardAccountCodes.Bank, direction = "Credit", amount = 400m }
            }
        }), CancellationToken.None);
        Assert.AreEqual("UnbalancedVoucher", updUnbalanced["errorCode"]!.Value<string>());

        // 3. End-to-end Checkpointed Approval flow for delete_voucher_draft
        var deleteModel = new ScriptedModelClient((_, turn) =>
        {
            if (turn == 1)
            {
                return new AgentModelResponse(
                [
                    new ToolCallBlock(new ToolCall("del-1", "delete_voucher_draft", JObject.FromObject(new { voucherId = draftId })))
                ], AgentFinishReason.ToolCalls);
            }

            return new AgentModelResponse([new TextBlock("Draft deleted.")]);
        });

        var deleteExecutor = new FinanceAgentTurnExecutor(
            AgentRunnerFactory.CreateBounded(deleteModel),
            catalog,
            h.GlobalSettings,
            streamingModelClient: null,
            db: h.Db);

        var deferredDelete = await deleteExecutor.ExecuteTurnAsync(
            "Delete that draft voucher",
            history: [],
            userContext: userContext,
            culture: "zh-CN",
            onToolEvent: null,
            cancellationToken: CancellationToken.None);

        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, deferredDelete.Outcome);
        Assert.AreEqual(draftRes.Voucher.WordNo, deferredDelete.PendingApprovals![0].Arguments["wordNo"]);
        Assert.AreEqual("Updated business meal draft", deferredDelete.PendingApprovals[0].Arguments["currentSummary"]);
        Assert.IsNotNull(await h.Vouchers.GetVoucherByIdAsync(draftId)); // Not deleted before approval

        var approvedDelete = await deleteExecutor.ResolveApprovalAsync(
            deferredDelete.Checkpoint!,
            "del-1",
            ApprovalDecision.Execute,
            userContext,
            onToolEvent: null,
            cancellationToken: CancellationToken.None);

        Assert.AreEqual(AgentRunOutcome.Completed, approvedDelete.Outcome);
        Assert.IsNull(await h.Vouchers.GetVoucherByIdAsync(draftId));
    }

    private sealed class StubHttpMessageHandler(string body, string mediaType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType)
            };
            return Task.FromResult(resp);
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
