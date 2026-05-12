using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Agents.AI;

namespace ProductionAssistant.Agent;

// Bridges in-memory AgentSession to a durable JSON blob, keyed by
// conversation id. Same pattern as OneOSSessionStore and Scenario 05:
//
//   • LoadOrCreateAsync  → deserialize the stored blob if present, else ask
//                          the agent for a fresh session.
//   • SaveAsync          → serialize the post-run session and overwrite.
//
// Why this matters: holding AgentSession as a live CLR reference (which the
// pre-refactor code did) means conversations are pinned to one process. With
// blobs, any replica can hydrate the same conversation, and a process restart
// doesn't lose history. Production wiring: persist to Cosmos / Redis /
// Postgres keyed by (userId, conversationId).
public interface ISessionStore
{
    bool HasSession(string conversationId);
    Task<AgentSession> LoadOrCreateAsync(AIAgent agent, string conversationId, CancellationToken ct);
    Task SaveAsync(AIAgent agent, string conversationId, AgentSession session, CancellationToken ct);
    bool Erase(string conversationId);
}

// In-memory, dev-only.
public sealed class SessionStore : ISessionStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private readonly ConcurrentDictionary<string, JsonElement> _blobs = new();

    public bool HasSession(string conversationId) => _blobs.ContainsKey(conversationId);

    public async Task<AgentSession> LoadOrCreateAsync(AIAgent agent, string conversationId, CancellationToken ct)
    {
        if (_blobs.TryGetValue(conversationId, out var blob))
            return await agent.DeserializeSessionAsync(blob, SerializerOptions, ct).ConfigureAwait(false);
        return await agent.CreateSessionAsync(ct).ConfigureAwait(false);
    }

    public async Task SaveAsync(AIAgent agent, string conversationId, AgentSession session, CancellationToken ct)
    {
        var blob = await agent.SerializeSessionAsync(session, SerializerOptions, ct).ConfigureAwait(false);
        _blobs[conversationId] = blob;
    }

    public bool Erase(string conversationId) => _blobs.TryRemove(conversationId, out _);
}
