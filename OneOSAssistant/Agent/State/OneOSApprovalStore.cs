using System.Collections.Concurrent;
using OneOSAssistant.Agent.Orchestration;

namespace OneOSAssistant.Agent.State;

public interface IApprovalStore
{
    void Put(string conversationId, PendingApproval approval);
    bool TryTake(string conversationId, out PendingApproval? approval);
    void Record(string conversationId, ApprovalDecisionRecord decision);
    IReadOnlyList<ApprovalDecisionRecord> ForConversation(string conversationId);
    int EraseForUser(string userId);
}

// In-memory, dev-only.
public sealed class OneOSApprovalStore : IApprovalStore
{
    private readonly ConcurrentDictionary<string, PendingApproval> _pending = new();
    private readonly ConcurrentDictionary<string, List<ApprovalDecisionRecord>> _history = new();

    public void Put(string conversationId, PendingApproval approval) =>
        _pending[conversationId] = approval;

    public bool TryTake(string conversationId, out PendingApproval? approval) =>
        _pending.TryRemove(conversationId, out approval);

    public void Record(string conversationId, ApprovalDecisionRecord decision)
    {
        _history.AddOrUpdate(conversationId,
            _ => [decision],
            (_, list) =>
            {
                lock (list) list.Add(decision);
                return list;
            });
    }

    public IReadOnlyList<ApprovalDecisionRecord> ForConversation(string conversationId) =>
        _history.TryGetValue(conversationId, out var list)
            ? list.OrderByDescending(x => x.At).ToList()
            : [];

    public int EraseForUser(string userId)
    {
        var removed = 0;
        foreach (var pair in _history)
        {
            lock (pair.Value)
            {
                removed += pair.Value.RemoveAll(x => x.UserId == userId);
            }
        }

        return removed;
    }
}

public sealed record PendingApproval(
    string RunId,
    string ToolName,
    string ModuleKey,
    string Reason,
    AgentRunPlan Plan);

public sealed record ApprovalDecisionRecord(
    DateTimeOffset At,
    string UserId,
    string RunId,
    string ToolName,
    bool Approved,
    string? Reason);
