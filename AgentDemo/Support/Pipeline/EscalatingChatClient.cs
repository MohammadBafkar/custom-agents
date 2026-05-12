using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AgentDemo.Support.Pipeline;

// Try cheap, escalate on low-confidence response.
//
// The low-confidence heuristic here is intentionally crude (length +
// hedging keywords). Production uses logprobs, an LLM judge, or a
// task-specific verifier. Streaming mode skips the escalation logic since
// buffered re-evaluation defeats the streaming UX — out of scope for the demo.
public sealed class EscalatingChatClient : IChatClient
{
    private readonly IChatClient _cheap;
    private readonly IChatClient _strong;
    private readonly string _cheapName;
    private readonly string _strongName;

    public EscalatingChatClient(IChatClient cheap, IChatClient strong, string cheapName, string strongName)
    {
        _cheap = cheap;
        _strong = strong;
        _cheapName = cheapName;
        _strongName = strongName;
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var state = CallTags.GetOrCreate();
        state.ModelUsed = _cheapName;
        var first = await _cheap.GetResponseAsync(messages, options, cancellationToken);
        if (LooksConfident(first.Text)) return first;

        // Escalate.
        state.ModelUsed = _strongName;
        state.Escalated = true;
        return await _strong.GetResponseAsync(messages, options, cancellationToken);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // For streaming we go to the cheap model. Escalation logic in
        // streaming mode requires buffering — out of scope for the demo.
        CallTags.GetOrCreate().ModelUsed = _cheapName;
        await foreach (var u in _cheap.GetStreamingResponseAsync(messages, options, cancellationToken))
            yield return u;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }

    private static bool LooksConfident(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.Length < 80) return false;
        var hedging = new[] { "i don't know", "i'm not sure", "uncertain", "might be", "approximately", "i can't" };
        return !hedging.Any(h => text.Contains(h, StringComparison.OrdinalIgnoreCase));
    }
}
