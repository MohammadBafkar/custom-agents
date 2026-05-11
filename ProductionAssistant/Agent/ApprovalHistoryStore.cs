using System.Collections.Concurrent;

namespace ProductionAssistant.Agent;

// Records approval decisions after they're made, per conversation.
//
// In production this would write to the same durable audit sink used by
// Scenario 20's PolicyAuditLog (immutable, tamper-evident). Here it lives
// in-memory alongside the other teaching stores.
public sealed class ApprovalHistoryStore
{
    private readonly ConcurrentDictionary<string, List<ApprovalHistoryEntry>> _byConv = new();

    public sealed record ApprovalHistoryEntry(
        DateTimeOffset At,
        string ConversationId,
        IReadOnlyList<string> Tools,
        bool Approved,
        string? Reason,
        string UserId);

    public void Record(ApprovalHistoryEntry entry) =>
        _byConv.AddOrUpdate(
            entry.ConversationId,
            _ => new List<ApprovalHistoryEntry> { entry },
            (_, list) => { lock (list) list.Add(entry); return list; });

    public IReadOnlyList<ApprovalHistoryEntry> For(string conversationId) =>
        _byConv.TryGetValue(conversationId, out var list)
            ? list.OrderByDescending(e => e.At).ToList()
            : Array.Empty<ApprovalHistoryEntry>();

    public int EraseForUser(string userId)
    {
        var removed = 0;
        foreach (var (convId, list) in _byConv)
        {
            lock (list)
            {
                removed += list.RemoveAll(e => e.UserId == userId);
                if (list.Count == 0) _byConv.TryRemove(convId, out _);
            }
        }
        return removed;
    }
}
