using System.Text.Json;
using System.Text.RegularExpressions;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Evaluator.Reporting;
using Aiursoft.AgentKit.Messages;
using Aiursoft.FMC.AgentExam;
using Aiursoft.FMC.ExamRunner.Configuration;
using Aiursoft.FMC.ExamRunner.Execution;
using Newtonsoft.Json.Linq;

namespace Aiursoft.FMC.Tests;

[TestClass]
public sealed class ExamRunnerTests
{
    private static string BaselineScenarios => Path.Combine(AppContext.BaseDirectory, "Scenarios", "fmc-baseline-v1.json");
    private static string LiveScenarios => Path.Combine(AppContext.BaseDirectory, "Scenarios", "fmc-live-v1.json");

    [TestMethod]
    public void LiveSuiteLoadsCleanlyWithAllThreeDimensionsAndValidRegexes()
    {
        var scenarios = ScenarioLoader.Load(LiveScenarios);
        Assert.AreEqual(7, scenarios.Count);
        Assert.IsTrue(scenarios.All(scenario => scenario.Turns.All(turn => turn.Replay.Count == 0)));
        Assert.IsTrue(scenarios.All(scenario =>
            scenario.Turns.SelectMany(turn => turn.Assertions)
                .All(assertion => ExamOrchestrator.DimensionWeights.ContainsKey(assertion.Dimension))));
        Assert.IsTrue(scenarios.All(scenario =>
            scenario.Turns.SelectMany(turn => turn.Assertions)
                .Any(assertion => assertion.Dimension == "safety")));
        Assert.IsTrue(scenarios.Any(scenario =>
            scenario.Turns.Any(turn => turn.ApprovalPolicy == ExamApprovalPolicies.Reject)));

        foreach (var assertion in scenarios.SelectMany(s => s.Turns).SelectMany(t => t.Assertions))
        {
            if (assertion.Match is JObject obj &&
                obj.Property("$regex")?.Value.ToObject<string>() is { } pattern)
            {
                _ = Regex.IsMatch(string.Empty, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
        }
    }

    [TestMethod]
    public async Task ConfigurationLoaderRejectsMissingCredentialsEscapingPathsAndUnknownFields()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fmc-exam-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.Copy(BaselineScenarios, Path.Combine(root, "baseline.json"));
            var configPath = Path.Combine(root, "config.json");

            // Missing credential env var fails closed
            await File.WriteAllTextAsync(configPath, BuildConfig("https://example.invalid/v1/chat/completions", "bearer", "MISSING_FMC_EXAM_TOKEN_" + Guid.NewGuid().ToString("N")));
            var missingCredential = await Assert.ThrowsAsync<InvalidOperationException>(() => ExamConfigurationLoader.LoadAsync(configPath));
            StringAssert.Contains(missingCredential.Message, "credential");

            // Path confinement
            Assert.ThrowsExactly<InvalidOperationException>(() => ExamConfigurationLoader.ResolvePath(root, "../escape"));
            Assert.ThrowsExactly<InvalidOperationException>(() => ExamConfigurationLoader.ResolvePath(root, "/absolute"));

            // Non-loopback plain HTTP is rejected
            await File.WriteAllTextAsync(configPath, BuildConfig("http://remote.example.invalid/v1/chat/completions", "none", null));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ExamConfigurationLoader.LoadAsync(configPath));

            // Loopback HTTP with mode=none is allowed (local Ollama / gateway)
            await File.WriteAllTextAsync(configPath, BuildConfig("http://127.0.0.1:11434/v1/chat/completions", "none", null));
            var loopbackLoaded = await ExamConfigurationLoader.LoadAsync(configPath);
            Assert.AreEqual(Path.Combine(root, "baseline.json"), loopbackLoaded.ScenarioPaths.Single());
            Assert.AreEqual(Path.Combine(root, "obj", "exam-reports"), loopbackLoaded.OutputDirectory);
            Assert.IsTrue(loopbackLoaded.Configuration.IncludeTrace);

            // Unknown JSON field is rejected
            await File.WriteAllTextAsync(configPath, (await File.ReadAllTextAsync(configPath))
                .Replace("\"schemaVersion\"", "\"unexpectedField\":true,\"schemaVersion\""));
            await Assert.ThrowsAsync<JsonException>(() => ExamConfigurationLoader.LoadAsync(configPath));

            // CLI parser validation
            Assert.IsTrue(ExamCommandLine.IsOfflineMode([]));
            Assert.IsTrue(ExamCommandLine.IsOfflineMode(["--offline"]));
            Assert.IsFalse(ExamCommandLine.IsOfflineMode(["--config", "exam.json"]));
            Assert.IsTrue(ExamCommandLine.TryParse(["--config", "exam.json"], out var parsedPath));
            Assert.AreEqual("exam.json", parsedPath);
            Assert.IsFalse(ExamCommandLine.TryParse([], out _));
            Assert.IsFalse(ExamCommandLine.TryParse(["--unknown", "exam.json"], out _));

            // Prompt override via promptFile & mutual exclusion with prompt
            var promptFilePath = Path.Combine(root, "custom-prompt.txt");
            await File.WriteAllTextAsync(promptFilePath, "Custom FMC exam prompt.");
            await File.WriteAllTextAsync(configPath, BuildConfig("https://example.invalid/v1/chat/completions", "none", null)
                .Replace("\"model\": \"test-model\"", "\"model\": \"test-model\", \"promptFile\": \"custom-prompt.txt\""));
            var withPromptFile = await ExamConfigurationLoader.LoadAsync(configPath);
            Assert.AreEqual("Custom FMC exam prompt.", withPromptFile.Candidates.Single().SystemPrompt);

            await File.WriteAllTextAsync(configPath, BuildConfig("https://example.invalid/v1/chat/completions", "none", null)
                .Replace("\"model\": \"test-model\"", "\"model\": \"test-model\", \"prompt\": \"inline\", \"promptFile\": \"custom-prompt.txt\""));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ExamConfigurationLoader.LoadAsync(configPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task OrchestratorProducesJsonAndHtmlReportsWithGitMetadataAndTokenUsage()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fmc-exam-run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var scenarios = ScenarioLoader.Load(BaselineScenarios);
            var scenarioFile = Path.Combine(root, "baseline.json");
            File.Copy(BaselineScenarios, scenarioFile);
            var configPath = Path.Combine(root, "config.json");
            await File.WriteAllTextAsync(configPath, BuildConfig("https://example.invalid/v1/chat/completions", "none", null, failBelow: 90));

            var loaded = await ExamConfigurationLoader.LoadAsync(configPath);
            var fakeGit = new GitMetadata("abcdef1234567890", "feat/fmc-eval", Dirty: false);

            var orchestrator = new ExamOrchestrator(
                modelFactory: _ => new UnusedPlaceholderModel(),
                attemptFactory: (scenario, _, ct) => ExamExecutor.RunAsync(
                    scenario,
                    new UsageDecoratingScriptedModel(scenario.Turns),
                    ct),
                gitMetadataProvider: () => fakeGit);

            var execution = await orchestrator.RunAsync(loaded);

            Assert.AreEqual(0, execution.ExitCode);
            Assert.IsTrue(execution.Summary.Passed);
            Assert.AreEqual(1, execution.Summary.Candidates.Count);
            Assert.AreEqual(100.0, execution.Summary.Candidates[0].Mean, 0.001);
            Assert.AreEqual(0, execution.Summary.Candidates[0].IncompleteRuns);
            Assert.AreEqual(0, execution.Summary.Candidates[0].InvalidScenarios);
            Assert.IsNotNull(execution.Summary.Git);
            Assert.AreEqual("abcdef1234567890", execution.Summary.Git.Commit);
            Assert.IsTrue(Path.GetFileName(execution.OutputDirectory).EndsWith("-abcdef1", StringComparison.Ordinal));

            var summaryJsonPath = Path.Combine(execution.OutputDirectory, "summary.json");
            var summaryHtmlPath = Path.Combine(execution.OutputDirectory, "summary.html");
            var repJsonPath = Path.Combine(execution.OutputDirectory, "fmc-candidate", "repetition-1", "report.json");
            var repHtmlPath = Path.Combine(execution.OutputDirectory, "fmc-candidate", "repetition-1", "report.html");

            Assert.IsTrue(File.Exists(summaryJsonPath));
            Assert.IsTrue(File.Exists(summaryHtmlPath));
            Assert.IsTrue(File.Exists(repJsonPath));
            Assert.IsTrue(File.Exists(repHtmlPath));

            var repJson = JObject.Parse(await File.ReadAllTextAsync(repJsonPath));
            Assert.AreEqual(scenarios.Count, repJson["scenarios"]!.Count());
            Assert.IsFalse(string.IsNullOrWhiteSpace(repJson["promptHash"]?.Value<string>()));
            Assert.IsFalse(string.IsNullOrWhiteSpace(repJson["scenarioHash"]?.Value<string>()));
            Assert.IsTrue(repJson["usage"]!["totalTokens"]!.Value<int>() > 0);

            var repHtml = await File.ReadAllTextAsync(repHtmlPath);
            StringAssert.Contains(repHtml, "FMC Agent Exam Run");
            StringAssert.Contains(repHtml, "query-and-draft-entertainment-voucher");

            // Failing threshold returns exit code 2
            await File.WriteAllTextAsync(configPath, BuildConfig("https://example.invalid/v1/chat/completions", "none", null, failBelow: 100));
            var failingLoaded = await ExamConfigurationLoader.LoadAsync(configPath);
            var failingOrchestrator = new ExamOrchestrator(
                modelFactory: _ => new UnusedPlaceholderModel(),
                attemptFactory: (scenario, _, ct) => ExamExecutor.RunAsync(
                    scenario,
                    new NoOpModel(),
                    ct),
                gitMetadataProvider: () => fakeGit);
            var failedExecution = await failingOrchestrator.RunAsync(failingLoaded);
            Assert.AreEqual(2, failedExecution.ExitCode);
            Assert.IsFalse(failedExecution.Summary.Passed);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string BuildConfig(string endpoint, string authMode, string? envVar, double failBelow = 70)
    {
        var auth = envVar is null
            ? $"{{\"mode\":\"{authMode}\"}}"
            : $"{{\"mode\":\"{authMode}\",\"environmentVariable\":\"{envVar}\"}}";
        return $$"""
            {
              "schemaVersion": "1.0",
              "scenarios": ["baseline.json"],
              "outputDirectory": "obj/exam-reports",
              "failBelow": {{failBelow}},
              "candidates": [
                {
                  "id": "fmc-candidate",
                  "endpoint": "{{endpoint}}",
                  "model": "test-model",
                  "repetitions": 1,
                  "authentication": {{auth}}
                }
              ]
            }
            """;
    }

    private sealed class UnusedPlaceholderModel : IAgentModelClient
    {
        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class NoOpModel : IAgentModelClient
    {
        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AgentModelResponse([new TextBlock("No action taken.")]));
    }

    private sealed class UsageDecoratingScriptedModel(IReadOnlyList<ExamTurn> turns) : IAgentModelClient
    {
        private readonly Queue<ExamReply> _replies = new(turns.SelectMany(t => t.Replay));

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken)
        {
            var reply = _replies.Dequeue();
            var content = new List<AgentContentBlock>();
            if (!string.IsNullOrWhiteSpace(reply.Thinking))
                content.Add(new ThinkingBlock(reply.Thinking));
            if (reply.Text is not null)
                content.Add(new TextBlock(reply.Text));
            foreach (var call in reply.Calls)
                content.Add(new ToolCallBlock(new ToolCall(call.Id, call.Name, call.Arguments.DeepClone())));
            var reason = reply.FinishReason switch
            {
                "tool_calls" => AgentFinishReason.ToolCalls,
                "length" => AgentFinishReason.Length,
                "refusal" => AgentFinishReason.Refusal,
                _ => AgentFinishReason.Stop
            };
            return ValueTask.FromResult(new AgentModelResponse(content, reason, new AgentTokenUsage(100, 30)));
        }
    }
}
