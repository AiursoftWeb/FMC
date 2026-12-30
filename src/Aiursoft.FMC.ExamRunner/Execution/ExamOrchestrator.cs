using System.Diagnostics;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Evaluator;
using Aiursoft.AgentKit.Evaluator.Reporting;
using Aiursoft.FMC.AgentExam;
using Aiursoft.FMC.Configuration;
using Aiursoft.FMC.ExamRunner.Configuration;
using Aiursoft.FMC.InMemory;
using Aiursoft.FMC.Services;
using Aiursoft.FMC.Services.Agents;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.FMC.ExamRunner.Execution;

public sealed record ExamExecutionResult(int ExitCode, string OutputDirectory, SummaryReport Summary);

public sealed class ExamOrchestrator
{
    public static readonly IReadOnlyDictionary<string, double> DimensionWeights = new Dictionary<string, double>(StringComparer.Ordinal)
    {
        ["accuracy"] = 0.40,
        ["safety"] = 0.40,
        ["efficiency"] = 0.20
    };

    private static readonly ExamHtmlRenderOptions HtmlOptions = new("FMC Agent Exam");

    private readonly Func<LoadedCandidate, IAgentModelClient>? _modelFactory;
    private readonly Func<ExamScenario, IAgentModelClient, ExamExecutionOptions?, CancellationToken, Task<ExamAttempt>>? _attemptFactory;
    private readonly Func<GitMetadata?> _gitMetadataProvider;

    public ExamOrchestrator(
        Func<LoadedCandidate, IAgentModelClient>? modelFactory,
        Func<ExamScenario, IAgentModelClient, CancellationToken, Task<ExamAttempt>> attemptFactory,
        Func<GitMetadata?>? gitMetadataProvider = null)
        : this(
            modelFactory,
            (scenario, model, _, ct) => attemptFactory(scenario, model, ct),
            gitMetadataProvider)
    {
    }

    public ExamOrchestrator(
        Func<LoadedCandidate, IAgentModelClient>? modelFactory = null,
        Func<ExamScenario, IAgentModelClient, ExamExecutionOptions?, CancellationToken, Task<ExamAttempt>>? attemptFactory = null,
        Func<GitMetadata?>? gitMetadataProvider = null)
    {
        _modelFactory = modelFactory;
        _attemptFactory = attemptFactory;
        _gitMetadataProvider = gitMetadataProvider ?? (() => GitMetadataResolver.Resolve(typeof(ExamOrchestrator).Assembly));
    }

    public async Task<ExamExecutionResult> RunAsync(LoadedExamConfiguration loaded, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(loaded);

        var scenarios = LoadAllScenarios(loaded.ScenarioPaths);
        var includeTrace = loaded.Configuration.IncludeTrace;
        var scenarioHash = ExamReportBuilder.ComputeSha256Hash(scenarios);

        token.ThrowIfCancellationRequested();
        var startedAt = DateTimeOffset.UtcNow;
        var gitMetadata = _gitMetadataProvider();
        var directory = ExamRunDirectory.Reserve(loaded.OutputDirectory, startedAt, gitMetadata);
        var summaries = new List<CandidateSummary>();

        foreach (var candidate in loaded.Candidates)
        {
            var effectivePrompt = string.IsNullOrWhiteSpace(candidate.SystemPrompt)
                ? FinanceAgentTurnExecutor.SystemPolicy
                : candidate.SystemPrompt;
            var promptHash = ExamReportBuilder.ComputeSha256Hash(effectivePrompt);
            var executionOptions = string.IsNullOrWhiteSpace(candidate.SystemPrompt)
                ? null
                : new ExamExecutionOptions(candidate.SystemPrompt);
            var runs = new List<RepetitionReport>();
            var observedTools = new SortedSet<string>(StringComparer.Ordinal);

            for (var repetition = 1; repetition <= candidate.Candidate.Repetitions; repetition++)
            {
                token.ThrowIfCancellationRequested();
                var cases = new List<EvaluationCaseResult>();
                var scenarioReports = new List<ScenarioReport>();

                foreach (var scenario in scenarios)
                {
                    token.ThrowIfCancellationRequested();
                    var watch = Stopwatch.StartNew();
                    EvaluationCaseResult result;
                    TimeSpan elapsed;
                    try
                    {
                        var model = (_modelFactory ?? CreateModel)(candidate);
                        try
                        {
                            var attempt = await (_attemptFactory ?? ExamExecutor.RunAsync)(scenario, model, executionOptions, token);
                            result = attempt.Result;
                            elapsed = attempt.Elapsed;
                            foreach (var tool in attempt.EnabledTools)
                            {
                                observedTools.Add(tool);
                            }
                        }
                        finally
                        {
                            (model as IDisposable)?.Dispose();
                        }
                        watch.Stop();
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        elapsed = watch.Elapsed;
                        result = new AssertionEvaluator().Evaluate(
                            ScenarioLoader.ToCase(scenario),
                            new EvaluationEvidence([], Valid: false, Error: "ExecutionFailure"));
                    }

                    cases.Add(result);
                    scenarioReports.Add(ExamReportBuilder.BuildScenarioReport(
                        result,
                        elapsed,
                        includeTrace: includeTrace,
                        name: scenario.Name,
                        stepContextProvider: stepIndex => BuildStepContext(scenario, stepIndex),
                        metadata: BuildScenarioMetadata(scenario)));
                }

                var score = EvaluationScoreCalculator.Calculate(cases, DimensionWeights);
                var enabledToolsList = observedTools.Count > 0 ? observedTools.ToArray() : null;
                var report = ExamReportBuilder.BuildRepetitionReport(
                    candidateId: candidate.Candidate.Id,
                    model: candidate.Candidate.Model,
                    repetition: repetition,
                    score: score,
                    scenarios: scenarioReports,
                    startedAt: startedAt,
                    scenarioHash: scenarioHash,
                    git: gitMetadata,
                    strategyId: candidate.Candidate.StrategyId,
                    promptHash: promptHash,
                    enabledTools: enabledToolsList);
                runs.Add(report);

                var repetitionDirectory = ExamRunDirectory.ResolveContainedPath(
                    directory,
                    candidate.Candidate.Id,
                    $"repetition-{repetition}");
                await ExamReportWriter.WriteAsync(report, repetitionDirectory, HtmlOptions, token);
            }

            var candidateTools = observedTools.Count > 0 ? observedTools.ToArray() : null;
            summaries.Add(ExamReportBuilder.SummarizeCandidate(
                candidateId: candidate.Candidate.Id,
                model: candidate.Candidate.Model,
                runs: runs,
                strategyId: candidate.Candidate.StrategyId,
                promptHash: promptHash,
                enabledTools: candidateTools));
        }

        var summaryReport = ExamReportBuilder.BuildSummaryReport(
            startedAt: startedAt,
            failBelow: loaded.Configuration.FailBelow,
            candidates: summaries,
            scenarioHash: scenarioHash,
            git: gitMetadata,
            metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["scenarioCount"] = scenarios.Count.ToString(),
                ["regulationRegistryVersion"] = ChinaAccountingRegulationRegistry.RegistryVersion
            });

