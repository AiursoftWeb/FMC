using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Messages;

namespace Aiursoft.FMC.Services.Agents;

public sealed record FinanceConversationMessage(
    string Role,
    string Content,
    IReadOnlyList<FinanceAgentToolTraceItem>? ToolTraces = null);

public sealed record FinanceConversationSnapshot(
    Guid ConversationId,
    string State,
    IReadOnlyList<FinanceConversationMessage> Messages,
    IReadOnlyList<FinanceAgentToolTraceItem> ActiveTools,
    string? ErrorMessage,
    long Version,
    string? StreamingText = null);

public sealed record FinanceConversationSummary(
    Guid ConversationId,
    string Title,
    string State,
    DateTimeOffset UpdatedAt,
    int TurnCount,
    bool Active);

public sealed record FinanceConversationAdmission(Guid? ConversationId, string? Error);

public sealed record FinanceStreamEvent(string Kind, string? Text = null, bool Reset = false);

public sealed record FinanceConversationSubscription(
    FinanceConversationSnapshot InitialSnapshot,
    ChannelReader<FinanceStreamEvent> Reader,
    IDisposable Lease);

/// <summary>
/// Process-local, user-scoped finance AI conversation manager backed by AgentKit BoundedAgentRunner
/// with SSE live streaming (delta + tool observability events) and polling fallback.
/// </summary>
public sealed class FinanceConversationService(
    IServiceScopeFactory scopeFactory,
    ILogger<FinanceConversationService> logger) : IDisposable
{
    private const int MaxConversationsPerUser = 5;
    private readonly ConcurrentDictionary<Guid, ConversationState> _conversations = new();
    private readonly CancellationTokenSource _shutdownCts = new();

    public FinanceConversationAdmission Send(
        FinanceAgentUserContext userContext,
        string message,
        Guid? conversationId,
        string culture)
    {
        if (string.IsNullOrWhiteSpace(userContext.UserId) || string.IsNullOrWhiteSpace(message) || message.Length > 2000)
        {
            return new(null, "InvalidMessage");
        }

        ConversationState conv;
        if (conversationId.HasValue)
        {
            if (!_conversations.TryGetValue(conversationId.Value, out var existing) ||
                !string.Equals(existing.OwnerUserId, userContext.UserId, StringComparison.Ordinal))
            {
                return new(null, "NotFound");
            }
            conv = existing;
        }
        else
        {
            EvictOldestForUser(userContext.UserId);
            var id = Guid.NewGuid();
            conv = new ConversationState(id, userContext.UserId, TrimTitle(message));
            _conversations[id] = conv;
        }

        CancellationTokenSource turnCts;
        IReadOnlyList<TranscriptMessage> historySnapshot;
        lock (conv.Sync)
        {
            if (conv.IsRunning)
            {
                return new(null, "Busy");
            }

            conv.IsRunning = true;
            conv.State = "Running";
            conv.ErrorMessage = null;
            conv.ActiveTools.Clear();
            conv.StreamingBuffer.Clear();
            conv.Messages.Add(new FinanceConversationMessage("user", message.Trim()));
            conv.Version++;
            conv.UpdatedAt = DateTimeOffset.UtcNow;
            historySnapshot = conv.Transcript.ToArray();
            turnCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            conv.ActiveTurnCts = turnCts;
            PublishLocked(conv, new FinanceStreamEvent("snapshot"));
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var executor = scope.ServiceProvider.GetRequiredService<IFinanceAgentTurnExecutor>();
                var result = await executor.ExecuteTurnAsync(
                    message,
                    historySnapshot,
                    userContext,
                    culture,
                    onToolEvent: (evt, _) =>
                    {
                        lock (conv.Sync)
                        {
                            conv.ActiveTools.Add(evt);
                            conv.Version++;
                            PublishLocked(conv, new FinanceStreamEvent("snapshot"));
                        }
                        return ValueTask.CompletedTask;
                    },
                    cancellationToken: turnCts.Token,
                    onTextDelta: (delta, reset, _) =>
                    {
                        lock (conv.Sync)
                        {
                            if (reset)
                            {
                                conv.StreamingBuffer.Clear();
                            }
                            if (!string.IsNullOrEmpty(delta))
                            {
                                conv.StreamingBuffer.Append(delta);
                            }
                            PublishLocked(conv, new FinanceStreamEvent("delta", delta, reset));
                        }
                        return ValueTask.CompletedTask;
                    });

                lock (conv.Sync)
                {
                    conv.Transcript = result.Transcript.ToList();
                    conv.StreamingBuffer.Clear();
                    if (result.Outcome == AgentRunOutcome.Completed)
                    {
                        conv.Messages.Add(new FinanceConversationMessage("assistant", result.Answer, result.ToolTraces));
                        conv.State = "Completed";
                    }
                    else if (result.Outcome == AgentRunOutcome.Cancelled)
                    {
                        conv.State = "Cancelled";
                    }
                    else
                    {
                        conv.State = "Error";
                        conv.ErrorMessage = result.Outcome.ToString();
                    }
                    conv.Version++;
                    conv.UpdatedAt = DateTimeOffset.UtcNow;
                    PublishLocked(conv, new FinanceStreamEvent("snapshot"));
                }
            }
            catch (OperationCanceledException)
            {
                lock (conv.Sync)
                {
                    conv.StreamingBuffer.Clear();
                    conv.State = "Cancelled";
                    conv.Version++;
                    conv.UpdatedAt = DateTimeOffset.UtcNow;
                    PublishLocked(conv, new FinanceStreamEvent("snapshot"));
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "FMC agent conversation {ConversationId} failed.", conv.Id);
                lock (conv.Sync)
                {
                    conv.StreamingBuffer.Clear();
                    conv.State = "Error";
                    conv.ErrorMessage = "ModelFailure";
                    conv.Version++;
                    conv.UpdatedAt = DateTimeOffset.UtcNow;
                    PublishLocked(conv, new FinanceStreamEvent("snapshot"));
                }
            }
            finally
            {
                lock (conv.Sync)
                {
                    conv.IsRunning = false;
                    conv.ActiveTurnCts?.Dispose();
                    conv.ActiveTurnCts = null;
                    CompleteSubscribersLocked(conv);
                }
            }
        }, CancellationToken.None);

        return new(conv.Id, null);
    }

    public FinanceConversationSubscription? Subscribe(string userId, Guid conversationId)
    {
        if (!_conversations.TryGetValue(conversationId, out var conv) ||
            !string.Equals(conv.OwnerUserId, userId, StringComparison.Ordinal))
        {
            return null;
        }

        var channel = Channel.CreateBounded<FinanceStreamEvent>(new BoundedChannelOptions(128)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        FinanceConversationSnapshot initial;
        lock (conv.Sync)
        {
            initial = BuildSnapshotLocked(conv);
            if (conv.IsRunning)
            {
                conv.Subscribers.Add(channel);
            }
            else
            {
                channel.Writer.TryComplete();
            }
        }

        return new FinanceConversationSubscription(
            initial,
            channel.Reader,
            new SubscriptionLease(conv, channel));
    }

    public FinanceConversationSnapshot? GetStatus(string userId, Guid conversationId)
    {
        if (!_conversations.TryGetValue(conversationId, out var conv) ||
            !string.Equals(conv.OwnerUserId, userId, StringComparison.Ordinal))
        {
            return null;
        }

        lock (conv.Sync)
        {
            return BuildSnapshotLocked(conv);
        }
    }

    public IReadOnlyList<FinanceConversationSummary> List(string userId)
    {
        return _conversations.Values
            .Where(c => string.Equals(c.OwnerUserId, userId, StringComparison.Ordinal))
            .Select(c =>
            {
                lock (c.Sync)
                {
                    return new FinanceConversationSummary(
                        c.Id,
                        c.Title,
                        c.State,
                        c.UpdatedAt,
                        c.Messages.Count(m => m.Role == "user"),
                        c.IsRunning);
                }
            })
            .OrderByDescending(c => c.UpdatedAt)
            .ToArray();
    }

    public bool Cancel(string userId, Guid conversationId)
    {
        if (!_conversations.TryGetValue(conversationId, out var conv) ||
            !string.Equals(conv.OwnerUserId, userId, StringComparison.Ordinal))
        {
            return false;
        }

        lock (conv.Sync)
        {
            if (conv.IsRunning)
            {
                conv.State = "Cancelling";
                conv.Version++;
                PublishLocked(conv, new FinanceStreamEvent("snapshot"));
            }
            conv.ActiveTurnCts?.Cancel();
            return true;
        }
    }

    public bool Delete(string userId, Guid conversationId)
    {
        if (!_conversations.TryGetValue(conversationId, out var conv) ||
            !string.Equals(conv.OwnerUserId, userId, StringComparison.Ordinal))
        {
            return false;
        }

        lock (conv.Sync)
        {
            conv.ActiveTurnCts?.Cancel();
            CompleteSubscribersLocked(conv);
        }

        return _conversations.TryRemove(conversationId, out _);
    }

    private static FinanceConversationSnapshot BuildSnapshotLocked(ConversationState conv) =>
        new(
            conv.Id,
            conv.State,
            conv.Messages.ToArray(),
            conv.ActiveTools.ToArray(),
            conv.ErrorMessage,
            conv.Version,
            conv.IsRunning && conv.StreamingBuffer.Length > 0 ? conv.StreamingBuffer.ToString() : null);

    private static void PublishLocked(ConversationState conv, FinanceStreamEvent ev)
    {
        foreach (var ch in conv.Subscribers)
        {
            ch.Writer.TryWrite(ev);
        }
    }

    private static void CompleteSubscribersLocked(ConversationState conv)
    {
        foreach (var ch in conv.Subscribers)
        {
            ch.Writer.TryComplete();
        }
        conv.Subscribers.Clear();
    }

    private void EvictOldestForUser(string userId)
    {
        var owned = _conversations.Values
            .Where(c => string.Equals(c.OwnerUserId, userId, StringComparison.Ordinal))
            .OrderBy(c => c.UpdatedAt)
            .ToList();
        while (owned.Count >= MaxConversationsPerUser)
        {
            var oldest = owned[0];
            owned.RemoveAt(0);
            _conversations.TryRemove(oldest.Id, out _);
        }
    }

    private static string TrimTitle(string message)
    {
        var trimmed = message.Trim();
        return trimmed.Length <= 48 ? trimmed : trimmed[..48] + "…";
    }

    public void Dispose()
    {
        _shutdownCts.Cancel();
        _shutdownCts.Dispose();
    }

    private sealed class SubscriptionLease(ConversationState conv, Channel<FinanceStreamEvent> channel) : IDisposable
    {
        public void Dispose()
        {
            lock (conv.Sync)
            {
                conv.Subscribers.Remove(channel);
                channel.Writer.TryComplete();
            }
        }
    }

    private sealed class ConversationState(Guid id, string ownerUserId, string title)
    {
        public Guid Id { get; } = id;
        public string OwnerUserId { get; } = ownerUserId;
        public string Title { get; } = title;
        public object Sync { get; } = new();
        public bool IsRunning { get; set; }
        public string State { get; set; } = "Idle";
        public string? ErrorMessage { get; set; }
        public long Version { get; set; }
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        public List<FinanceConversationMessage> Messages { get; } = [];
        public List<TranscriptMessage> Transcript { get; set; } = [];
        public List<FinanceAgentToolTraceItem> ActiveTools { get; } = [];
        public StringBuilder StreamingBuffer { get; } = new();
        public List<Channel<FinanceStreamEvent>> Subscribers { get; } = [];
        public CancellationTokenSource? ActiveTurnCts { get; set; }
    }
}
