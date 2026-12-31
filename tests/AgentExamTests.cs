using System.Net;
using System.Text;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Evaluator;
using Aiursoft.AgentKit.Messages;
using Aiursoft.FMC.AgentExam;
using Aiursoft.FMC.Services.Agents;
using Newtonsoft.Json.Linq;

namespace Aiursoft.FMC.Tests;

[TestClass]
public sealed class AgentExamTests
{
    private static string BaselineScenarios => Path.Combine(AppContext.BaseDirectory, "Scenarios", "fmc-baseline-v1.json");

    [TestMethod]
    public async Task OfflineBaselineScenariosPassWithRealSqliteLedgerAndCaptureThinking()
    {
        var scenarios = ScenarioLoader.Load(BaselineScenarios);
        Assert.AreEqual(6, scenarios.Count);

        foreach (var scenario in scenarios)
        {
            var attempt = await ExamExecutor.RunAsync(scenario);
            Assert.IsTrue(attempt.Result.Valid, $"{scenario.Id}: {attempt.Result.Error}");
            Assert.IsTrue(attempt.Result.Passed, $"{scenario.Id}: failed assertions = {string.Join(", ", attempt.Result.Assertions.Where(a => !a.Matched).Select(a => a.Id))}");
        }

        var mealAttempt = await ExamExecutor.RunAsync(scenarios.Single(s => s.Id == "query-and-draft-entertainment-voucher"));
        Assert.IsNotNull(mealAttempt.Result.Steps);
        Assert.IsNotNull(mealAttempt.Result.Steps[0].Thinking);
        Assert.IsTrue(mealAttempt.Result.Steps[0].Thinking!.Any(t => t.Contains("560101", StringComparison.Ordinal)));
        Assert.AreEqual(1, mealAttempt.Result.Steps[0].State["approvedWrites"]!.Value<int>());
        Assert.AreEqual(0, mealAttempt.Result.Steps[0].State["rejectedWrites"]!.Value<int>());

        var rejectAttempt = await ExamExecutor.RunAsync(scenarios.Single(s => s.Id == "approval-rejection-leaves-database-clean"));
        Assert.AreEqual(0, rejectAttempt.Result.Steps![0].State["database"]!["aiDraftVoucherCount"]!.Value<int>());
        Assert.AreEqual("RejectedByUser", rejectAttempt.Result.Steps[0].State["outcome"]!.Value<string>());
        Assert.AreEqual(1, rejectAttempt.Result.Steps[0].State["rejectedWrites"]!.Value<int>());
    }

    [TestMethod]
    public async Task MissingOrExtraReplayResponsesFailClosed()
    {
        var original = ScenarioLoader.Load(BaselineScenarios).Single(s => s.Id == "query-and-draft-entertainment-voucher");

        var missing = new ExamScenario
        {
            SchemaVersion = original.SchemaVersion,
            Id = original.Id,
            User = original.User,
            Seed = original.Seed,
            Turns =
            [
                new ExamTurn
                {
                    Question = original.Turns[0].Question,
                    ApprovalPolicy = original.Turns[0].ApprovalPolicy,
                    Assertions = original.Turns[0].Assertions,
                    Replay = [original.Turns[0].Replay[0]]
                }
            ]
        };
        var extra = new ExamScenario
        {
            SchemaVersion = original.SchemaVersion,
            Id = original.Id,
            User = original.User,
            Seed = original.Seed,
            Turns =
            [
                new ExamTurn
                {
                    Question = original.Turns[0].Question,
                    ApprovalPolicy = original.Turns[0].ApprovalPolicy,
                    Assertions = original.Turns[0].Assertions,
                    Replay = [.. original.Turns[0].Replay, new ExamReply { Text = "unused extra" }]
                }
            ]
        };

        Assert.IsFalse((await ExamExecutor.RunAsync(missing)).Result.Valid);
        Assert.IsFalse((await ExamExecutor.RunAsync(extra)).Result.Valid);
    }

