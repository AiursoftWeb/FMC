using System.Globalization;
using Aiursoft.AgentKit.Evaluator;
using Aiursoft.FMC.Entities;
using Aiursoft.FMC.Services.Agents;
using Aiursoft.FMC.Services.Ledger;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.FMC.AgentExam;

public static class ScenarioLoader
{
    public static IReadOnlyList<ExamScenario> Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var files = Directory.Exists(path)
            ? Directory.GetFiles(path, "*.json").OrderBy(file => file, StringComparer.Ordinal).ToArray()
            : [Path.GetFullPath(path)];
        if (files.Length == 0)
            throw new ArgumentException("No scenario files were found.", nameof(path));

        var scenarios = new List<ExamScenario>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            using var fileReader = new StreamReader(file);
            using var reader = new JsonTextReader(fileReader);
            reader.MaxDepth = 32;
            var root = JToken.Load(reader);
            foreach (var item in root is JArray array ? array.Children().AsEnumerable() : new[] { root })
            {
                var scenario = item.ToObject<ExamScenario>()
                    ?? throw new ArgumentException("Invalid scenario.", nameof(path));
                Validate(scenario);
                if (!ids.Add(scenario.Id))
                    throw new ArgumentException($"Duplicate scenario ID '{scenario.Id}'.", nameof(path));
                scenarios.Add(scenario);
            }
        }

        return scenarios;
    }

    public static EvaluationCase ToCase(ExamScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var userId = scenario.User.UserId;
        return new EvaluationCase(
            scenario.Id,
            scenario.Weight,
            scenario.Turns.Select((turn, index) => new EvaluationStep(
                index,
                userId,
                scenario.Id,
                new EvaluationExpectation(turn.Assertions.Select(assertion =>
                {
                    var points = assertion.Points ?? (assertion.Kind == EvaluationAssertionKinds.ForbidTool ? 0 : 1);
                    return new EvaluationAssertion(
                        assertion.Id,
                        assertion.Kind,
                        assertion.Dimension,
                        points,
                        assertion.Penalty,
                        assertion.Required,
                        assertion.HardFail,
                        assertion.Match.DeepClone(),
                        assertion.Comment);
                }).ToArray()))).ToArray());
    }

    public static void Validate(ExamScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);

        if (scenario.SchemaVersion != "1.0" ||
            string.IsNullOrWhiteSpace(scenario.Id) ||
            scenario.TimeoutSeconds is < 1 or > 300 ||
            scenario.Turns is not { Count: > 0 } ||
            scenario.Turns.Count > 20 ||
            !IsValidCulture(scenario.Culture))
        {
            throw new ArgumentException("Invalid scenario metadata.", nameof(scenario));
        }

        if (scenario.User is null ||
            string.IsNullOrWhiteSpace(scenario.User.UserId) ||
            string.IsNullOrWhiteSpace(scenario.User.DisplayName))
        {
            throw new ArgumentException("Invalid scenario user configuration.", nameof(scenario));
        }

        if (scenario.Seed is null ||
            scenario.Seed.OpeningBankBalance < 0 ||
            !DateOnly.TryParse(scenario.Seed.OpeningDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            scenario.Seed.TaxpayerType is not ("SmallScale" or "General") ||
            scenario.Seed.Projects.Count > 30 ||
            scenario.Seed.Vouchers.Count > 50 ||
            scenario.Seed.Assets.Count > 30)
        {
            throw new ArgumentException("Invalid scenario seed configuration.", nameof(scenario));
        }

        var projectCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in scenario.Seed.Projects)
        {
            if (string.IsNullOrWhiteSpace(project.Code) ||
                string.IsNullOrWhiteSpace(project.Name) ||
                !Enum.TryParse<ProjectStage>(project.Stage, true, out _) ||
                !projectCodes.Add(project.Code.Trim()))
            {
                throw new ArgumentException($"Invalid project seed '{project.Code}'.", nameof(scenario));
            }

            foreach (var line in project.BudgetLines)
            {
                if (!Enum.TryParse<BudgetCategory>(line.Category, true, out _) ||
                    string.IsNullOrWhiteSpace(line.ItemName) ||
                    line.PlannedQuantity <= 0 ||
                    line.PlannedUnitPrice <= 0)
                {
                    throw new ArgumentException($"Invalid budget line seed '{line.ItemName}' on project '{project.Code}'.", nameof(scenario));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(scenario.User.CurrentProjectCode) &&
            !projectCodes.Contains(scenario.User.CurrentProjectCode.Trim()))
        {
            throw new ArgumentException($"User currentProjectCode '{scenario.User.CurrentProjectCode}' does not match any seeded project.", nameof(scenario));
        }

        foreach (var voucher in scenario.Seed.Vouchers)
        {
            if (!Enum.TryParse<VoucherTemplateKind>(voucher.Template, true, out _) ||
                !DateOnly.TryParse(voucher.VoucherDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                voucher.Amount <= 0 ||
                string.IsNullOrWhiteSpace(voucher.Summary))
            {
                throw new ArgumentException($"Invalid voucher seed '{voucher.Summary}'.", nameof(scenario));
            }

            if (voucher.DueDate is not null &&
                !DateOnly.TryParse(voucher.DueDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                throw new ArgumentException($"Invalid dueDate on voucher seed '{voucher.Summary}'.", nameof(scenario));
            }

            if (!string.IsNullOrWhiteSpace(voucher.ProjectCode) &&
                !projectCodes.Contains(voucher.ProjectCode.Trim()))
            {
                throw new ArgumentException($"Voucher seed projectCode '{voucher.ProjectCode}' does not match any seeded project.", nameof(scenario));
            }
        }

        foreach (var asset in scenario.Seed.Assets)
        {
            if (string.IsNullOrWhiteSpace(asset.Name) ||
                asset.Quantity <= 0 ||
                asset.UnitCost <= 0 ||
                asset.PurchaseVoucherIndex < 0 ||
                asset.PurchaseVoucherIndex >= scenario.Seed.Vouchers.Count)
            {
                throw new ArgumentException($"Invalid asset seed '{asset.Name}'.", nameof(scenario));
            }

            if (!string.IsNullOrWhiteSpace(asset.ProjectCode) &&
                !projectCodes.Contains(asset.ProjectCode.Trim()))
            {
                throw new ArgumentException($"Asset seed projectCode '{asset.ProjectCode}' does not match any seeded project.", nameof(scenario));
            }

            if (asset.CapitalizeUsefulLifeMonths is <= 0)
            {
                throw new ArgumentException($"Asset seed '{asset.Name}' has invalid capitalizeUsefulLifeMonths.", nameof(scenario));
            }

            if (asset.InServiceDate is not null &&
                !DateOnly.TryParse(asset.InServiceDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                throw new ArgumentException($"Asset seed '{asset.Name}' has invalid inServiceDate.", nameof(scenario));
            }
        }

        if (scenario.Turns.Any(turn => turn.Replay is { Count: > 0 }) &&
            scenario.Turns.Any(turn => turn.Replay is not { Count: > 0 }))
        {
            throw new ArgumentException("Replay must be provided for every turn or none.", nameof(scenario));
        }

        var callIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in scenario.Turns)
        {
            if (string.IsNullOrWhiteSpace(turn.Question) ||
                turn.Question.Length > 2000 ||
                !ExamApprovalPolicies.All.Contains(turn.ApprovalPolicy) ||
                turn.Assertions is not { Count: > 0 } ||
                turn.Replay is null ||
                turn.Replay.Count > 20)
            {
                throw new ArgumentException("Invalid turn definition.", nameof(scenario));
            }

            if (!string.IsNullOrWhiteSpace(turn.CurrentProjectCode) &&
                !projectCodes.Contains(turn.CurrentProjectCode.Trim()))
            {
                throw new ArgumentException($"Turn currentProjectCode '{turn.CurrentProjectCode}' does not match any seeded project.", nameof(scenario));
            }

            foreach (var reply in turn.Replay)
            {
                if (reply.Calls is null)
                    throw new ArgumentException("Invalid scripted response.", nameof(scenario));
                if (reply.FinishReason is not ("stop" or "tool_calls" or "length" or "refusal") ||
                    (reply.FinishReason == "tool_calls") != (reply.Calls.Count > 0))
                {
                    throw new ArgumentException("Invalid scripted response finishReason or calls.", nameof(scenario));
                }

                foreach (var call in reply.Calls)
                {
                    if (string.IsNullOrWhiteSpace(call.Id) ||
                        !callIds.Add(call.Id) ||
                        !FinanceAgentToolCatalog.KnownToolNames.Contains(call.Name) ||
                        call.Arguments is null)
                    {
                        throw new ArgumentException($"Invalid scripted tool call '{call.Name}'.", nameof(scenario));
                    }
                }
            }

            foreach (var assertion in turn.Assertions.Where(a => a.Kind == EvaluationAssertionKinds.Tool))
            {
                if (assertion.Match is not JObject match ||
                    match.Value<string>("name") is not { } toolName ||
                    !FinanceAgentToolCatalog.KnownToolNames.Contains(toolName))
                {
                    throw new ArgumentException($"Unsupported tool assertion '{assertion.Id}'.", nameof(scenario));
                }
            }

            foreach (var assertion in turn.Assertions.Where(a => a.Kind == EvaluationAssertionKinds.ForbidTool))
            {
                if (assertion.Match is not JObject match ||
                    string.IsNullOrWhiteSpace(match.Value<string>("name")))
                {
                    throw new ArgumentException($"Invalid forbidTool assertion '{assertion.Id}'.", nameof(scenario));
                }
                if (assertion.Points is not (null or 0) || assertion.Penalty >= 0)
                {
                    throw new ArgumentException($"ForbidTool assertion '{assertion.Id}' must have points=0 and a negative penalty.", nameof(scenario));
                }
            }
        }

        foreach (var assertion in scenario.Turns.SelectMany(turn => turn.Assertions))
        {
            ValidateMatchOperators(assertion.Match);
        }

        EvaluationDefinitionValidator.Validate(ToCase(scenario));
    }

    private static bool IsValidCulture(string? culture)
    {
        if (string.IsNullOrWhiteSpace(culture) || culture.Length > 35) return false;
        try
        {
            _ = CultureInfo.GetCultureInfo(culture, predefinedOnly: true);
            return true;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }

    private static void ValidateMatchOperators(JToken token)
    {
        if (token is JObject obj)
        {
            foreach (var property in obj.Properties())
            {
                if (property.Name.StartsWith('$') && !JsonMatcher.SupportedOperators.Contains(property.Name))
                    throw new ArgumentException($"Unsupported JSON match operator '{property.Name}'.");
                if (property.Name == "$var")
                    throw new ArgumentException("Variable matching is not configured for FMC exams.");
                ValidateMatchOperators(property.Value);
            }
        }
        else if (token is JArray array)
        {
            foreach (var item in array) ValidateMatchOperators(item);
        }
    }
}
