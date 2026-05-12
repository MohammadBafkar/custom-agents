using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace ProductionAssistant.Agent;

// Conversation persistence contract. Endpoints depend on this shape, not the
// in-memory implementation, so swapping to Redis / Cosmos / Postgres is a DI
// registration change — not a code rewrite.
//
// Sessions are NOT held here. AgentSession lives in ISessionStore as a
// serialized blob (see SessionStore.cs) so conversations are portable across
// process restarts and replicas. The OneOSAssistant blueprint does the same.
public interface IConversationStore
{
    ConversationEntry Create(string userId, string? title);
    bool TryGet(string id, out ConversationEntry? entry);
    IReadOnlyList<ConversationEntry> ListForUser(string userId);
    void AppendUser(ConversationEntry conv, string text);
    void AppendAssistant(ConversationEntry conv, string text);
    void AppendSystem(ConversationEntry conv, string text);
    bool Delete(string id, string userId);
}

// Conversation snapshot. `Transcript` is an immutable list — callers can
// enumerate it freely while other threads append; appends produce a new
// ImmutableList via the store, not in-place mutation, so concurrent
// readers never see a half-written transcript.
public sealed record ConversationEntry(
    string Id,
    string UserId,
    string Title,
    DateTimeOffset CreatedAtUtc,
    ImmutableList<TranscriptItem> Transcript);

public sealed record TranscriptItem(string Role, string Text, DateTimeOffset At);

// In-memory, dev-only conversation store. Bounded per user via
// `Assistant:MaxSessionsPerUser` so a single noisy user can't exhaust the
// process. Oldest conversation evicts when the cap is hit.
//
// Production replacement: persist entries to Cosmos / Postgres keyed by
// (userId, conversationId). Keep this class as the dev/integration-test impl
// behind IConversationStore.
public sealed class ConversationStore : IConversationStore
{
    private readonly ConcurrentDictionary<string, ConversationEntry> _byId = new();
    private readonly ConcurrentDictionary<string, List<string>> _byUser = new();
    private readonly int _maxPerUser;

    public ConversationStore(IConfiguration config)
    {
        _maxPerUser = config.GetValue("Assistant:MaxSessionsPerUser", 20);
    }

    public ConversationEntry Create(string userId, string? title)
    {
        var id = "conv_" + Guid.NewGuid().ToString("N")[..12];
        var entry = new ConversationEntry(
            id, userId,
            title?.Trim() is { Length: > 0 } t ? t : "New conversation",
            DateTimeOffset.UtcNow,
            ImmutableList<TranscriptItem>.Empty);

        _byId[id] = entry;
        _byUser.AddOrUpdate(userId,
            _ => new List<string> { id },
            (_, list) => { lock (list) list.Add(id); return list; });

        EvictOldestIfOverCap(userId);
        return entry;
    }

    public bool TryGet(string id, out ConversationEntry? entry)
    {
        var found = _byId.TryGetValue(id, out var c);
        entry = c;
        return found;
    }

    public IReadOnlyList<ConversationEntry> ListForUser(string userId)
    {
        if (!_byUser.TryGetValue(userId, out var ids))
            return Array.Empty<ConversationEntry>();

        // Copy the id list under its own lock, then resolve outside — keeps
        // the critical section short and avoids enumerating a list another
        // thread is mutating.
        string[] idsCopy;
        lock (ids) idsCopy = ids.ToArray();

        var result = new List<ConversationEntry>(idsCopy.Length);
        foreach (var id in idsCopy)
            if (_byId.TryGetValue(id, out var conv)) result.Add(conv);
        result.Sort((a, b) => b.CreatedAtUtc.CompareTo(a.CreatedAtUtc));
        return result;
    }

    public void AppendUser(ConversationEntry conv, string text) =>
        ReplaceEntry(conv, t => t.Add(new TranscriptItem("user", text, DateTimeOffset.UtcNow)));

    public void AppendAssistant(ConversationEntry conv, string text) =>
        ReplaceEntry(conv, t => t.Add(new TranscriptItem("assistant", text, DateTimeOffset.UtcNow)));

    public void AppendSystem(ConversationEntry conv, string text) =>
        ReplaceEntry(conv, t => t.Add(new TranscriptItem("system", text, DateTimeOffset.UtcNow)));

    public bool Delete(string id, string userId)
    {
        if (!_byId.TryGetValue(id, out var entry) || entry.UserId != userId) return false;
        _byId.TryRemove(id, out _);
        if (_byUser.TryGetValue(userId, out var list))
            lock (list) list.Remove(id);
        return true;
    }

    // Atomically swap an entry for one with an updated transcript. Multiple
    // appends on the same conversation race onto a CAS loop instead of a lock,
    // so listing/reading is never blocked behind an append.
    private void ReplaceEntry(ConversationEntry conv, Func<ImmutableList<TranscriptItem>, ImmutableList<TranscriptItem>> update)
    {
        while (true)
        {
            if (!_byId.TryGetValue(conv.Id, out var current)) return;
            var next = current with { Transcript = update(current.Transcript) };
            if (_byId.TryUpdate(conv.Id, next, current)) return;
        }
    }

    private void EvictOldestIfOverCap(string userId)
    {
        if (!_byUser.TryGetValue(userId, out var ids)) return;

        string[] toRemove;
        lock (ids)
        {
            if (ids.Count <= _maxPerUser) return;
            // Drop the oldest first — entries are appended in creation order.
            var overflow = ids.Count - _maxPerUser;
            toRemove = ids.Take(overflow).ToArray();
            ids.RemoveRange(0, overflow);
        }
        foreach (var id in toRemove) _byId.TryRemove(id, out _);
    }
}
