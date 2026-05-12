using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Agents.AI;

namespace OneOSAssistant.Agent.State;

// Bridges in-memory AgentSession to a durable blob, keyed by (tenantId,
// conversationId).
//
// Pattern (from Scenario 05):
//   • LoadOrCreateAsync — deserialize a stored blob if we have one for this
//     conversation, otherwise ask the agent for a fresh session.
//   • SaveAsync — serialize the session and persist the JsonElement.
//
// Why the tenant in the key? A conversation id is unlikely to collide across
// tenants today (it's a GUID), but namespacing the blob path means:
//   • A single durable store can multi-tenant cleanly.
//   • Right-to-erasure for one tenant only walks that tenant's prefix.
//   • Debug dumps grouped by tenant are easy to skim.
//
// The dictionary-backed implementation is dev-only. In production swap to
// Cosmos / Redis / Postgres keyed by (tenantId, userId, conversationId). The
// blob is JSON — treat it as transcript data: tenant-namespace it, version it,
// pseudonymize before logging.
public interface ISessionStore
{
    bool HasSession(string tenantId, string conversationId);
    int BlobSize(string tenantId, string conversationId);
    Task<AgentSession> LoadOrCreateAsync(AIAgent agent, string tenantId, string conversationId, CancellationToken ct);
    Task SaveAsync(AIAgent agent, string tenantId, string conversationId, AgentSession session, CancellationToken ct);
    int EraseForConversations(string tenantId, IEnumerable<string> conversationIds);
}

// In-memory, dev-only.
public sealed class OneOSSessionStore : ISessionStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };
    private readonly ConcurrentDictionary<string, JsonElement> _blobs = new();

    public bool HasSession(string tenantId, string conversationId) =>
        _blobs.ContainsKey(KeyOf(tenantId, conversationId));

    public int BlobSize(string tenantId, string conversationId) =>
        _blobs.TryGetValue(KeyOf(tenantId, conversationId), out var blob)
            ? blob.GetRawText().Length
            : 0;

    public async Task<AgentSession> LoadOrCreateAsync(AIAgent agent, string tenantId, string conversationId, CancellationToken ct)
    {
        if (_blobs.TryGetValue(KeyOf(tenantId, conversationId), out var blob))
            return await agent.DeserializeSessionAsync(blob, SerializerOptions, ct).ConfigureAwait(false);

        return await agent.CreateSessionAsync(ct).ConfigureAwait(false);
    }

    public async Task SaveAsync(AIAgent agent, string tenantId, string conversationId, AgentSession session, CancellationToken ct)
    {
        var blob = await agent.SerializeSessionAsync(session, SerializerOptions, ct).ConfigureAwait(false);
        _blobs[KeyOf(tenantId, conversationId)] = blob;
    }

    public int EraseForConversations(string tenantId, IEnumerable<string> conversationIds)
    {
        var removed = 0;
        foreach (var id in conversationIds)
            if (_blobs.TryRemove(KeyOf(tenantId, id), out _)) removed++;
        return removed;
    }

    // Tenant-prefixed path so a single store maps cleanly to a hierarchical
    // backend (Cosmos partition key = tenantId, Redis prefix = "{tenantId}:",
    // S3 prefix, etc.) without ambiguity.
    private static string KeyOf(string tenantId, string conversationId) => $"{tenantId}/{conversationId}";
}
