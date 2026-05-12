using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AgentDemo.Support.Pii;

// Tiny IChatClient that emits fixed chunks in order — used by Scenario19's
// streaming-boundary demo so the chunk timing is deterministic and the
// PrivacyGatewayChatClient can be exercised without a live LLM.
public sealed class DeterministicChatClient : IChatClient
{
    private readonly string[] _chunks;
    public DeterministicChatClient(params string[] chunks) => _chunks = chunks;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Concat(_chunks))));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var c in _chunks)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, c);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
