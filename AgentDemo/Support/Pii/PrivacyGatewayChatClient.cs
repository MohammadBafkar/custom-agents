using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AgentDemo.Support.Pii;

// Outbound policy is the data-minimization vs purpose-limitation switch
// from GDPR Art. 5(1)(b)/(c):
//
//   • RedactTokensOnly — strip new PII the model produced; for third-party
//     display, telemetry, audit channels that should never see raw values.
//   • RestoreForOriginalUser — return tokens to their original values so
//     the data subject's own session shows real data, not pseudonyms.
public enum OutboundPolicy { RedactTokensOnly, RestoreForOriginalUser }

// IChatClient middleware that pseudonymizes inbound user text via the
// vault, then either redacts or restores on the way out — with
// streaming-safe boundary handling via StreamingRedactor.
public sealed class PrivacyGatewayChatClient : DelegatingChatClient
{
    private readonly IPiiDetector _detector;
    private readonly PiiVault _vault;
    private readonly PrivacyAuditLog _audit;
    private readonly OutboundPolicy _outbound;

    public PrivacyGatewayChatClient(
        IChatClient inner,
        IPiiDetector detector,
        PiiVault vault,
        PrivacyAuditLog audit,
        OutboundPolicy outboundPolicy) : base(inner)
    {
        _detector = detector;
        _vault = vault;
        _audit = audit;
        _outbound = outboundPolicy;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var pseudo = messages.Select(PseudonymizeInbound).ToList();
        var response = await base.GetResponseAsync(pseudo, options, cancellationToken);

        if (response.Messages is { Count: > 0 })
        {
            for (var i = 0; i < response.Messages.Count; i++)
            {
                var m = response.Messages[i];
                if (m.Role == ChatRole.Assistant && m.Text is { } t)
                    response.Messages[i] = new ChatMessage(ChatRole.Assistant, ApplyOutbound(t));
            }
        }
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var pseudo = messages.Select(PseudonymizeInbound).ToList();

        var redactor = new StreamingRedactor(text => ApplyOutbound(text), tailBuffer: PiiVault.MaxEntityLength);

        await foreach (var update in base.GetStreamingResponseAsync(pseudo, options, cancellationToken))
        {
            if (update.Text is { Length: > 0 } chunk)
            {
                var safe = redactor.Push(chunk);
                if (safe.Length > 0)
                    yield return new ChatResponseUpdate(update.Role, safe);
            }
            else
            {
                yield return update;
            }
        }

        var tail = redactor.Flush();
        if (tail.Length > 0)
            yield return new ChatResponseUpdate(ChatRole.Assistant, tail);
    }

    private ChatMessage PseudonymizeInbound(ChatMessage m)
    {
        if (m.Role != ChatRole.User || m.Text is not { } text) return m;
        var (rewritten, hits) = _vault.Replace(text, _detector);
        foreach (var h in hits) _audit.Record("inbound", h.Label, h.Token);
        return new ChatMessage(ChatRole.User, rewritten);
    }

    private string ApplyOutbound(string text)
    {
        switch (_outbound)
        {
            case OutboundPolicy.RestoreForOriginalUser:
            {
                var restored = _vault.Restore(text, out var restoredTokens);
                foreach (var token in restoredTokens) _audit.Record("restored", "", token);
                return restored;
            }
            case OutboundPolicy.RedactTokensOnly:
            default:
            {
                // PII detected on the way *out* (model may have invented a value)
                // gets tokenized through the same vault and logged.
                var (rewritten, hits) = _vault.Replace(text, _detector);
                foreach (var h in hits) _audit.Record("outbound", h.Label, h.Token);
                return rewritten;
            }
        }
    }
}
