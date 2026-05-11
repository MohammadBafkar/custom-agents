using System.Collections.Concurrent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace ProductionAssistant.Agent;

// In-memory store mapping (userId, conversationId) → AgentSession and a
// transcript suitable for serializing to the UI.
//
// Production replacement: persist sessions via AIAgent.SerializeSessionAsync /
// DeserializeSessionAsync to Redis, Cosmos, or Postgres. This in-memory store
// is fine for dev and integration tests, but loses everything on restart.
public sealed class ConversationStore
{
    private readonly ConcurrentDictionary<string, ConversationEntry> _byId = new();
    private readonly ConcurrentDictionary<string, List<string>> _byUser = new();

    public sealed record ConversationEntry(
        string Id,
        string UserId,
        string Title,
        DateTimeOffset CreatedAtUtc,
        AgentSession Session,
        List<TranscriptItem> Transcript);

    public sealed record TranscriptItem(string Role, string Text, DateTimeOffset At);

    public ConversationEntry Get(string id) =>
        _byId.TryGetValue(id, out var c)
            ? c
            : throw new KeyNotFoundException($"conversation '{id}' not found");

    public bool TryGet(string id, out ConversationEntry? entry)
    {
        var found = _byId.TryGetValue(id, out var c);
        entry = c;
        return found;
    }

    public IReadOnlyList<ConversationEntry> ListForUser(string userId) =>
        _byUser.TryGetValue(userId, out var ids)
            ? ids.Select(Get).OrderByDescending(c => c.CreatedAtUtc).ToList()
            : Array.Empty<ConversationEntry>();

    public async Task<ConversationEntry> CreateAsync(string userId, AIAgent agent, string? title, CancellationToken ct)
    {
        var session = await agent.CreateSessionAsync(ct);
        var id = "conv_" + Guid.NewGuid().ToString("N")[..12];
        var entry = new ConversationEntry(
            id, userId,
            title?.Trim() is { Length: > 0 } t ? t : "New conversation",
            DateTimeOffset.UtcNow, session, new List<TranscriptItem>());

        _byId[id] = entry;
        _byUser.AddOrUpdate(userId,
            _ => new List<string> { id },
            (_, list) => { lock (list) list.Add(id); return list; });
        return entry;
    }

    public void AppendUser(ConversationEntry conv, string text) =>
        conv.Transcript.Add(new TranscriptItem("user", text, DateTimeOffset.UtcNow));

    public void AppendAssistant(ConversationEntry conv, string text) =>
        conv.Transcript.Add(new TranscriptItem("assistant", text, DateTimeOffset.UtcNow));

    public void AppendSystem(ConversationEntry conv, string text) =>
        conv.Transcript.Add(new TranscriptItem("system", text, DateTimeOffset.UtcNow));

    public bool Delete(string id, string userId)
    {
        if (!_byId.TryGetValue(id, out var entry) || entry.UserId != userId) return false;
        _byId.TryRemove(id, out _);
        if (_byUser.TryGetValue(userId, out var list))
            lock (list) list.Remove(id);
        return true;
    }
}
