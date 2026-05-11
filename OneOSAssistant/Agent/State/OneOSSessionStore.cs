using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Agents.AI;

namespace OneOSAssistant.Agent.State;

// Bridges in-memory AgentSession to a durable blob, keyed by conversation id.
//
// Pattern (from Scenario 05):
//   • LoadOrCreateAsync — deserialize a stored blob if we have one for this
//     conversation, otherwise ask the agent for a fresh session.
//   • SaveAsync — serialize the session and persist the JsonElement.
//
// The dictionary-backed implementation is dev-only. In production swap to
// Cosmos / Redis / Postgres keyed by (tenantId, userId, conversationId). The
// blob is JSON — treat it as transcript data: tenant-namespace it, version it,
// pseudonymize before logging.
public interface ISessionStore
{
    bool HasSession(string conversationId);
    int BlobSize(string conversationId);
    Task<AgentSession> LoadOrCreateAsync(AIAgent agent, string conversationId, CancellationToken ct);
    Task SaveAsync(AIAgent agent, string conversationId, AgentSession session, CancellationToken ct);
    int EraseForConversations(IEnumerable<string> conversationIds);
}

// In-memory, dev-only.
public sealed class OneOSSessionStore : ISessionStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };
    private readonly ConcurrentDictionary<string, JsonElement> _blobs = new();

    public bool HasSession(string conversationId) => _blobs.ContainsKey(conversationId);

    public int BlobSize(string conversationId) =>
        _blobs.TryGetValue(conversationId, out var blob)
            ? blob.GetRawText().Length
            : 0;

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

    public int EraseForConversations(IEnumerable<string> conversationIds)
    {
        var removed = 0;
        foreach (var id in conversationIds)
            if (_blobs.TryRemove(id, out _)) removed++;
        return removed;
    }
}
