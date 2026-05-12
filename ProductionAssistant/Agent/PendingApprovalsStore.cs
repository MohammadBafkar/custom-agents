using System.Collections.Concurrent;
using Microsoft.Extensions.AI;

namespace ProductionAssistant.Agent;

// Holds tool-approval requests between "agent asked" and "user clicked yes/no".
// Endpoints depend on the interface so swapping to durable storage doesn't
// touch caller code.
//
// Each request also carries a queued timestamp so an external sweeper can
// expire stale approvals — orphaned approvals leak forever otherwise (a real
// risk when the approval surface is async: Slack message, email, etc.).
public interface IPendingApprovalsStore
{
    void Put(string conversationId, IReadOnlyList<ToolApprovalRequestContent> requests);
    bool TryTake(string conversationId, out PendingApproval? pending);
    bool TryPeek(string conversationId, out PendingApproval? pending);
}

public sealed record PendingApproval(
    string ConversationId,
    IReadOnlyList<ToolApprovalRequestContent> Requests,
    DateTimeOffset RequestedAtUtc);

// In-memory, dev-only. Pair with PendingApprovalsCleanupService to drop
// entries older than the configured TTL — the durable backends (Cosmos
// TimeToLive, Redis EXPIRE) handle expiry server-side.
public sealed class PendingApprovalsStore : IPendingApprovalsStore
{
    private readonly ConcurrentDictionary<string, PendingApproval> _byConv = new();

    public void Put(string conversationId, IReadOnlyList<ToolApprovalRequestContent> requests) =>
        _byConv[conversationId] = new PendingApproval(conversationId, requests, DateTimeOffset.UtcNow);

    public bool TryTake(string conversationId, out PendingApproval? pending) =>
        _byConv.TryRemove(conversationId, out pending);

    public bool TryPeek(string conversationId, out PendingApproval? pending)
    {
        var found = _byConv.TryGetValue(conversationId, out var p);
        pending = p;
        return found;
    }

    // Returns the number of entries dropped. Called from the cleanup
    // background service; safe to call concurrently with Put/TryTake.
    public int SweepOlderThan(TimeSpan ttl)
    {
        var cutoff = DateTimeOffset.UtcNow - ttl;
        var removed = 0;
        foreach (var (id, entry) in _byConv)
        {
            if (entry.RequestedAtUtc < cutoff && _byConv.TryRemove(id, out _))
                removed++;
        }
        return removed;
    }
}
