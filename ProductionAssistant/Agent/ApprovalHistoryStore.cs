using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace ProductionAssistant.Agent;

// Records approval decisions per conversation. Production replacement: write
// to the immutable audit sink (same one Scenario 20's PolicyAuditLog targets).
//
// Endpoints depend on the interface so the in-memory impl can be swapped for
// durable storage without code changes upstream.
public interface IApprovalHistoryStore
{
    void Record(ApprovalHistoryEntry entry);
    IReadOnlyList<ApprovalHistoryEntry> For(string conversationId);
    int EraseForUser(string userId);
}

public sealed record ApprovalHistoryEntry(
    DateTimeOffset At,
    string ConversationId,
    IReadOnlyList<string> Tools,
    bool Approved,
    string? Reason,
    string UserId);

// In-memory, dev-only. Entries per conversation are stored as an
// ImmutableList swapped via CAS, so listing is never blocked behind a write.
public sealed class ApprovalHistoryStore : IApprovalHistoryStore
{
    private readonly ConcurrentDictionary<string, ImmutableList<ApprovalHistoryEntry>> _byConv = new();

    public void Record(ApprovalHistoryEntry entry) =>
        _byConv.AddOrUpdate(
            entry.ConversationId,
            _ => ImmutableList.Create(entry),
            (_, list) => list.Add(entry));

    public IReadOnlyList<ApprovalHistoryEntry> For(string conversationId)
    {
        if (!_byConv.TryGetValue(conversationId, out var list)) return Array.Empty<ApprovalHistoryEntry>();
        // Most-recent first. ImmutableList.Sort allocates a new list — fine
        // for a read path that's rarely hot.
        return list.Sort((a, b) => b.At.CompareTo(a.At));
    }

    public int EraseForUser(string userId)
    {
        var removed = 0;
        foreach (var (convId, list) in _byConv)
        {
            var filtered = list.RemoveAll(e => e.UserId == userId);
            removed += list.Count - filtered.Count;
            if (filtered.IsEmpty)
                _byConv.TryRemove(convId, out _);
            else if (!ReferenceEquals(filtered, list))
                _byConv[convId] = filtered;
        }
        return removed;
    }
}
