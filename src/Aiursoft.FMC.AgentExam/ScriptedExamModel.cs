using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Messages;

namespace Aiursoft.FMC.AgentExam;

public sealed class ScriptedExamModel(IReadOnlyList<ExamTurn> turns) : IAgentModelClient
{
    private int _turnIndex;
    private int _replyIndex;
    private bool _failed;

    public void BeginTurn(int index)
    {
        if (_failed || index != _turnIndex || _replyIndex != 0)
            throw new InvalidOperationException("Replay turn order mismatch.");
    }

    public void EndTurn()
    {
        if (_replyIndex != turns[_turnIndex].Replay.Count)
            throw new InvalidOperationException("Unconsumed scripted model responses.");
        _turnIndex++;
        _replyIndex = 0;
    }

    public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_turnIndex >= turns.Count || _replyIndex >= turns[_turnIndex].Replay.Count)
        {
            _failed = true;
            throw new InvalidOperationException("Scripted model responses exhausted.");
        }

        var turn = turns[_turnIndex];
        var reply = turn.Replay[_replyIndex];
        if (!request.Transcript.Any(message => message.Role == TranscriptRole.User &&
                message.Content.OfType<TextBlock>().Any(block => string.Equals(block.Text, turn.Question.Trim(), StringComparison.Ordinal))))
        {
            _failed = true;
            throw new InvalidOperationException("Unexpected model request transcript.");
        }

        _replyIndex++;
        var content = new List<AgentContentBlock>();
        if (!string.IsNullOrWhiteSpace(reply.Thinking))
        {
            content.Add(new ThinkingBlock(reply.Thinking));
        }
        if (reply.Text is not null)
        {
            content.Add(new TextBlock(reply.Text));
        }
        foreach (var call in reply.Calls)
        {
            if (!request.Tools.Any(tool => string.Equals(tool.Name, call.Name, StringComparison.Ordinal)))
            {
                _failed = true;
                throw new InvalidOperationException($"Replay called unavailable tool '{call.Name}'.");
            }
            content.Add(new ToolCallBlock(new ToolCall(call.Id, call.Name, call.Arguments.DeepClone())));
        }

        var reason = reply.FinishReason switch
        {
            "tool_calls" => AgentFinishReason.ToolCalls,
            "length" => AgentFinishReason.Length,
            "refusal" => AgentFinishReason.Refusal,
            _ => AgentFinishReason.Stop
        };

        return ValueTask.FromResult(new AgentModelResponse(content, reason));
    }

    public bool Complete => !_failed && _turnIndex == turns.Count && _replyIndex == 0;
}
