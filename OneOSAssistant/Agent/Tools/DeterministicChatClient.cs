using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace OneOSAssistant.Agent.Tools;

// Offline IChatClient. The blueprint is mock-backed: every module tool returns
// a deterministic stub so the project runs without an OpenAI/Azure key. This
// client lets us still build a real ChatClientAgent so callers see the
// Microsoft.Agents.AI shape (instructions, tools, AsAIFunction) — only the
// inference call is faked. Swap this for `openAi.GetChatClient(model).AsIChatClient()`
// or `AzureOpenAIClient(...).AsIChatClient()` once you have a key.
public sealed class DeterministicChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var reply = StubReply(messages, options);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var reply = StubReply(messages, options);
        foreach (var word in reply.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant, word + " ");
            await Task.Yield();
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(IChatClient) ? this : null;

    public void Dispose() { }

    private static string StubReply(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var last = messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text
                   ?? messages.LastOrDefault()?.Text
                   ?? string.Empty;
        var toolCount = options?.Tools?.Count ?? 0;
        return $"[OneOS deterministic stub | tools available: {toolCount}] {last}";
    }
}
