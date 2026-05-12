using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AgentDemo.Support.Pipeline;

// Demo semantic cache — token-overlap (Jaccard).
// Production replaces this with embeddings + cosine threshold ~0.93–0.97
// plus a TTL (and probably tenant/locale scoping).
public sealed class SemanticCache
{
    private readonly double _threshold;
    private readonly List<(HashSet<string> Tokens, string LastUserText, string CachedAnswer, DateTimeOffset At)> _entries = new();

    public SemanticCache(double similarityThreshold) => _threshold = similarityThreshold;

    public bool TryHit(string userText, out string answer)
    {
        var tokens = Tokenize(userText);
        foreach (var (existing, _, cached, _) in _entries)
        {
            var sim = Jaccard(tokens, existing);
            if (sim >= _threshold) { answer = cached; return true; }
        }
        answer = "";
        return false;
    }

    public void Add(string userText, string answer) =>
        _entries.Add((Tokenize(userText), userText, answer, DateTimeOffset.UtcNow));

    private static HashSet<string> Tokenize(string s) =>
        s.ToLowerInvariant()
         .Split(new[] { ' ', '.', ',', '!', '?', ';', ':', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)
         .Where(w => w.Length > 2)
         .ToHashSet();

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var inter = a.Intersect(b).Count();
        var union = a.Union(b).Count();
        return (double)inter / union;
    }
}

// Short-circuits on a sufficiently-similar prior query. Marks CallState.CacheHit
// so the accountant downstream knows to charge 0.
public sealed class SemanticCacheChatClient : DelegatingChatClient
{
    private readonly SemanticCache _cache;
    public SemanticCacheChatClient(IChatClient inner, SemanticCache cache) : base(inner) => _cache = cache;

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var msgList = messages.ToList();
        var userText = msgList.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
        if (!string.IsNullOrEmpty(userText) && _cache.TryHit(userText, out var cached))
        {
            CallTags.GetOrCreate().CacheHit = true;
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, cached + "  [cache]"));
        }

        var response = await base.GetResponseAsync(msgList, options, cancellationToken);
        if (!string.IsNullOrEmpty(userText) && response.Text is { Length: > 0 } answer)
            _cache.Add(userText, answer);
        return response;
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // Streaming + caching combine awkwardly; the demo forces non-streaming on cache check.
        return StreamFromBuffer(messages, options, cancellationToken);
    }

    private async IAsyncEnumerable<ChatResponseUpdate> StreamFromBuffer(
        IEnumerable<ChatMessage> messages, ChatOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var resp = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, resp.Text ?? "");
    }
}