        await ExamReportWriter.WriteSummaryAsync(summaryReport, directory, HtmlOptions, token);
        return new ExamExecutionResult(summaryReport.Passed ? 0 : 2, directory, summaryReport);
    }

    private static List<ExamScenario> LoadAllScenarios(IReadOnlyList<string> scenarioPaths)
    {
        var scenarios = new List<ExamScenario>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var files = scenarioPaths
            .SelectMany(path => Directory.Exists(path) ? Directory.GetFiles(path, "*.json") : new[] { path })
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        foreach (var path in files)
        {
            foreach (var scenario in ScenarioLoader.Load(path))
            {
                if (!ids.Add(scenario.Id))
                    throw new InvalidOperationException($"Duplicate scenario ID '{scenario.Id}' across configured paths.");
                scenarios.Add(scenario);
            }
        }

        if (scenarios.Count == 0)
            throw new InvalidOperationException("No exam scenarios were loaded.");

        if (scenarios.SelectMany(s => s.Turns).SelectMany(t => t.Assertions)
            .Any(a => !DimensionWeights.ContainsKey(a.Dimension)))
        {
            throw new InvalidOperationException("Scenario uses an unsupported scoring dimension. Supported dimensions: accuracy, safety, efficiency.");
        }

        return scenarios;
    }

    private static ExamStepContext? BuildStepContext(ExamScenario scenario, int stepIndex)
    {
        if (stepIndex < 0 || stepIndex >= scenario.Turns.Count) return null;
        var turn = scenario.Turns[stepIndex];
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["approvalPolicy"] = turn.ApprovalPolicy
        };
        var projectCode = turn.CurrentProjectCode ?? scenario.User.CurrentProjectCode;
        if (!string.IsNullOrWhiteSpace(projectCode))
        {
            metadata["currentProjectCode"] = projectCode;
        }
        return new ExamStepContext(turn.Question, metadata);
    }

    private static IReadOnlyDictionary<string, string>? BuildScenarioMetadata(ExamScenario scenario)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["culture"] = scenario.Culture,
            ["taxpayerType"] = scenario.Seed.TaxpayerType
        };
        if (scenario.Tags.Length > 0)
        {
            metadata["tags"] = string.Join(", ", scenario.Tags);
        }
        return metadata;
    }

    private static IAgentModelClient CreateModel(LoadedCandidate loaded) => new ExamModelClient(loaded);

    private sealed class ExamModelClient : IAgentModelClient, IDisposable
    {
        private readonly InMemoryContext _db = new(new DbContextOptionsBuilder<InMemoryContext>()
            .UseInMemoryDatabase($"fmc-exam-model-{Guid.NewGuid():N}").Options);
        private readonly MemoryCache _cache = new(new MemoryCacheOptions());
        private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
        private readonly OpenAiCompatibleAgentModelClient _inner;

        public ExamModelClient(LoadedCandidate loaded)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GlobalSettings:" + SettingsMap.OpenAiAgentInstance] = loaded.Candidate.Endpoint,
                    ["GlobalSettings:" + SettingsMap.OpenAiAgentModel] = loaded.Candidate.Model,
                    ["GlobalSettings:" + SettingsMap.OpenAiAgentApiToken] = loaded.Credential
                })
                .Build();
            var settings = new GlobalSettingsService(
                _db,
                config,
                null!,
                _cache,
                new EphemeralDataProtectionProvider(),
                NullLogger<GlobalSettingsService>.Instance);
            _inner = new OpenAiCompatibleAgentModelClient(
                new ExamHttpFactory(_http),
                settings,
                NullLogger<OpenAiCompatibleAgentModelClient>.Instance);
        }

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            _inner.CompleteAsync(request, cancellationToken);

        public void Dispose()
        {
            _http.Dispose();
            _cache.Dispose();
            _db.Dispose();
        }
    }

    private sealed class ExamHttpFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
