using Aiursoft.AgentKit.Evaluator;
using Aiursoft.FMC.AgentExam;
using Aiursoft.FMC.ExamRunner.Configuration;
using Aiursoft.FMC.ExamRunner.Execution;
using Newtonsoft.Json;

using var cancellation = new ConsoleCancellation();

if (ExamCommandLine.IsOfflineMode(args))
{
    return await RunOfflineBaselineAsync(cancellation.Token);
}

if (!ExamCommandLine.TryParse(args, out var configurationPath))
{
    Console.Error.WriteLine("Usage:");
    Console.Error.WriteLine("  dotnet run --project src/Aiursoft.FMC.ExamRunner -- --offline            # Run offline deterministic baseline scenarios");
    Console.Error.WriteLine("  dotnet run --project src/Aiursoft.FMC.ExamRunner -- --config <path>      # Run live evaluation against configured candidate model(s)");
    return 1;
}

try
{
    var configuration = await ExamConfigurationLoader.LoadAsync(configurationPath, cancellation.Token);
    var result = await new ExamOrchestrator().RunAsync(configuration, cancellation.Token);
    Console.WriteLine($"FMC agent exam reports: {result.OutputDirectory}");
    foreach (var candidate in result.Summary.Candidates)
    {
        Console.WriteLine($"  Candidate '{candidate.Id}' ({candidate.Model}): mean={candidate.Mean:F2}, incomplete={candidate.IncompleteRuns}, invalidScenarios={candidate.InvalidScenarios}");
    }
    Console.WriteLine($"Overall passed: {result.Summary.Passed} (threshold: {result.Summary.FailBelow:F1})");
    return result.ExitCode;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("FMC agent exam was cancelled.");
    return 1;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"FMC agent exam failed: {exception.GetType().Name}: {exception.Message}");
    return 1;
}

static async Task<int> RunOfflineBaselineAsync(CancellationToken cancellationToken)
{
    try
    {
        var baselinePath = Path.Combine(AppContext.BaseDirectory, "Scenarios", "fmc-baseline-v1.json");
        var scenarios = ScenarioLoader.Load(baselinePath);
        var results = new List<EvaluationCaseResult>(scenarios.Count);
        foreach (var scenario in scenarios)
        {
            var attempt = await ExamExecutor.RunAsync(scenario, model: null, cancellationToken);
            results.Add(attempt.Result);
            Console.Error.WriteLine(
                $"{attempt.Result.CaseId}: {(attempt.Result.Valid && attempt.Result.Passed ? "PASS" : "FAIL")} " +
                $"({attempt.Result.Assertions.Count(a => a.Matched)}/{attempt.Result.Assertions.Count} assertions, score={attempt.Result.Score:F1})");
        }

        Console.WriteLine(JsonConvert.SerializeObject(results, Formatting.Indented));
        return results.All(r => r.Valid && r.Passed) ? 0 : 1;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Offline FMC agent exam was cancelled.");
        return 1;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Offline FMC agent exam failed: {exception.GetType().Name}: {exception.Message}");
        return 1;
    }
}

public static class ExamCommandLine
{
    public static bool IsOfflineMode(string[] args) =>
        args.Length == 0 || (args.Length == 1 && string.Equals(args[0], "--offline", StringComparison.Ordinal));

    public static bool TryParse(string[] args, out string configurationPath)
    {
        configurationPath = string.Empty;
        if (args.Length != 2 || !string.Equals(args[0], "--config", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[1]))
        {
            return false;
        }

        configurationPath = args[1];
        return true;
    }
}

internal sealed class ConsoleCancellation : IDisposable
{
    private readonly CancellationTokenSource _source = new();

    public ConsoleCancellation() => Console.CancelKeyPress += OnCancelKeyPress;

    public CancellationToken Token => _source.Token;

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs eventArgs)
    {
        eventArgs.Cancel = true;
        _source.Cancel();
    }

    public void Dispose()
    {
        Console.CancelKeyPress -= OnCancelKeyPress;
        _source.Dispose();
    }
}
