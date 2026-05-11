using System.Collections.Concurrent;
using Microsoft.Extensions.AI;

namespace ProductionAssistant.Agent;

// Where pending tool-approval requests live between "agent asked" and
// "user clicked yes/no". Keyed by conversation id.
//
// Production note: this must survive process restarts if your approval
// surface is async (Slack message, email link). Persist alongside the
// session or to a separate store.
public sealed class PendingApprovalsStore
{
    private readonly ConcurrentDictionary<string, PendingApproval> _byConv = new();

    public sealed record PendingApproval(
        string ConversationId,
        IReadOnlyList<ToolApprovalRequestContent> Requests,
        DateTimeOffset RequestedAtUtc);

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
}
