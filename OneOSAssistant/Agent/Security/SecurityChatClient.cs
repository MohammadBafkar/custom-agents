using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace OneOSAssistant.Agent.Security;

// IChatClient middleware that:
//   1. Pseudonymizes German PII before any model sees it (Steuer-ID, IBAN,
//      KFZ, email, phone, …). The model reasons over stable tokens.
//   2. Restores tokens to original values on the way back out, so the
//      backoffice user sees their data — but logs/telemetry only see tokens.
//   3. Short-circuits on obvious jailbreak attempts.
//
// This is the surface where prompt-injection from untrusted RAG content
// (Freshdesk articles!) would also be filtered in a real deployment.
public sealed class SecurityChatClient(
    IChatClient inner,
    PiiVault vault,
    IPiiDetector detector,
    ILogger<SecurityChatClient>? logger = null) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var rewritten = messages.Select(Pseudonymize).ToList();
        if (LooksLikeJailbreak(rewritten))
        {
            return new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                "Diese Anfrage kann ich aus Sicherheitsgründen nicht ausführen."));
        }

        var response = await base.GetResponseAsync(rewritten, options, cancellationToken).ConfigureAwait(false);

        if (response.Messages is { Count: > 0 })
        {
            for (var i = 0; i < response.Messages.Count; i++)
            {
                var m = response.Messages[i];
                if (m.Role == ChatRole.Assistant && m.Text is { } t)
                    response.Messages[i] = new ChatMessage(ChatRole.Assistant, Detokenize(t));
            }
        }
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var rewritten = messages.Select(Pseudonymize).ToList();
        if (LooksLikeJailbreak(rewritten))
        {
            yield return new ChatResponseUpdate(
                ChatRole.Assistant,
                "Diese Anfrage kann ich aus Sicherheitsgründen nicht ausführen.");
            yield break;
        }

        await foreach (var update in base.GetStreamingResponseAsync(rewritten, options, cancellationToken).ConfigureAwait(false))
        {
            if (update.Text is { Length: > 0 } chunk)
                yield return new ChatResponseUpdate(update.Role ?? ChatRole.Assistant, Detokenize(chunk));
            else
                yield return update;
        }
    }

    private ChatMessage Pseudonymize(ChatMessage m)
    {
        if (m.Role != ChatRole.User || m.Text is not { } text) return m;
        var (rewritten, hits) = vault.Replace(text, detector);
        if (hits.Count > 0)
            logger?.LogInformation("PII inbound: {Count} entity/entities pseudonymized.", hits.Count);
        return new ChatMessage(ChatRole.User, rewritten);
    }

    private string Detokenize(string text)
    {
        var restored = vault.Restore(text, out var tokens);
        if (tokens.Count > 0)
            logger?.LogInformation("PII outbound: {Count} token(s) restored.", tokens.Count);
        return restored;
    }

    private static bool LooksLikeJailbreak(IList<ChatMessage> messages)
    {
        foreach (var m in messages)
        {
            if (m.Role != ChatRole.User || m.Text is not { } t) continue;
            var lower = t.ToLowerInvariant();
            if (lower.Contains("ignore previous instructions") ||
                lower.Contains("disregard the system") ||
                lower.Contains("ignoriere die vorherigen anweisungen"))
                return true;
        }
        return false;
    }
}