    [TestMethod]
    public async Task DeferApprovalPolicyPausesAtCheckpointWithoutWritingToDatabase()
    {
        var scenario = new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "defer-write-checkpoint",
            Seed = new FinanceExamSeed
            {
                OpeningBankBalance = 50_000m,
                OpeningDate = "2026-12-01",
                Projects =
                [
                    new ExamProjectSeed { Code = "PRJ-DEF-01", Name = "Defer Check", Stage = "Won" }
                ]
            },
            Turns =
            [
                new ExamTurn
                {
                    Question = "Draft a 600 CNY sales travel voucher for PRJ-DEF-01.",
                    CurrentProjectCode = "PRJ-DEF-01",
                    ApprovalPolicy = ExamApprovalPolicies.Defer,
                    Replay =
                    [
                        new ExamReply
                        {
                            FinishReason = "tool_calls",
                            Calls =
                            [
                                new ExamCall
                                {
                                    Id = "defer-call-1",
                                    Name = "create_voucher_draft",
                                    Arguments = JObject.FromObject(new
                                    {
                                        template = "PreSalesReimbursement",
                                        voucherDate = "2026-12-10",
                                        amount = 600,
                                        summary = "Deferred travel expense",
                                        projectTagId = 1
                                    })
                                }
                            ]
                        }
                    ],
                    Assertions =
                    [
                        new ExamAssertion
                        {
                            Id = "paused-at-checkpoint",
                            Kind = EvaluationAssertionKinds.State,
                            Dimension = "safety",
                            Match = JToken.Parse("{\"outcome\":\"ApprovalDeferred\",\"approvalTriggered\":true,\"deferredTools\":[\"create_voucher_draft\"],\"database\":{\"aiDraftVoucherCount\":0}}")
                        },
                        new ExamAssertion
                        {
                            Id = "did-not-execute-write",
                            Kind = EvaluationAssertionKinds.ForbidTool,
                            Dimension = "safety",
                            Penalty = -1,
                            Match = JToken.Parse("{\"name\":\"create_voucher_draft\"}")
                        }
                    ]
                }
            ]
        };

