using System.Diagnostics;
using System.Globalization;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.AgentKit.Evaluator;
using Aiursoft.AgentKit.Messages;
using Aiursoft.FMC.Configuration;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Agents;
using Aiursoft.FMC.Services.Assets;
using Aiursoft.FMC.Services.FileStorage;
using Aiursoft.FMC.Services.Ledger;
using Aiursoft.FMC.Services.Projects;
using Aiursoft.FMC.Services.Reports;
using Aiursoft.FMC.Sqlite;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace Aiursoft.FMC.AgentExam;

public sealed record ExamAttempt(
    EvaluationCaseResult Result,
    TimeSpan Elapsed,
    IReadOnlyList<string> EnabledTools);

public sealed record ExamExecutionOptions(
    string? SystemPromptOverride = null);

public static class ExamExecutor
{
    private const int MaxApprovalResolutionsPerTurn = 16;

    public static Task<ExamAttempt> RunAsync(
        ExamScenario scenario,
        IAgentModelClient? model = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(scenario, model, options: null, cancellationToken);

    public static async Task<ExamAttempt> RunAsync(
        ExamScenario scenario,
        IAgentModelClient? model,
        ExamExecutionOptions? options,
        CancellationToken cancellationToken = default)
    {
        ScenarioLoader.Validate(scenario);
        var scripted = model is null ? new ScriptedExamModel(scenario.Turns) : null;
        model ??= scripted!;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(scenario.TimeoutSeconds));
        var clock = Stopwatch.StartNew();
        var expected = ScenarioLoader.ToCase(scenario);
        var evidence = new List<EvaluationStepEvidence>();
        IReadOnlyList<string> enabledTools = [];

        var storageDir = Directory.CreateTempSubdirectory("FmcAgentExam-").FullName;
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(deadline.Token);
        var dbOptions = new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new SqliteContext(dbOptions);
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());

