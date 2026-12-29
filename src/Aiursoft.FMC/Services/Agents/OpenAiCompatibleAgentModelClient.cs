using System.Net.Http.Headers;
using System.Text;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Messages;
using Aiursoft.FMC.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace Aiursoft.FMC.Services.Agents;

public sealed class AgentModelClientException(string? message = null) : Exception(message ?? "Agent model request failed.");

public sealed class OpenAiCompatibleAgentModelClient(
    IHttpClientFactory httpClientFactory,
    GlobalSettingsService settings,
    ILogger<OpenAiCompatibleAgentModelClient> logger) : IAgentModelClient
{
    public const string HttpClientName = "FmcAgentModel";

    public static string NormalizeChatCompletionsEndpoint(string endpoint)
    {
        var trimmed = endpoint.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return trimmed;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(uri)
            {
                Path = path + "/chat/completions"
            };
            return builder.Uri.ToString();
        }

        return trimmed;
    }

    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        ContractResolver = new DefaultContractResolver { NamingStrategy = new SnakeCaseNamingStrategy() },
        NullValueHandling = NullValueHandling.Ignore
    };

    public async ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken)
    {
        var model = (await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentModel)).Trim();
        var rawEndpoint = (await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentInstance)).Trim();
        var endpoint = NormalizeChatCompletionsEndpoint(rawEndpoint);
        var token = await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentApiToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(model))
        {
            logger.LogWarning("FMC agent request rejected: endpoint or model is not configured.");
            throw new AgentModelClientException("Agent endpoint or model is not configured.");
        }

        var authority = uri.GetLeftPart(UriPartial.Authority);
        try
        {
            var wireTools = request.Tools.Count == 0 ? null : request.Tools.Select(ToWireTool).ToArray();
            var payload = new ChatRequest(model, request.Transcript.SelectMany(ToWireMessages).ToArray(), wireTools);
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint);
            httpReq.Content = new StringContent(JsonConvert.SerializeObject(payload, JsonSettings), Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(token))
            {
                httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(httpReq, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw Fail("HttpStatus", authority, model, statusCode: (int)response.StatusCode);
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            ChatResponse? parsed;
            try
            {
                parsed = JsonConvert.DeserializeObject<ChatResponse>(body, JsonSettings);
            }
            catch (Exception ex)
            {
                throw Fail("InvalidJson", authority, model, ex.GetType().Name);
            }

            var choice = parsed?.Choices?.FirstOrDefault() ?? throw Fail("MissingChoice", authority, model);
            if (choice.Message is null)
            {
                throw Fail("MissingMessage", authority, model);
            }

            var blocks = new List<AgentContentBlock>();
            if (!string.IsNullOrEmpty(choice.Message.Content))
            {
                blocks.Add(new TextBlock(choice.Message.Content));
            }

            foreach (var call in choice.Message.ToolCalls ?? [])
            {
                if (string.IsNullOrWhiteSpace(call.Id) || string.IsNullOrWhiteSpace(call.Function.Name))
                {
                    throw Fail("InvalidToolCall", authority, model);
                }

                JToken args;
                try
                {
                    args = JToken.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments) ? "{}" : call.Function.Arguments);
                }
                catch (Exception ex)
                {
                    throw Fail("InvalidToolArguments", authority, model, ex.GetType().Name);
                }

                if (args is not JObject)
                {
                    throw Fail("InvalidToolArguments", authority, model);
                }

                blocks.Add(new ToolCallBlock(new ToolCall(call.Id, call.Function.Name, args)));
            }

            var finishReason = choice.FinishReason switch
            {
                "tool_calls" => AgentFinishReason.ToolCalls,
                "length" => AgentFinishReason.Length,
                "refusal" or "content_filter" => AgentFinishReason.Refusal,
                "stop" or null => AgentFinishReason.Stop,
                _ => throw Fail("UnsupportedFinishReason", authority, model)
            };

            return new AgentModelResponse(blocks, finishReason);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AgentModelClientException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Fail("TransportOrResponseProcessing", authority, model, ex.GetType().Name);
        }
    }

    private AgentModelClientException Fail(string kind, string authority, string model, string? errorType = null, int? statusCode = null)
    {
        logger.LogWarning(
            "FMC agent model call failed ({Kind}). StatusCode: {StatusCode}; ErrorType: {ErrorType}; Endpoint: {Authority}; Model: {Model}.",
            kind, statusCode, errorType, authority, model);
        return new AgentModelClientException();
    }

    private static IEnumerable<ChatMessage> ToWireMessages(TranscriptMessage message)
    {
        if (message.Role == TranscriptRole.Tool)
        {
            foreach (var result in message.ToolResults)
            {
                yield return new ChatMessage(
                    "tool",
                    result.Output?.ToString(Formatting.None) ?? result.Error ?? string.Empty,
                    ToolCallId: result.CallId);
            }
            yield break;
        }

        var text = string.Concat(message.Content.OfType<TextBlock>().Select(x => x.Text));
        yield return message.Role switch
        {
            TranscriptRole.System => new("system", text),
            TranscriptRole.User => new("user", text),
            TranscriptRole.Assistant => new("assistant", text,
                message.ToolCalls.Count == 0 ? null : message.ToolCalls.Select(ToWireCall).ToArray()),
            _ => throw new AgentModelClientException()
        };
    }

    private static WireToolCall ToWireCall(ToolCall call) =>
        new(call.Id, new(call.Name, call.Arguments.ToString(Formatting.None)));

    private static WireTool ToWireTool(ToolDefinition tool) =>
        new("function", new(tool.Name, tool.Description, tool.InputSchema.DeepClone()));

    // ReSharper disable NotAccessedPositionalProperty.Local
    private sealed record ChatRequest(string Model, IReadOnlyList<ChatMessage> Messages, IReadOnlyList<WireTool>? Tools, bool Stream = false, int MaxTokens = 2048);
    private sealed record ChatMessage(string Role, string? Content, IReadOnlyList<WireToolCall>? ToolCalls = null, string? ToolCallId = null);
    private sealed record WireTool(string Type, WireFunction Function);
    private sealed record WireFunction(string Name, string Description, JToken Parameters);
    private sealed record WireToolCall(string Id, WireFunctionCall Function, string Type = "function");
    // ReSharper restore NotAccessedPositionalProperty.Local
    private sealed record WireFunctionCall(string Name, string Arguments);
    private sealed record ChatResponse(List<Choice>? Choices);
    private sealed record Choice(ChoiceMessage? Message, string? FinishReason);
    private sealed record ChoiceMessage(string? Content, List<WireToolCall>? ToolCalls);
}
