using System.Collections.Concurrent;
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
    string? ErrorMessage);

public sealed record FinanceConversationSummary(
    Guid ConversationId,
    string Title,
    string State,
    DateTimeOffset UpdatedAt,
    int TurnCount);

public sealed record FinanceConversationAdmission(Guid? ConversationId, string? Error);

/// <summary>
/// Process-local, user-scoped finance AI conversation manager backed by AgentKit BoundedAgentRunner.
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
            conv.Messages.Add(new FinanceConversationMessage("user", message.Trim()));
            conv.UpdatedAt = DateTimeOffset.UtcNow;
            historySnapshot = conv.Transcript.ToArray();
            turnCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            conv.ActiveTurnCts = turnCts;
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
                        }
                        return ValueTask.CompletedTask;
                    },
                    cancellationToken: turnCts.Token);

                lock (conv.Sync)
                {
                    conv.Transcript = result.Transcript.ToList();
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
                    conv.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }
            catch (OperationCanceledException)
            {
                lock (conv.Sync)
                {
                    conv.State = "Cancelled";
                    conv.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "FMC agent conversation {ConversationId} failed.", conv.Id);
                lock (conv.Sync)
                {
                    conv.State = "Error";
                    conv.ErrorMessage = "ModelFailure";
                    conv.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }
            finally
            {
                lock (conv.Sync)
                {
                    conv.IsRunning = false;
                    conv.ActiveTurnCts?.Dispose();
                    conv.ActiveTurnCts = null;
                }
            }
        }, CancellationToken.None);

        return new(conv.Id, null);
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
            return new FinanceConversationSnapshot(
                conv.Id,
                conv.State,
                conv.Messages.ToArray(),
                conv.ActiveTools.ToArray(),
                conv.ErrorMessage);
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
                    return new FinanceConversationSummary(c.Id, c.Title, c.State, c.UpdatedAt, c.Messages.Count(m => m.Role == "user"));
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
        }

        return _conversations.TryRemove(conversationId, out _);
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

    private sealed class ConversationState(Guid id, string ownerUserId, string title)
    {
        public Guid Id { get; } = id;
        public string OwnerUserId { get; } = ownerUserId;
        public string Title { get; } = title;
        public object Sync { get; } = new();
        public bool IsRunning { get; set; }
        public string State { get; set; } = "Idle";
        public string? ErrorMessage { get; set; }
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        public List<FinanceConversationMessage> Messages { get; } = [];
        public List<TranscriptMessage> Transcript { get; set; } = [];
        public List<FinanceAgentToolTraceItem> ActiveTools { get; } = [];
        public CancellationTokenSource? ActiveTurnCts { get; set; }
    }
}