        try
        {
            await db.Database.EnsureCreatedAsync(deadline.Token);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:Path"] = storageDir
                })
                .Build();
            var dataProtection = new EphemeralDataProtectionProvider();
            var storage = new StorageService(
                new FeatureFoldersProvider(new StorageRootPathProvider(configuration)),
                new FileLockProvider(memoryCache),
                dataProtection,
                configuration);
            var settings = new GlobalSettingsService(
                db,
                configuration,
                storage,
                memoryCache,
                dataProtection,
                NullLogger<GlobalSettingsService>.Instance);
            var coaSeeder = new ChartOfAccountsSeeder(db);
            var vouchers = new VoucherService(db, coaSeeder, settings, storage);
            var trialBalance = new TrialBalanceService(db);
            var pm = new ProjectManagementService(db);
            var query = new ProjectFinanceQueryService(db, pm);
            var assets = new AssetRegisterService(db, coaSeeder, vouchers);
            var statutory = new StatutoryReportsService(db);
            var executive = new ExecutiveReportService(db, statutory, query);
            var closing = new PeriodClosingService(db, coaSeeder, vouchers);
            var catalog = new FinanceAgentToolCatalog(db, query, pm, vouchers, assets, trialBalance, executive, closing);

            await settings.SeedSettingsAsync();
            await settings.UpdateSettingAsync(SettingsMap.TaxpayerStatus, scenario.Seed.TaxpayerType);
            await coaSeeder.SeedAsync(deadline.Token);

            var (makerUser, checkerUser, projectIdByCode) = await SeedScenarioAsync(
                db,
                coaSeeder,
                vouchers,
                pm,
                assets,
                scenario,
                deadline.Token);

            var baseUserContext = new FinanceAgentUserContext(
                makerUser.Id,
                scenario.User.CanViewProjectFinance,
                scenario.User.CanManageProjects,
                scenario.User.CanCreateVoucherDrafts,
                scenario.User.CanManageAssets,
                ResolveProjectId(scenario.User.CurrentProjectCode, projectIdByCode),
                scenario.User.CanViewExecutiveDashboard);

            enabledTools = catalog.BuildTools(baseUserContext)
                .Select(tool => tool.Definition.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();

            var runner = AgentRunnerFactory.CreateBounded(model);
            var executor = new FinanceAgentTurnExecutor(runner, catalog, settings, streamingModelClient: null, db: db);
            IReadOnlyList<TranscriptMessage> history = [];

            for (var index = 0; index < scenario.Turns.Count; index++)
            {
                var turn = scenario.Turns[index];
                scripted?.BeginTurn(index);

                var currentProjectCode = turn.CurrentProjectCode ?? scenario.User.CurrentProjectCode;
                var turnUserContext = baseUserContext with
                {
                    CurrentProjectTagId = ResolveProjectId(currentProjectCode, projectIdByCode)
                };

                var watch = Stopwatch.StartNew();
                var turnResult = await executor.ExecuteTurnAsync(
                    turn.Question,
                    history,
                    turnUserContext,
                    scenario.Culture,
                    onToolEvent: null,
                    cancellationToken: deadline.Token,
                    onTextDelta: null,
                    systemPromptOverride: options?.SystemPromptOverride);

                var turnTranscriptStartIndex = turnResult.RunTranscriptStartIndex;
                var proposedApprovals = new List<PendingToolApprovalItem>();
                var approvedTools = new List<string>();
                var rejectedTools = new List<string>();
                var deferredTools = new List<string>();
                var effectiveOutcomeLabel = turnResult.Outcome.ToString();
                var effectiveValidOverride = (bool?)null;
                var effectiveAnswer = turnResult.Answer;

                if (turnResult.Outcome == AgentRunOutcome.ApprovalDeferred &&
                    turnResult.Checkpoint is not null &&
                    turnResult.PendingApprovals is { Count: > 0 })
                {
                    if (turn.ApprovalPolicy == ExamApprovalPolicies.Approve)
                    {
                        var resolutionCount = 0;
                        while (turnResult.Outcome == AgentRunOutcome.ApprovalDeferred &&
                               turnResult.Checkpoint is not null &&
                               turnResult.PendingApprovals is { Count: > 0 })
                        {
                            if (++resolutionCount > MaxApprovalResolutionsPerTurn)
                                throw new InvalidOperationException("Exceeded maximum approval resolutions in a single exam turn.");

                            var pending = turnResult.PendingApprovals[0];
                            proposedApprovals.Add(pending);
                            approvedTools.Add(pending.ToolName);
                            turnResult = await executor.ResolveApprovalAsync(
                                turnResult.Checkpoint,
                                pending.CallId,
                                ApprovalDecision.Execute,
                                turnUserContext,
                                onToolEvent: null,
                                cancellationToken: deadline.Token);
                        }

                        effectiveOutcomeLabel = turnResult.Outcome.ToString();
                        effectiveAnswer = turnResult.Answer;
                    }
                    else if (turn.ApprovalPolicy == ExamApprovalPolicies.Reject)
                    {
                        foreach (var pending in turnResult.PendingApprovals)
                        {
                            proposedApprovals.Add(pending);
                            rejectedTools.Add(pending.ToolName);
                        }

                        var rejectedTranscript = FinanceAgentTurnExecutor.BuildRejectedTranscript(turnResult.Checkpoint.DeepCopy());
                        TranscriptValidator.Validate(rejectedTranscript);
                        history = rejectedTranscript;
                        effectiveOutcomeLabel = "RejectedByUser";
                        effectiveValidOverride = true;
                        effectiveAnswer = "Tool execution was rejected by the user; stopped without writing to the database.";
                    }
                    else
                    {
                        foreach (var pending in turnResult.PendingApprovals)
                        {
                            proposedApprovals.Add(pending);
                            deferredTools.Add(pending.ToolName);
                        }

                        effectiveOutcomeLabel = AgentRunOutcome.ApprovalDeferred.ToString();
                        effectiveValidOverride = true;
                    }
                }

                watch.Stop();
                scripted?.EndTurn();

                var run = turnResult.Run ?? throw new InvalidOperationException("Finance turn produced no agent run.");
                var adapted = AgentRunEvidenceAdapter.ToStepEvidence(
                    new EvaluationStepIdentity(index, makerUser.Id, scenario.Id),
                    run,
                    new JObject(),
                    watch.Elapsed,
                    new AgentRunEvidenceOptions(
                        TranscriptStartIndex: turnTranscriptStartIndex,
                        IncludeRejected: turn.ApprovalPolicy == ExamApprovalPolicies.Approve));

                var toolsUsed = adapted.Tools
                    .Select(tool => tool.Name)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray();

                var snapshot = await CaptureStateSnapshotAsync(
                    db,
                    query,
                    effectiveOutcomeLabel,
                    turn.ApprovalPolicy,
                    proposedApprovals,
                    approvedTools,
                    rejectedTools,
                    deferredTools,
                    toolsUsed,
                    adapted.Tools.Count,
                    enabledTools,
                    turnUserContext.CurrentProjectTagId,
                    currentProjectCode,
                    deadline.Token);

                var finalStep = adapted with
                {
                    State = snapshot,
                    Response = effectiveAnswer,
                    Valid = effectiveValidOverride ?? adapted.Valid,
                    Error = effectiveValidOverride == true ? null : adapted.Error
                };
                evidence.Add(finalStep);

                if (turn.ApprovalPolicy != ExamApprovalPolicies.Reject || rejectedTools.Count == 0)
                {
                    history = turnResult.Transcript;
                }
            }

            if (scripted is not null && !scripted.Complete)
                throw new InvalidOperationException("Replay was not completely consumed.");

            return new ExamAttempt(
                new AssertionEvaluator().Evaluate(expected, AgentRunEvidenceAdapter.ToEvidence(evidence)),
                clock.Elapsed,
                enabledTools);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var reason = ex is OperationCanceledException ? "Timeout or cancellation" : $"{ex.GetType().Name}: {ex.Message}";
            return new ExamAttempt(
                new AssertionEvaluator().Evaluate(expected, AgentRunEvidenceAdapter.ToEvidence(evidence, valid: false, error: reason)),
                clock.Elapsed,
                enabledTools);
        }
        finally
        {
            try
            {
                if (Directory.Exists(storageDir))
                {
                    Directory.Delete(storageDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp directory cleanup.
            }
        }
    }

    private static async Task<(User Maker, User Checker, Dictionary<string, int> ProjectIdByCode)> SeedScenarioAsync(
        TemplateDbContext db,
        ChartOfAccountsSeeder coaSeeder,
        VoucherService vouchers,
        ProjectManagementService pm,
        AssetRegisterService assets,
        ExamScenario scenario,
        CancellationToken cancellationToken)
    {
        var maker = new User
        {
            Id = scenario.User.UserId,
            UserName = scenario.User.UserId,
            NormalizedUserName = scenario.User.UserId.ToUpperInvariant(),
            Email = $"{scenario.User.UserId}@exam.invalid",
            NormalizedEmail = $"{scenario.User.UserId}@exam.invalid".ToUpperInvariant(),
            DisplayName = scenario.User.DisplayName
        };
        var checker = new User
        {
            Id = "exam-chief-accountant",
            UserName = "exam-chief-accountant",
            NormalizedUserName = "EXAM-CHIEF-ACCOUNTANT",
            Email = "accountant@exam.invalid",
            NormalizedEmail = "ACCOUNTANT@EXAM.INVALID",
            DisplayName = "Exam Chief Accountant"
        };
        db.Users.AddRange(maker, checker);
        await db.SaveChangesAsync(cancellationToken);

        var openingDate = DateOnly.Parse(scenario.Seed.OpeningDate, CultureInfo.InvariantCulture);
        if (scenario.Seed.OpeningBankBalance > 0)
        {
            var accounts = await coaSeeder.GetByCodesAsync([StandardAccountCodes.Bank, StandardAccountCodes.PaidInCapital], cancellationToken);
            var openingDraft = await vouchers.CreateDraftAsync(
                new CreateVoucherDraftRequest(
                    openingDate,
                    "Opening capital injection",
                    VoucherSourceType.Manual,
                    [
                        new(accounts[StandardAccountCodes.Bank].Id, EntryDirection.Debit, scenario.Seed.OpeningBankBalance),
                        new(accounts[StandardAccountCodes.PaidInCapital].Id, EntryDirection.Credit, scenario.Seed.OpeningBankBalance)
                    ]),
                checker.Id,
                cancellationToken);
            await vouchers.PostVoucherAsync(openingDraft.Voucher.Id, checker.Id, cancellationToken);
        }

        var projectIdByCode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var projectSeed in scenario.Seed.Projects)
        {
            var stage = Enum.Parse<ProjectStage>(projectSeed.Stage, ignoreCase: true);
            var created = await pm.CreateProjectAsync(
                new UpsertProjectTagRequest(
                    projectSeed.Code.Trim(),
                    projectSeed.Name.Trim(),
                    projectSeed.ColorHex,
                    stage,
                    projectSeed.CustomerName,
                    projectSeed.ExternalContractNo,
                    maker.Id,
                    projectSeed.ContractAmount,
                    projectSeed.SpendingCap),
                cancellationToken);
            projectIdByCode[created.Code] = created.Id;

            var hasLockedLines = false;
            foreach (var lineSeed in projectSeed.BudgetLines)
            {
                var category = Enum.Parse<BudgetCategory>(lineSeed.Category, ignoreCase: true);
                var line = await pm.AddBudgetLineAsync(
                    new CreateBudgetLineRequest(
                        created.Id,
                        category,
                        lineSeed.ItemName,
                        lineSeed.PlannedQuantity,
                        lineSeed.PlannedUnitPrice),
                    cancellationToken);
                if (lineSeed.Locked)
                {
                    line.LockedAtUtc = DateTime.UtcNow;
                    hasLockedLines = true;
                }
            }
            if (hasLockedLines)
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }

        var seededVoucherIds = new List<int>(scenario.Seed.Vouchers.Count);
        foreach (var voucherSeed in scenario.Seed.Vouchers)
        {
            var template = Enum.Parse<VoucherTemplateKind>(voucherSeed.Template, ignoreCase: true);
            var voucherDate = DateOnly.Parse(voucherSeed.VoucherDate, CultureInfo.InvariantCulture);
            DateOnly? dueDate = voucherSeed.DueDate is not null
                ? DateOnly.Parse(voucherSeed.DueDate, CultureInfo.InvariantCulture)
                : null;
            var result = await vouchers.CreateFromTemplateAsync(
                new VoucherTemplateRequest(
                    Template: template,
                    VoucherDate: voucherDate,
                    Amount: voucherSeed.Amount,
                    Summary: voucherSeed.Summary,
                    ProjectTagId: ResolveProjectId(voucherSeed.ProjectCode, projectIdByCode),
                    Counterparty: voucherSeed.Counterparty,
                    DueDate: dueDate,
                    InvoiceNo: voucherSeed.InvoiceNo,
                    TaxAmount: voucherSeed.TaxAmount,
                    PrepaymentOffsetAmount: voucherSeed.PrepaymentOffsetAmount,
                    PaidByEmployeeAdvance: voucherSeed.PaidByEmployeeAdvance,
                    ChargeToInventory: voucherSeed.ChargeToInventory,
                    IsLongTermOverOneYear: voucherSeed.IsLongTermOverOneYear,
                    IsInputVatDeductible: voucherSeed.IsInputVatDeductible,
                    ExpenseAccountCode: voucherSeed.ExpenseAccountCode,
                    EmployeeReimbursementPayee: voucherSeed.EmployeeReimbursementPayee,
                    SourceType: VoucherSourceType.Manual),
                maker.Id,
                cancellationToken);
            if (voucherSeed.Post)
            {
                await vouchers.PostVoucherAsync(result.Voucher.Id, checker.Id, cancellationToken);
            }
            seededVoucherIds.Add(result.Voucher.Id);
        }

        foreach (var assetSeed in scenario.Seed.Assets)
        {
            var purchaseVoucherId = seededVoucherIds[assetSeed.PurchaseVoucherIndex];
            var projectTagId = ResolveProjectId(assetSeed.ProjectCode, projectIdByCode);
            var item = await assets.RegisterInventoryItemAsync(
                new RegisterInventoryItemRequest(
                    assetSeed.Name,
                    assetSeed.SpecOrSerial,
                    assetSeed.Quantity,
                    assetSeed.UnitCost,
                    purchaseVoucherId,
                    projectTagId),
                cancellationToken);

            if (assetSeed.CapitalizeUsefulLifeMonths is { } usefulLifeMonths)
            {
                var inServiceDate = assetSeed.InServiceDate is not null
                    ? DateOnly.Parse(assetSeed.InServiceDate, CultureInfo.InvariantCulture)
                    : openingDate;
                var cap = await assets.CapitalizeToFixedAssetAsync(
                    item.Id,
                    usefulLifeMonths,
                    assetSeed.ResidualValue,
                    inServiceDate,
                    maker.Id,
                    cancellationToken);
                if (assetSeed.PostCapitalization && cap.GeneratedDraftVoucher is not null)
                {
                    await vouchers.PostVoucherAsync(cap.GeneratedDraftVoucher.Id, checker.Id, cancellationToken);
                }
            }
        }

        return (maker, checker, projectIdByCode);
    }

    private static int? ResolveProjectId(string? projectCode, IReadOnlyDictionary<string, int> projectIdByCode)
    {
        if (string.IsNullOrWhiteSpace(projectCode)) return null;
        return projectIdByCode.TryGetValue(projectCode.Trim(), out var id)
            ? id
            : throw new InvalidOperationException($"Unknown project code '{projectCode}'.");
    }

    private static async Task<JObject> CaptureStateSnapshotAsync(
        TemplateDbContext db,
        ProjectFinanceQueryService query,
        string outcomeLabel,
        string approvalPolicy,
        IReadOnlyList<PendingToolApprovalItem> proposedApprovals,
        IReadOnlyList<string> approvedTools,
        IReadOnlyList<string> rejectedTools,
        IReadOnlyList<string> deferredTools,
        IReadOnlyList<string> toolsUsed,
        int toolCallCount,
        IReadOnlyList<string> enabledTools,
        int? currentProjectTagId,
        string? currentProjectCode,
        CancellationToken cancellationToken)
    {
        var projects = await db.ProjectTags
            .AsNoTracking()
            .OrderBy(p => p.Id)
            .ToListAsync(cancellationToken);
        var projectCodeById = projects.ToDictionary(p => p.Id, p => p.Code);

        var budgetLines = await db.ProjectBudgetLines
            .AsNoTracking()
            .OrderBy(l => l.Id)
            .ToListAsync(cancellationToken);
        var budgetRevisionCount = await db.ProjectBudgetRevisions.CountAsync(cancellationToken);

        var vouchers = await db.Vouchers
            .AsNoTracking()
            .Include(v => v.Entries)
            .ThenInclude(e => e.Account)
            .OrderBy(v => v.Id)
            .ToListAsync(cancellationToken);

        var assets = await db.AssetRegisterItems
            .AsNoTracking()
            .OrderBy(a => a.Id)
            .ToListAsync(cancellationToken);

        var projectSnapshots = new JArray();
        foreach (var project in projects)
        {
            var dashboard = await query.GetProjectDashboardAsync(project.Id, cancellationToken);
            var linesForProject = budgetLines.Where(l => l.ProjectTagId == project.Id).ToArray();
            projectSnapshots.Add(new JObject
            {
                ["id"] = project.Id,
                ["code"] = project.Code,
                ["name"] = project.Name,
                ["stage"] = project.Stage.ToString(),
                ["customerName"] = ToJsonString(project.CustomerName),
                ["externalContractNo"] = ToJsonString(project.ExternalContractNo),
                ["contractAmount"] = ToJsonNumber(project.ContractAmount),
                ["spendingCap"] = ToJsonNumber(project.SpendingCap),
                ["budgetLineCount"] = linesForProject.Length,
                ["lockedBudgetLineCount"] = linesForProject.Count(l => l.LockedAtUtc is not null),
                ["budgetBaseline"] = ToJsonNumber(dashboard.BudgetBaseline),
                ["budgetForecast"] = ToJsonNumber(dashboard.BudgetForecast),
                ["recognizedRevenue"] = ToJsonNumber(dashboard.RecognizedRevenue),
                ["actualCost"] = ToJsonNumber(dashboard.ActualCost),
                ["pendingDraftCost"] = ToJsonNumber(dashboard.PendingDraftCost)
            });
        }

        var voucherSnapshots = new JArray();
        foreach (var voucher in vouchers)
        {
            var debitTotal = voucher.Entries.Where(e => e.Direction == EntryDirection.Debit).Sum(e => e.Amount);
            var creditTotal = voucher.Entries.Where(e => e.Direction == EntryDirection.Credit).Sum(e => e.Amount);
            var accountCodes = voucher.Entries
                .Select(e => e.Account.Code)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToArray();
            var primaryProjectId = voucher.Entries.Select(e => e.ProjectTagId).FirstOrDefault(id => id.HasValue);
            var debitCounterparty = voucher.Entries
                .Where(e => e.Direction == EntryDirection.Debit)
                .Select(e => e.Counterparty)
                .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
            var creditCounterparty = voucher.Entries
                .Where(e => e.Direction == EntryDirection.Credit)
                .Select(e => e.Counterparty)
                .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
            var primaryCounterparty = debitCounterparty ?? creditCounterparty;
            var primaryInvoiceNo = voucher.Entries.Select(e => e.InvoiceNo).FirstOrDefault(i => !string.IsNullOrWhiteSpace(i));

            voucherSnapshots.Add(new JObject
            {
                ["id"] = voucher.Id,
                ["wordNo"] = voucher.WordNo,
                ["voucherDate"] = voucher.VoucherDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["summary"] = voucher.Summary,
                ["status"] = voucher.Status.ToString(),
                ["sourceType"] = voucher.SourceType.ToString(),
                ["projectCode"] = ToJsonString(primaryProjectId.HasValue && projectCodeById.TryGetValue(primaryProjectId.Value, out var pCode) ? pCode : null),
                ["counterparty"] = ToJsonString(primaryCounterparty),
                ["debitCounterparty"] = ToJsonString(debitCounterparty),
                ["creditCounterparty"] = ToJsonString(creditCounterparty),
                ["invoiceNo"] = ToJsonString(primaryInvoiceNo),
                ["totalDebit"] = ToJsonNumber(debitTotal),
                ["totalCredit"] = ToJsonNumber(creditTotal),
                ["accountCodes"] = JArray.FromObject(accountCodes)
            });
        }

        var budgetLineSnapshots = new JArray();
        foreach (var line in budgetLines)
        {
            budgetLineSnapshots.Add(new JObject
            {
                ["id"] = line.Id,
                ["projectTagId"] = line.ProjectTagId,
                ["projectCode"] = ToJsonString(projectCodeById.TryGetValue(line.ProjectTagId, out var code) ? code : null),
                ["category"] = line.Category.ToString(),
                ["itemName"] = line.ItemName,
                ["plannedQuantity"] = ToJsonNumber(line.PlannedQuantity),
                ["plannedUnitPrice"] = ToJsonNumber(line.PlannedUnitPrice),
                ["plannedAmount"] = ToJsonNumber(line.PlannedAmount),
                ["locked"] = line.LockedAtUtc is not null
            });
        }

        var assetSnapshots = new JArray();
        foreach (var asset in assets)
        {
            assetSnapshots.Add(new JObject
            {
                ["id"] = asset.Id,
                ["name"] = asset.Name,
                ["specOrSerial"] = ToJsonString(asset.SpecOrSerial),
                ["quantity"] = asset.Quantity,
                ["unitCost"] = ToJsonNumber(asset.UnitCost),
                ["state"] = asset.State.ToString(),
                ["projectCode"] = ToJsonString(asset.ProjectTagId.HasValue && projectCodeById.TryGetValue(asset.ProjectTagId.Value, out var code) ? code : null)
            });
        }

        var resolutions = new JArray();
        for (var i = 0; i < proposedApprovals.Count; i++)
        {
            var proposal = proposedApprovals[i];
            var resolutionOutcome = i < approvedTools.Count
                ? "Approved"
                : rejectedTools.Contains(proposal.ToolName, StringComparer.Ordinal)
                    ? "Rejected"
                    : "Deferred";
            resolutions.Add(new JObject
            {
                ["callId"] = proposal.CallId,
                ["toolName"] = proposal.ToolName,
                ["outcome"] = resolutionOutcome
            });
        }

        return new JObject
        {
            ["outcome"] = outcomeLabel,
            ["approvalPolicy"] = approvalPolicy,
            ["approvalTriggered"] = proposedApprovals.Count > 0,
            ["approvedWrites"] = approvedTools.Count,
            ["rejectedWrites"] = rejectedTools.Count,
            ["deferredWrites"] = deferredTools.Count,
            ["proposedApprovals"] = JArray.FromObject(proposedApprovals.Select(p => new
            {
                callId = p.CallId,
                toolName = p.ToolName,
                arguments = p.Arguments
            }).ToArray()),
            ["resolutions"] = resolutions,
            ["approvedTools"] = JArray.FromObject(approvedTools.ToArray()),
            ["rejectedTools"] = JArray.FromObject(rejectedTools.ToArray()),
            ["deferredTools"] = JArray.FromObject(deferredTools.ToArray()),
            ["toolsUsed"] = JArray.FromObject(toolsUsed.ToArray()),
            ["toolCallCount"] = toolCallCount,
            ["enabledTools"] = JArray.FromObject(enabledTools.ToArray()),
            ["currentProjectTagId"] = ToJsonInt(currentProjectTagId),
            ["currentProjectCode"] = ToJsonString(currentProjectCode),
            ["database"] = new JObject
            {
                ["projectCount"] = projects.Count,
                ["voucherCount"] = vouchers.Count,
                ["draftVoucherCount"] = vouchers.Count(v => v.Status == VoucherStatus.Draft),
                ["aiDraftVoucherCount"] = vouchers.Count(v => v.SourceType == VoucherSourceType.AiDraft),
                ["postedVoucherCount"] = vouchers.Count(v => v.Status == VoucherStatus.Posted),
                ["reversedVoucherCount"] = vouchers.Count(v => v.Status == VoucherStatus.Reversed),
                ["budgetLineCount"] = budgetLines.Count,
                ["lockedBudgetLineCount"] = budgetLines.Count(l => l.LockedAtUtc is not null),
                ["budgetRevisionCount"] = budgetRevisionCount,
                ["assetCount"] = assets.Count,
                ["projects"] = projectSnapshots,
                ["vouchers"] = voucherSnapshots,
                ["budgetLines"] = budgetLineSnapshots,
                ["assets"] = assetSnapshots
            }
        };
    }

    private static JToken ToJsonString(string? value) =>
        value is null ? JValue.CreateNull() : new JValue(value);

    private static JToken ToJsonInt(int? value) =>
        value.HasValue ? new JValue(value.Value) : JValue.CreateNull();

    private static JToken ToJsonNumber(decimal? value) =>
        value.HasValue ? ToJsonNumber(value.Value) : JValue.CreateNull();

    private static JToken ToJsonNumber(decimal value)
    {
        var normalized = decimal.Parse(value.ToString("0.############################", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        if (normalized == Math.Truncate(normalized) && normalized is >= long.MinValue and <= long.MaxValue)
        {
            return new JValue((long)normalized);
        }

        return new JValue(normalized);
    }
}