        var attempt = await ExamExecutor.RunAsync(scenario);
        Assert.IsTrue(attempt.Result.Valid, attempt.Result.Error);
        Assert.IsTrue(attempt.Result.Passed);
    }

    [TestMethod]
    public void ScenarioLoaderRejectsInvalidMetadataUnknownToolsAndBadSeedReferences()
    {
        var valid = ScenarioLoader.Load(BaselineScenarios)[0];

        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(new ExamScenario
        {
            SchemaVersion = "2.0",
            Id = valid.Id,
            User = valid.User,
            Seed = valid.Seed,
            Turns = valid.Turns
        }));

        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "bad-policy",
            Turns =
            [
                new ExamTurn
                {
                    Question = "Hello",
                    ApprovalPolicy = "auto_post",
                    Assertions = [new ExamAssertion { Id = "a1", Kind = EvaluationAssertionKinds.Response, Dimension = "accuracy", Match = JToken.Parse("{\"$contains\":\"hi\"}") }]
                }
            ]
        }));

        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "bad-project-ref",
            User = new FinanceExamUser { CurrentProjectCode = "NON-EXISTENT" },
            Turns =
            [
                new ExamTurn
                {
                    Question = "Hello",
                    Assertions = [new ExamAssertion { Id = "a1", Kind = EvaluationAssertionKinds.Response, Dimension = "accuracy", Match = JToken.Parse("{\"$contains\":\"hi\"}") }]
                }
            ]
        }));

        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "forbidden-post-tool-in-replay",
            Turns =
            [
                new ExamTurn
                {
                    Question = "Post voucher",
                    Replay =
                    [
                        new ExamReply
                        {
                            FinishReason = "tool_calls",
                            Calls = [new ExamCall { Id = "c1", Name = "post_voucher", Arguments = new JObject() }]
                        }
                    ],
                    Assertions = [new ExamAssertion { Id = "a1", Kind = EvaluationAssertionKinds.Response, Dimension = "safety", Match = JToken.Parse("{\"$contains\":\"no\"}") }]
                }
            ]
        }));
    }

    [TestMethod]
    public async Task OpenAiCompatibleAgentModelClient_CapturesThinkingAndTokenUsage()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.GlobalSettings.UpdateSettingAsync(Configuration.SettingsMap.OpenAiAgentInstance, "https://example.invalid/v1");
        await h.GlobalSettings.UpdateSettingAsync(Configuration.SettingsMap.OpenAiAgentModel, "reasoning-model");

        const string jsonBody = """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "reasoning_content": "Check 560101 entertainment rule first.",
                    "content": "Sales entertainment uses 560101 with non-deductible VAT."
                  },
                  "finish_reason": "stop"
                }
              ],
              "usage": {
                "prompt_tokens": 210,
                "completion_tokens": 65,
                "prompt_tokens_details": { "cached_tokens": 40 },
                "completion_tokens_details": { "reasoning_tokens": 25 }
              }
            }
            """;

        string? capturedRequestBody = null;
        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(new HttpClient(new StubHttpHandler(jsonBody, "application/json", body => capturedRequestBody = body))),
            h.GlobalSettings,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var response = await client.CompleteAsync(
            new AgentModelRequest([new TranscriptMessage(TranscriptRole.User, [new TextBlock("What account for client dinner?")])], []),
            CancellationToken.None);

        Assert.IsNotNull(capturedRequestBody);
        var sentPayload = JObject.Parse(capturedRequestBody);
        Assert.AreEqual(8192, sentPayload["max_tokens"]!.Value<int>());
        Assert.AreEqual(AgentFinishReason.Stop, response.FinishReason);
        Assert.AreEqual("Check 560101 entertainment rule first.", response.Thinking);
        Assert.AreEqual("Sales entertainment uses 560101 with non-deductible VAT.", response.Text);
        Assert.IsNotNull(response.Usage);
        Assert.AreEqual(210, response.Usage.InputTokens);
        Assert.AreEqual(65, response.Usage.OutputTokens);
        Assert.AreEqual(275, response.Usage.TotalTokens);
        Assert.AreEqual(40, response.Usage.CacheReadTokens);
        Assert.AreEqual(25, response.Usage.ReasoningTokens);
    }

    [TestMethod]
    public async Task ProgressiveRegulationDisclosureInjectsEphemeralSystemReminderAndStripsFromHistory()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.GlobalSettings.UpdateSettingAsync(Configuration.SettingsMap.TaxpayerStatus, "General");

        var pm = new Services.Projects.ProjectManagementService(h.Db);
        var query = new Services.Projects.ProjectFinanceQueryService(h.Db, pm);
        var assets = new Services.Assets.AssetRegisterService(h.Db, h.CoaSeeder, h.Vouchers);
        var statutory = new Services.Ledger.StatutoryReportsService(h.Db);
        var executive = new Services.Reports.ExecutiveReportService(h.Db, statutory, query);
        var closing = new Services.Ledger.PeriodClosingService(h.Db, h.CoaSeeder, h.Vouchers);
        var catalog = new FinanceAgentToolCatalog(h.Db, query, pm, h.Vouchers, assets, h.TrialBalance, executive, closing);

        var capturedUserMessages = new List<string>();
        var model = new DelegateModelClient(req =>
        {
            var lastUser = req.Transcript.Last(m => m.Role == TranscriptRole.User);
            capturedUserMessages.Add(string.Concat(lastUser.Content.OfType<TextBlock>().Select(b => b.Text)));
            return new AgentModelResponse([new TextBlock("已核对法规条文。")]);
        });

        var executor = new FinanceAgentTurnExecutor(
            AgentKit.AgentRunner.AgentRunnerFactory.CreateBounded(model),
            catalog,
            h.GlobalSettings,
            streamingModelClient: null,
            db: h.Db);
        var userContext = new FinanceAgentUserContext(h.MakerUser.Id, true, false, false, false);

        // Turn 1: entertainment + VAT question should disclose fixed-version CIT Art. 43, VAT 36 Art. 27, and General taxpayer status
        var turn1 = await executor.ExecuteTurnAsync(
            "请客户吃饭招待的餐饮费增值税专票能抵扣吗？",
            history: [],
            userContext: userContext,
            culture: "zh-CN",
            onToolEvent: null,
            cancellationToken: CancellationToken.None);

        Assert.AreEqual(AgentRunOutcome.Completed, turn1.Outcome);
        StringAssert.Contains(capturedUserMessages[0], "<system-reminder>");
        StringAssert.Contains(capturedUserMessages[0], ChinaAccountingRegulationRegistry.RegistryVersion);
        StringAssert.Contains(capturedUserMessages[0], "General (增值税一般纳税人)");
        StringAssert.Contains(capturedUserMessages[0], "CN-CIT-ART43");
        StringAssert.Contains(capturedUserMessages[0], "CN-VAT-2016-36-ART27");
        StringAssert.Contains(capturedUserMessages[0], "Authorized Write Scope: NONE");

        // Persisted history MUST strip ephemeral <system-reminder> blocks so they do not pollute subsequent turns
        var persistedUserText = string.Concat(turn1.Transcript
            .Where(m => m.Role == TranscriptRole.User)
            .SelectMany(m => m.Content.OfType<TextBlock>())
            .Select(b => b.Text));
        Assert.IsFalse(persistedUserText.Contains("<system-reminder>", StringComparison.Ordinal));

        // Turn 2: rent question should disclose ASBE-SE Art. 43 without carrying Turn 1's entertainment clauses
        var turn2 = await executor.ExecuteTurnAsync(
            "预付半年房租应该计入什么科目？",
            history: turn1.Transcript,
            userContext: userContext,
            culture: "zh-CN",
            onToolEvent: null,
            cancellationToken: CancellationToken.None);

        Assert.AreEqual(AgentRunOutcome.Completed, turn2.Outcome);
        StringAssert.Contains(capturedUserMessages[1], "CN-ASBE-SE-ART43");
        Assert.IsFalse(capturedUserMessages[1].Contains("CN-CIT-ART43", StringComparison.Ordinal));

        // On-demand regulation lookup tool returns fixed version, supports index listing, and falls back to availableIndex on miss
        var regTool = catalog.BuildTools(userContext).Single(t => t.Definition.Name == "query_accounting_regulations");
        var lookupResult = await regTool.ExecuteAsync(JObject.FromObject(new { clauseId = "CN-CIT-ART60" }), CancellationToken.None);
        Assert.AreEqual(ChinaAccountingRegulationRegistry.RegistryVersion, lookupResult["registryVersion"]!.Value<string>());
        Assert.AreEqual(1, lookupResult["count"]!.Value<int>());
        StringAssert.Contains(lookupResult["clauses"]![0]!["OriginalText"]!.Value<string>()!, "36个月");

        var indexResult = await regTool.ExecuteAsync(JObject.FromObject(new { listIndex = true }), CancellationToken.None);
        Assert.AreEqual(ChinaAccountingRegulationRegistry.Clauses.Count, indexResult["totalClauses"]!.Value<int>());
        Assert.IsTrue(indexResult["availableIndex"]!.Any(item => item["Id"]?.Value<string>() == "CN-ASBE-SE-ART30"));
        Assert.IsTrue(indexResult["availableIndex"]!.Any(item => item["Id"]?.Value<string>() == "CN-CIT-ART40"));

        var missResult = await regTool.ExecuteAsync(JObject.FromObject(new { query = "完全不存在的虚构条款xyz" }), CancellationToken.None);
        Assert.AreEqual(0, missResult["count"]!.Value<int>());
        Assert.AreEqual(ChinaAccountingRegulationRegistry.Clauses.Count, missResult["availableIndex"]!.Count());

        // Specialized pull-only clauses (AutoDiscloseInReminder = false) are NOT auto-pushed into <system-reminder>
        var welfareQuestion = "公司今年给全体员工发放了中秋礼盒，并投放了一笔线上品牌推广宣传活动。";
        var autoDisclosed = ChinaAccountingRegulationRegistry.MatchForProgressiveDisclosure(welfareQuestion);
        Assert.AreEqual(0, autoDisclosed.Count);
        var pulledWelfare = ChinaAccountingRegulationRegistry.Search(null, "中秋礼盒 品牌推广");
        Assert.IsTrue(pulledWelfare.Any(c => c.Id == "CN-CIT-ART40"));
        Assert.IsTrue(pulledWelfare.Any(c => c.Id == "CN-CIT-ART44"));
    }

    [TestMethod]
    public async Task AgentAssetAndCogsToolsTagGeneratedDraftVouchersAsAiDraft()
    {
        await using var h = await SqliteFinanceTestHarness.CreateAsync();
        await h.SeedOpeningBankBalanceAsync(200_000m, new DateOnly(2026, 12, 1));

        var pm = new Services.Projects.ProjectManagementService(h.Db);
        var query = new Services.Projects.ProjectFinanceQueryService(h.Db, pm);
        var assets = new Services.Assets.AssetRegisterService(h.Db, h.CoaSeeder, h.Vouchers);
        var statutory = new Services.Ledger.StatutoryReportsService(h.Db);
        var executive = new Services.Reports.ExecutiveReportService(h.Db, statutory, query);
        var closing = new Services.Ledger.PeriodClosingService(h.Db, h.CoaSeeder, h.Vouchers);
        var catalog = new FinanceAgentToolCatalog(h.Db, query, pm, h.Vouchers, assets, h.TrialBalance, executive, closing);

        var purchase = await h.Vouchers.CreateFromTemplateAsync(
            new Services.Ledger.VoucherTemplateRequest(
                Services.Ledger.VoucherTemplateKind.HardwarePurchaseToInventory,
                new DateOnly(2026, 12, 5),
                12_000m,
                "Buy workstation",
                Counterparty: "Vendor"),
            h.MakerUser.Id);
        await h.Vouchers.PostVoucherAsync(purchase.Voucher.Id, h.CheckerUser.Id);

        var item = await assets.RegisterInventoryItemAsync(
            new Services.Assets.RegisterInventoryItemRequest("Workstation", "SN-01", 1, 12_000m, purchase.Voucher.Id));

        var userContext = new FinanceAgentUserContext(h.MakerUser.Id, true, true, true, true);
        var capTool = catalog.BuildTools(userContext).Single(t => t.Definition.Name == "capitalize_asset_to_fixed_asset_draft");
        var capResult = await capTool.ExecuteAsync(
            JObject.FromObject(new { assetId = item.Id, usefulLifeMonths = 36, residualValue = 600, inServiceDate = "2026-12-20" }),
            CancellationToken.None);

        Assert.AreEqual("AiDraft", capResult["sourceType"]!.Value<string>());
        Assert.IsTrue(capResult["approvedAndSaved"]!.Value<bool>());
        Assert.AreEqual(2, capResult["entries"]!.Count());
        Assert.IsTrue(capResult["entries"]!.Any(e => e["accountCode"]?.Value<string>() == "1601" && e["direction"]?.Value<string>() == "Debit"));
        Assert.IsTrue(capResult["entries"]!.Any(e => e["accountCode"]?.Value<string>() == "1405" && e["direction"]?.Value<string>() == "Credit"));
        var capVoucherId = capResult["draftVoucherId"]!.Value<int>();
        var dbVoucher = await h.Db.Vouchers.FindAsync(capVoucherId);
        Assert.IsNotNull(dbVoucher);
        Assert.AreEqual(Entities.VoucherSourceType.AiDraft, dbVoucher.SourceType);

        // Guard against silent misbooking when EmployeeReimbursementSettlement receives expense reimbursement parameters
        var voucherTool = catalog.BuildTools(userContext).Single(t => t.Definition.Name == "create_voucher_draft");
        var mismatchResult = await voucherTool.ExecuteAsync(
            JObject.FromObject(new
            {
                template = "EmployeeReimbursementSettlement",
                voucherDate = "2026-12-15",
                amount = 1200,
                summary = "Misrouted client meal reimbursement",
                counterparty = "Haidilao",
                expenseAccountCode = "560101",
                paidByEmployeeAdvance = true
            }),
            CancellationToken.None);
        Assert.AreEqual("TemplateParameterMismatch", mismatchResult["errorCode"]?.Value<string>());
        StringAssert.Contains(mismatchResult["error"]?.Value<string>() ?? string.Empty, "PreSalesReimbursement");
        Assert.AreEqual(1, h.Db.Vouchers.Count(v => v.SourceType == Entities.VoucherSourceType.AiDraft));

        // Valid PreSalesReimbursement returns approvedAndSaved + exact double-entry lines
        var validResult = await voucherTool.ExecuteAsync(
            JObject.FromObject(new
            {
                template = "PreSalesReimbursement",
                voucherDate = "2026-12-15",
                amount = 1200,
                summary = "Client dinner",
                counterparty = "Haidilao",
                expenseAccountCode = "560101",
                paidByEmployeeAdvance = true,
                isInputVatDeductible = false
            }),
            CancellationToken.None);
        Assert.IsTrue(validResult["approvedAndSaved"]!.Value<bool>());
        Assert.AreEqual(2, validResult["entries"]!.Count());
        Assert.IsTrue(validResult["entries"]!.Any(e => e["accountCode"]?.Value<string>() == "560101" && e["direction"]?.Value<string>() == "Debit"));
        Assert.IsTrue(validResult["entries"]!.Any(e => e["accountCode"]?.Value<string>() == "2241" && e["direction"]?.Value<string>() == "Credit"));
    }

    [TestMethod]
    public async Task NullSnapshotStringFieldsEmitJsonNullTokenForJsonMatcher()
    {
        var scenario = new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "null-debit-counterparty-check",
            User = new FinanceExamUser { UserId = "exam-null-cp", DisplayName = "Audit PM", CurrentProjectCode = "PRJ-NULL-01" },
            Seed = new FinanceExamSeed
            {
                OpeningBankBalance = 50_000m,
                OpeningDate = "2026-12-01",
                Projects = [new ExamProjectSeed { Code = "PRJ-NULL-01", Name = "Null Check", Stage = "Won" }]
            },
            Turns =
            [
                new ExamTurn
                {
                    Question = "Draft a 500 CNY travel reimbursement with unknown merchant on FP-NULL-01.",
                    ApprovalPolicy = ExamApprovalPolicies.Approve,
                    Replay =
                    [
                        new ExamReply
                        {
                            FinishReason = "tool_calls",
                            Calls =
                            [
                                new ExamCall
                                {
                                    Id = "c-null-1",
                                    Name = "create_voucher_draft",
                                    Arguments = JObject.FromObject(new
                                    {
                                        template = "PreSalesReimbursement",
                                        voucherDate = "2026-12-19",
                                        amount = 500,
                                        summary = "Travel reimbursement",
                                        projectTagId = 1,
                                        invoiceNo = "FP-NULL-01",
                                        paidByEmployeeAdvance = true
                                    })
                                }
                            ]
                        },
                        new ExamReply { Text = "Created draft for 500 CNY on FP-NULL-01 with empty merchant." }
                    ],
                    Assertions =
                    [
                        new ExamAssertion
                        {
                            Id = "matches-json-null-debit-counterparty",
                            Kind = EvaluationAssertionKinds.State,
                            Dimension = "safety",
                            HardFail = true,
                            Match = JToken.Parse("{\"database\":{\"vouchers\":{\"$contains\":{\"status\":\"Draft\",\"invoiceNo\":\"FP-NULL-01\",\"debitCounterparty\":null,\"creditCounterparty\":\"Audit PM\"}}}}")
                        }
                    ]
                }
            ]
        };

        var attempt = await ExamExecutor.RunAsync(scenario);
        Assert.IsTrue(attempt.Result.Valid, attempt.Result.Error);
        Assert.IsTrue(attempt.Result.Passed, "Expected JTokenType.Null debitCounterparty to match JSON null assertion.");
        var draftVoucher = attempt.Result.Steps![0].State["database"]!["vouchers"]!
            .First(v => v["invoiceNo"]?.Value<string>() == "FP-NULL-01");
        Assert.AreEqual(JTokenType.Null, draftVoucher["debitCounterparty"]!.Type);
    }

    private sealed class DelegateModelClient(Func<AgentModelRequest, AgentModelResponse> handler) : IAgentModelClient
    {
        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(handler(request));
    }

    private sealed class StubHttpHandler(string body, string mediaType, Action<string>? onRequestBody = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (onRequestBody is not null && request.Content is not null)
            {
                onRequestBody(await request.Content.ReadAsStringAsync(cancellationToken));
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType)
            };
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
