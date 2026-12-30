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

    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        ContractResolver = new DefaultContractResolver { NamingStrategy = new SnakeCaseNamingStrategy() },
        NullValueHandling = NullValueHandling.Ignore
    };

    private static readonly TimeSpan[] ConnectRetryDelays =
    [
        TimeSpan.FromMilliseconds(300),
        TimeSpan.FromMilliseconds(800)
    ];

    private Func<string, bool, CancellationToken, ValueTask>? _textDeltaObserver;

    public void ConfigureTextDeltaObserver(Func<string, bool, CancellationToken, ValueTask>? onTextDelta)
    {
        _textDeltaObserver = onTextDelta;
    }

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
        var streamRequested = _textDeltaObserver is not null;
        try
        {
            var wireTools = request.Tools.Count == 0 ? null : request.Tools.Select(ToWireTool).ToArray();
            var payload = new ChatRequest(model, request.Transcript.SelectMany(ToWireMessages).ToArray(), wireTools, Stream: streamRequested);
            var payloadJson = JsonConvert.SerializeObject(payload, JsonSettings);

            using var response = await SendWithConnectRetryAsync(
                endpoint,
                authority,
                model,
                token,
                payloadJson,
                streamRequested,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw Fail("HttpStatus", authority, model, statusCode: (int)response.StatusCode);
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                return await ReadSseResponseAsync(response, authority, model, cancellationToken);
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var parsedResponse = ParseJsonResponse(body, authority, model);
            if (_textDeltaObserver is not null && parsedResponse.FinishReason != AgentFinishReason.ToolCalls)
            {
                var fullText = string.Concat(parsedResponse.Content.OfType<TextBlock>().Select(x => x.Text));
                if (!string.IsNullOrEmpty(fullText))
                {
                    await _textDeltaObserver(fullText, true, cancellationToken);
                }
            }
            return parsedResponse;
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

    private async Task<HttpResponseMessage> SendWithConnectRetryAsync(
        string endpoint,
        string authority,
        string model,
        string token,
        string payloadJson,
        bool streamRequested,
        CancellationToken cancellationToken)
    {
        var httpClient = httpClientFactory.CreateClient(HttpClientName);
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint);
            httpReq.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
            if (streamRequested)
            {
                httpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                httpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            }

            if (!string.IsNullOrWhiteSpace(token))
            {
                httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            try
            {
                return await httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (HttpRequestException ex) when (!cancellationToken.IsCancellationRequested && attempt < ConnectRetryDelays.Length)
            {
                var delay = ConnectRetryDelays[attempt];
                logger.LogWarning(
                    ex,
                    "FMC agent connect failed (attempt {Attempt}); retrying in {DelayMs}ms. Endpoint: {Authority}; Model: {Model}.",
                    attempt + 1,
                    (int)delay.TotalMilliseconds,
                    authority,
                    model);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private async Task<AgentModelResponse> ReadSseResponseAsync(
        HttpResponseMessage response,
        string authority,
        string model,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var toolCalls = new SortedDictionary<int, StreamingToolCall>();
        string? finishReason = null;
        UsageInfo? usageInfo = null;
        var emittedFirstDelta = false;
        var sawAnyChunk = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            if (line.Length == 0 || line[0] == ':') continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) break;

            ChatStreamChunk? chunk;
            try { chunk = JsonConvert.DeserializeObject<ChatStreamChunk>(data, JsonSettings); }
            catch (Exception ex) { throw Fail("InvalidJson", authority, model, ex.GetType().Name); }

            if (chunk?.Usage is not null)
            {
                usageInfo = chunk.Usage;
            }

            var choice = chunk?.Choices?.FirstOrDefault();
            if (choice is null) continue;
            sawAnyChunk = true;

            if (!string.IsNullOrEmpty(choice.FinishReason))
            {
                finishReason = choice.FinishReason;
            }

            var delta = choice.Delta;
            if (delta is null) continue;

            var reasoningDelta = delta.ReasoningContent ?? delta.Reasoning;
            if (!string.IsNullOrEmpty(reasoningDelta))
            {
                reasoningBuilder.Append(reasoningDelta);
            }

            if (!string.IsNullOrEmpty(delta.Content))
            {
                contentBuilder.Append(delta.Content);
                if (_textDeltaObserver is not null && toolCalls.Count == 0)
                {
                    await _textDeltaObserver(delta.Content, !emittedFirstDelta, cancellationToken);
                    emittedFirstDelta = true;
                }
            }

            foreach (var tc in delta.ToolCalls ?? [])
            {
                if (toolCalls.Count == 0 && emittedFirstDelta && _textDeltaObserver is not null)
                {
                    await _textDeltaObserver(string.Empty, true, cancellationToken);
                    emittedFirstDelta = false;
                }

                var idx = tc.Index ?? 0;
                if (!toolCalls.TryGetValue(idx, out var builder))
                {
                    builder = new StreamingToolCall();
                    toolCalls[idx] = builder;
                }
                if (!string.IsNullOrEmpty(tc.Id)) builder.Id = tc.Id;
                if (!string.IsNullOrEmpty(tc.Function?.Name)) builder.Name.Append(tc.Function.Name);
                if (!string.IsNullOrEmpty(tc.Function?.Arguments)) builder.Arguments.Append(tc.Function.Arguments);
            }
        }

        if (!sawAnyChunk)
        {
            throw Fail("MissingChoice", authority, model);
        }

        var blocks = new List<AgentContentBlock>();
        if (reasoningBuilder.Length > 0)
        {
            blocks.Add(new ThinkingBlock(reasoningBuilder.ToString()));
        }
        if (contentBuilder.Length > 0)
        {
            blocks.Add(new TextBlock(contentBuilder.ToString()));
        }

        foreach (var tc in toolCalls.Values)
        {
            var name = tc.Name.ToString();
            if (string.IsNullOrWhiteSpace(tc.Id) || string.IsNullOrWhiteSpace(name))
            {
                throw Fail("InvalidToolCall", authority, model);
            }

            var rawArgs = tc.Arguments.ToString();
            JToken args;
            try { args = JToken.Parse(string.IsNullOrWhiteSpace(rawArgs) ? "{}" : rawArgs); }
            catch (Exception ex) { throw Fail("InvalidToolArguments", authority, model, ex.GetType().Name); }
            if (args is not JObject) throw Fail("InvalidToolArguments", authority, model);
            blocks.Add(new ToolCallBlock(new ToolCall(tc.Id, name, args)));
        }

        finishReason ??= toolCalls.Count > 0 ? "tool_calls" : "stop";
        return new AgentModelResponse(blocks, MapFinishReason(finishReason, authority, model), ToTokenUsage(usageInfo));
    }

    private AgentModelResponse ParseJsonResponse(string body, string authority, string model)
    {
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
        var reasoning = choice.Message.ReasoningContent ?? choice.Message.Reasoning;
        if (!string.IsNullOrWhiteSpace(reasoning))
        {
            blocks.Add(new ThinkingBlock(reasoning));
        }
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

        return new AgentModelResponse(blocks, MapFinishReason(choice.FinishReason, authority, model), ToTokenUsage(parsed?.Usage));
    }

    private static AgentTokenUsage? ToTokenUsage(UsageInfo? usage)
    {
        if (usage is null) return null;
        if (usage.PromptTokens < 0 || usage.CompletionTokens < 0) return null;
        return new AgentTokenUsage(
            usage.PromptTokens,
            usage.CompletionTokens,
            usage.PromptTokensDetails?.CachedTokens,
            CacheCreationTokens: null,
            usage.CompletionTokensDetails?.ReasoningTokens);
    }

    private AgentFinishReason MapFinishReason(string? finishReason, string authority, string model) =>
        finishReason switch
        {
            "tool_calls" => AgentFinishReason.ToolCalls,
            "length" => AgentFinishReason.Length,
            "refusal" or "content_filter" => AgentFinishReason.Refusal,
            "stop" or null => AgentFinishReason.Stop,
            _ => throw Fail("UnsupportedFinishReason", authority, model)
        };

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

    private sealed class StreamingToolCall
    {
        public string Id { get; set; } = string.Empty;
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }

    // ReSharper disable NotAccessedPositionalProperty.Local
    private sealed record ChatRequest(string Model, IReadOnlyList<ChatMessage> Messages, IReadOnlyList<WireTool>? Tools, bool Stream = false, int MaxTokens = 8192);
    private sealed record ChatMessage(string Role, string? Content, IReadOnlyList<WireToolCall>? ToolCalls = null, string? ToolCallId = null);
    private sealed record WireTool(string Type, WireFunction Function);
    private sealed record WireFunction(string Name, string Description, JToken Parameters);
    private sealed record WireToolCall(string Id, WireFunctionCall Function, string Type = "function");
    // ReSharper restore NotAccessedPositionalProperty.Local
    private sealed record WireFunctionCall(string Name, string Arguments);
    private sealed record ChatResponse(List<Choice>? Choices, UsageInfo? Usage = null);
    private sealed record Choice(ChoiceMessage? Message, string? FinishReason);
    private sealed record ChoiceMessage(string? Content, List<WireToolCall>? ToolCalls, string? ReasoningContent = null, string? Reasoning = null);
    private sealed record ChatStreamChunk(List<StreamChoice>? Choices, UsageInfo? Usage = null);
    private sealed record StreamChoice(StreamDelta? Delta, string? FinishReason);
    private sealed record StreamDelta(string? Content, List<StreamToolCallDelta>? ToolCalls, string? ReasoningContent = null, string? Reasoning = null);
    private sealed record StreamToolCallDelta(int? Index, string? Id, StreamFunctionDelta? Function);
    private sealed record StreamFunctionDelta(string? Name, string? Arguments);
    private sealed record UsageInfo(int PromptTokens, int CompletionTokens, PromptTokensDetailsInfo? PromptTokensDetails = null, CompletionTokensDetailsInfo? CompletionTokensDetails = null);
    private sealed record PromptTokensDetailsInfo(int? CachedTokens);
    private sealed record CompletionTokensDetailsInfo(int? ReasoningTokens);
}
