using System.Collections.Concurrent;
using OneOSAssistant.Agent.Orchestration;

namespace OneOSAssistant.Agent.State;

// Conversation persistence contract — interface so endpoints depend on the
// shape, not the in-memory implementation. Production replacement: Cosmos /
// Postgres / Redis. Keep the in-memory impl marked dev-only.
public interface IConversationStore
{
    OneOSConversationStore.ConversationEntry Create(string userId, string tenantId, string? title);
    bool TryGet(string id, out OneOSConversationStore.ConversationEntry? entry);
    IReadOnlyList<OneOSConversationStore.ConversationEntry> ListForUser(string userId);
    void AppendUser(OneOSConversationStore.ConversationEntry conversation, string text);
    void AppendAssistant(OneOSConversationStore.ConversationEntry conversation, string text);
    void AppendSystem(OneOSConversationStore.ConversationEntry conversation, string text);
    void RecordRun(OneOSConversationStore.ConversationEntry conversation, AgentRunPlan plan);
    bool Delete(string id, string userId);
}

// In-memory, dev-only. Swap behind IConversationStore.
public sealed class OneOSConversationStore : IConversationStore
{
    private readonly ConcurrentDictionary<string, ConversationEntry> _byId = new();
    private readonly ConcurrentDictionary<string, List<string>> _byUser = new();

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
        _byUser.AddOrUpdate(userId,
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

    public IReadOnlyList<ConversationEntry> ListForUser(string userId) =>
        _byUser.TryGetValue(userId, out var ids)
            ? ids.Select(id => _byId[id]).OrderByDescending(c => c.CreatedAtUtc).ToList()
            : [];

    public void AppendUser(ConversationEntry conversation, string text) =>
        conversation.Transcript.Add(new TranscriptItem("user", text, DateTimeOffset.UtcNow));

    public void AppendAssistant(ConversationEntry conversation, string text) =>
        conversation.Transcript.Add(new TranscriptItem("assistant", text, DateTimeOffset.UtcNow));

    public void AppendSystem(ConversationEntry conversation, string text) =>
        conversation.Transcript.Add(new TranscriptItem("system", text, DateTimeOffset.UtcNow));

    public void RecordRun(ConversationEntry conversation, AgentRunPlan plan) =>
        conversation.Runs.Add(new RunSummary(plan.RunId, plan.Intent, plan.ModuleKeys, plan.ExecutionMode, DateTimeOffset.UtcNow));

    public bool Delete(string id, string userId)
    {
        if (!_byId.TryGetValue(id, out var entry) || entry.UserId != userId)
            return false;

        _byId.TryRemove(id, out _);
        if (_byUser.TryGetValue(userId, out var ids))
        {
            lock (ids) ids.Remove(id);
        }

        return true;
    }
}
