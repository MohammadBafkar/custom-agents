using System.Collections.Concurrent;
using OneOSAssistant.Agent.Orchestration;

namespace OneOSAssistant.Agent.State;

public interface IApprovalStore
{
    void Put(string conversationId, PendingApproval approval);
    bool TryTake(string conversationId, out PendingApproval? approval);
    void Record(string conversationId, ApprovalDecisionRecord decision);
    IReadOnlyList<ApprovalDecisionRecord> ForConversation(string conversationId);
    // Tenant-scoped erase. A user with the same userId across tenants
    // should never see entries from the wrong tenant erased.
    int EraseForUser(string tenantId, string userId);
}

// In-memory, dev-only. Conversation ids are globally unique GUIDs, so the
// pending map's key cannot collide across tenants — but the decision history
// carries (tenantId, userId) explicitly so erase doesn't cross the boundary.
//
// Pending approvals are stamped with a queued-at timestamp so the cleanup
// background service can drop orphans (user paged via Slack, walked away);
// production stores delegate this to a server-side TTL on the row.
public sealed class OneOSApprovalStore : IApprovalStore
{
    private readonly ConcurrentDictionary<string, PendingEntry> _pending = new();
    private readonly ConcurrentDictionary<string, List<ApprovalDecisionRecord>> _history = new();

    private sealed record PendingEntry(PendingApproval Approval, DateTimeOffset QueuedAt);

    public void Put(string conversationId, PendingApproval approval) =>
        _pending[conversationId] = new PendingEntry(approval, DateTimeOffset.UtcNow);

    public bool TryTake(string conversationId, out PendingApproval? approval)
    {
        if (_pending.TryRemove(conversationId, out var entry))
        {
            approval = entry.Approval;
            return true;
        }
        approval = null;
        return false;
    }

    // Returns the number of pending approvals dropped because they sat
    // unanswered longer than the TTL. Safe to call concurrently with Put/TryTake.
    public int SweepOlderThan(TimeSpan ttl)
    {
        var cutoff = DateTimeOffset.UtcNow - ttl;
        var removed = 0;
        foreach (var (id, entry) in _pending)
        {
            if (entry.QueuedAt < cutoff && _pending.TryRemove(id, out _))
                removed++;
        }
        return removed;
    }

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

    public IReadOnlyList<ApprovalDecisionRecord> ForConversation(string conversationId)
    {
        if (!_history.TryGetValue(conversationId, out var list)) return [];

        ApprovalDecisionRecord[] copy;
        lock (list) copy = list.ToArray();
        Array.Sort(copy, (a, b) => b.At.CompareTo(a.At));
        return copy;
    }

    public int EraseForUser(string tenantId, string userId)
    {
        var removed = 0;
        foreach (var pair in _history)
        {
            lock (pair.Value)
            {
                removed += pair.Value.RemoveAll(x => x.TenantId == tenantId && x.UserId == userId);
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
    string TenantId,
    string UserId,
    string RunId,
    string ToolName,
    bool Approved,
    string? Reason);
