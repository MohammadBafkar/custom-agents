using System.Collections.Concurrent;
using OneOSAssistant.Agent.Orchestration;

namespace OneOSAssistant.Agent.State;

// Conversation persistence contract — interface so endpoints depend on the
// shape, not the in-memory implementation. Production replacement: Cosmos /
// Postgres / Redis. Keep the in-memory impl marked dev-only.
//
// Tenancy: every read and list takes a tenantId. The internal index is keyed
// by composite (tenantId, userId) so two tenants that happen to have the
// same userId never collide. Endpoints already resolve tenant from
// ITenantContextResolver — thread the value through.
public interface IConversationStore
{
    OneOSConversationStore.ConversationEntry Create(string userId, string tenantId, string? title);
    bool TryGet(string id, out OneOSConversationStore.ConversationEntry? entry);
    IReadOnlyList<OneOSConversationStore.ConversationEntry> ListForUser(string tenantId, string userId);
    void AppendUser(OneOSConversationStore.ConversationEntry conversation, string text);
    void AppendAssistant(OneOSConversationStore.ConversationEntry conversation, string text);
    void AppendSystem(OneOSConversationStore.ConversationEntry conversation, string text);
    void RecordRun(OneOSConversationStore.ConversationEntry conversation, AgentRunPlan plan);
    bool Delete(string id, string tenantId, string userId);
}

// In-memory, dev-only. Swap behind IConversationStore.
public sealed class OneOSConversationStore : IConversationStore
{
    private readonly ConcurrentDictionary<string, ConversationEntry> _byId = new();

    // Composite key: "{tenantId}|{userId}". Two tenants with the same userId
    // get separate buckets, so ListForUser cannot leak across tenants.
    private readonly ConcurrentDictionary<string, List<string>> _byTenantUser = new();

    public sealed record ConversationEntry(
        string Id,
        string UserId,
        string TenantId,
        string Title,
        DateTimeOffset CreatedAtUtc,
        List<TranscriptItem> Transcript,
        List<RunSummary> Runs);

    public sealed record TranscriptItem(string Role, string Text, DateTimeOffset At);

    public sealed record RunSummary(
        string RunId,
        string Intent,
        IReadOnlyList<string> Modules,
        string ExecutionMode,
        DateTimeOffset At);

    public ConversationEntry Create(string userId, string tenantId, string? title)
    {
        var id = "oneos_" + Guid.NewGuid().ToString("N")[..12];
        var entry = new ConversationEntry(
            Id: id,
            UserId: userId,
            TenantId: tenantId,
            Title: title?.Trim() is { Length: > 0 } t ? t : "New OneOS conversation",
            CreatedAtUtc: DateTimeOffset.UtcNow,
            Transcript: [],
            Runs: []);

        _byId[id] = entry;
        _byTenantUser.AddOrUpdate(KeyOf(tenantId, userId),
            _ => [id],
            (_, list) =>
            {
                lock (list) list.Add(id);
                return list;
            });
        return entry;
    }

    public bool TryGet(string id, out ConversationEntry? entry)
    {
        var found = _byId.TryGetValue(id, out var value);
        entry = value;
        return found;
    }

    public IReadOnlyList<ConversationEntry> ListForUser(string tenantId, string userId)
    {
        if (!_byTenantUser.TryGetValue(KeyOf(tenantId, userId), out var ids)) return [];

        // Copy id snapshot under the list's lock, then resolve outside —
        // never enumerate a list another thread might be mutating.
        string[] idsCopy;
        lock (ids) idsCopy = ids.ToArray();

        var result = new List<ConversationEntry>(idsCopy.Length);
        foreach (var id in idsCopy)
        {
            if (!_byId.TryGetValue(id, out var conv)) continue;
            // Defense in depth: even if a stale id slipped in (it shouldn't),
            // double-check tenant/user before exposing the entry.
            if (conv.TenantId == tenantId && conv.UserId == userId) result.Add(conv);
        }
        result.Sort((a, b) => b.CreatedAtUtc.CompareTo(a.CreatedAtUtc));
        return result;
    }

    public void AppendUser(ConversationEntry conversation, string text) =>
        conversation.Transcript.Add(new TranscriptItem("user", text, DateTimeOffset.UtcNow));

    public void AppendAssistant(ConversationEntry conversation, string text) =>
        conversation.Transcript.Add(new TranscriptItem("assistant", text, DateTimeOffset.UtcNow));

    public void AppendSystem(ConversationEntry conversation, string text) =>
        conversation.Transcript.Add(new TranscriptItem("system", text, DateTimeOffset.UtcNow));

    public void RecordRun(ConversationEntry conversation, AgentRunPlan plan) =>
        conversation.Runs.Add(new RunSummary(plan.RunId, plan.Intent, plan.ModuleKeys, plan.ExecutionMode, DateTimeOffset.UtcNow));

    public bool Delete(string id, string tenantId, string userId)
    {
        if (!_byId.TryGetValue(id, out var entry) ||
            entry.TenantId != tenantId ||
            entry.UserId != userId)
            return false;

        _byId.TryRemove(id, out _);
        if (_byTenantUser.TryGetValue(KeyOf(tenantId, userId), out var ids))
        {
            lock (ids) ids.Remove(id);
        }

        return true;
    }

    // Tenant-then-user, separator that can't appear in either (per the
    // resolver, both are validated/normalized upstream). Caller passes
    // the live values — the join is opaque.
    private static string KeyOf(string tenantId, string userId) => $"{tenantId}|{userId}";
}
