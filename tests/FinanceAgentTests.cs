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
        var catalog = new FinanceAgentToolCatalog(h.Db, query, pm, h.Vouchers, assets, h.TrialBalance, executive);

        // Full-permission user still must NEVER receive Post, Reverse, ClosePeriod, or Payroll tools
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
        Assert.Contains("query_cash_runway", fullNames);
        Assert.Contains("create_voucher_draft", fullNames);
        Assert.Contains("create_budget_revision_draft", fullNames);
        Assert.Contains("register_asset_draft", fullNames);

        Assert.IsFalse(fullNames.Any(n => n.Contains("post", StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(fullNames.Any(n => n.Contains("reverse", StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(fullNames.Any(n => n.Contains("close_period", StringComparison.OrdinalIgnoreCase) || n.Contains("lock", StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(fullNames.Any(n => n.Contains("payroll", StringComparison.OrdinalIgnoreCase)));

        // Every database-mutating tool MUST require explicit user approval; read-only tools execute automatically
        var writeToolNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "create_voucher_draft",
            "create_budget_revision_draft",
            "register_asset_draft"
        };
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

        // Read-only viewer gets only deterministic query tools, zero draft-creation or executive tools
        var readOnlyTools = catalog.BuildTools(new FinanceAgentUserContext(
            h.MakerUser.Id,
            CanViewProjectFinance: true,
            CanManageProjects: false,
            CanCreateVoucherDrafts: false,
            CanManageAssets: false,
            CanViewExecutiveDashboard: false));
        var readOnlyNames = readOnlyTools.Select(t => t.Definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("query_project_summary", readOnlyNames);
        Assert.DoesNotContain("query_cash_runway", readOnlyNames);
        Assert.DoesNotContain("create_voucher_draft", readOnlyNames);
        Assert.DoesNotContain("create_budget_revision_draft", readOnlyNames);
        Assert.DoesNotContain("register_asset_draft", readOnlyNames);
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
        var catalog = new FinanceAgentToolCatalog(h.Db, query, pm, h.Vouchers, assets, h.TrialBalance, executive);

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
                // Turn 1: model invokes deterministic query tool and draft creation tool (with duplicate invoice no)
                return new AgentModelResponse(
                [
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
        Assert.IsNotNull(deferredResult.Checkpoint);
        Assert.IsNotNull(deferredResult.PendingApprovals);
        Assert.HasCount(1, deferredResult.PendingApprovals);
        Assert.AreEqual("call-2", deferredResult.PendingApprovals[0].CallId);
        Assert.AreEqual("create_voucher_draft", deferredResult.PendingApprovals[0].ToolName);
        Assert.AreEqual(1500m, decimal.Parse(deferredResult.PendingApprovals[0].Arguments["amount"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.AreEqual(0, await h.Db.Vouchers.CountAsync(v => v.SourceType == VoucherSourceType.AiDraft));

        // Step 2: Rejecting a cloned checkpoint writes NOTHING to the database
        var rejectModel = new ScriptedModelClient((_, _) =>
            new AgentModelResponse([new TextBlock("Understood, I did not create the draft voucher.")]));
        var rejectExecutor = new FinanceAgentTurnExecutor(AgentRunnerFactory.CreateBounded(rejectModel), catalog, h.GlobalSettings);
        var rejectedResult = await rejectExecutor.ResolveApprovalAsync(
            deferredResult.Checkpoint.DeepCopy(),
            "call-2",
            ApprovalDecision.Reject,
            userContext,
            onToolEvent: null,
            cancellationToken: CancellationToken.None);

        Assert.AreEqual(AgentRunOutcome.Completed, rejectedResult.Outcome);
        Assert.Contains("did not create", rejectedResult.Answer);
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
