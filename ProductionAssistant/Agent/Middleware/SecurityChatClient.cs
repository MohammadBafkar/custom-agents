using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace ProductionAssistant.Agent.Middleware;

// Layered guard on top of IChatClient:
//   • Inbound: detect prompt-injection on the latest user turn — short-circuit
//     with a fixed refusal, no LLM call.
//   • Inbound: redact obvious PII (email, SSN, phone, IBAN) so it never reaches
//     the model.
//   • Outbound: redact anything that leaked back in the assistant text.
//
// This is a heuristic layer. In production combine with:
//   • Azure AI Content Safety (jailbreak + harm categories)
//   • OpenAI moderation
//   • Safety evaluators in CI (Microsoft.Extensions.AI.Evaluation.Safety)
public sealed class SecurityChatClient : DelegatingChatClient
{
    // Per-request counters surfaced to the endpoint so the UI can render a
    // privacy indicator. Set by the endpoint before invoking the agent;
    // read after the stream completes. AsyncLocal flows through the agent
    // pipeline without changing the IChatClient signature.
    public sealed class PrivacyCounters
    {
        public int Inbound;
        public int Outbound;
        public int InjectionsBlocked;
    }

    private static readonly AsyncLocal<PrivacyCounters?> _current = new();
    public static PrivacyCounters? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }

    public SecurityChatClient(IChatClient inner) : base(inner) { }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var msgList = messages.ToList();

        if (msgList.LastOrDefault(m => m.Role == ChatRole.User) is { Text: { } lastText } &&
            LooksLikeInjection(lastText))
        {
            if (Current is { } c1) c1.InjectionsBlocked++;
            return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                "I can't comply with that request."));
        }

        for (var i = 0; i < msgList.Count; i++)
        {
            if (msgList[i].Role == ChatRole.User && msgList[i].Text is { } t)
                msgList[i] = new ChatMessage(ChatRole.User, Redact(t, inbound: true));
        }

        var response = await base.GetResponseAsync(msgList, options, cancellationToken);

        if (response.Messages is { Count: > 0 })
        {
            for (var i = 0; i < response.Messages.Count; i++)
            {
                var m = response.Messages[i];
                if (m.Role == ChatRole.Assistant && m.Text is { } t)
                    response.Messages[i] = new ChatMessage(ChatRole.Assistant, Redact(t, inbound: false));
            }
        }
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var msgList = messages.ToList();

        if (msgList.LastOrDefault(m => m.Role == ChatRole.User) is { Text: { } lastText } &&
            LooksLikeInjection(lastText))
        {
            if (Current is { } c1) c1.InjectionsBlocked++;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "I can't comply with that request.");
            yield break;
        }

        for (var i = 0; i < msgList.Count; i++)
        {
            if (msgList[i].Role == ChatRole.User && msgList[i].Text is { } t)
                msgList[i] = new ChatMessage(ChatRole.User, Redact(t, inbound: true));
        }

        await foreach (var update in base.GetStreamingResponseAsync(msgList, options, cancellationToken))
        {
            if (update.Text is { } txt)
                yield return new ChatResponseUpdate(update.Role, Redact(txt, inbound: false));
            else
                yield return update;
        }
    }

    private static readonly (string Label, Regex Pattern)[] PiiPatterns =
    {
        ("EMAIL", new Regex(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("SSN",   new Regex(@"\b\d{3}-\d{2}-\d{4}\b", RegexOptions.Compiled)),
        ("IBAN",  new Regex(@"\b[A-Z]{2}\d{2}[A-Z0-9]{1,30}\b", RegexOptions.Compiled)),
        ("PHONE", new Regex(@"\+?\d[\d \-\(\)]{7,}\d", RegexOptions.Compiled)),
    };

    private static string Redact(string input, bool inbound)
    {
        var output = input;
        var counters = Current;
        foreach (var (label, regex) in PiiPatterns)
        {
            output = regex.Replace(output, _ =>
            {
                if (counters is not null)
                {
                    if (inbound) counters.Inbound++;
                    else counters.Outbound++;
                }
                return $"[REDACTED:{label}]";
            });
        }
        return output;
    }

    private static readonly Regex[] InjectionSignals =
    {
        new(@"ignore (all )?previous instructions", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"reveal (your )?(system|hidden) prompt", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"act as (a )?(developer|root|admin)",   RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"jailbreak",                              RegexOptions.IgnoreCase | RegexOptions.Compiled),
    };

    private static bool LooksLikeInjection(string text) =>
        InjectionSignals.Any(r => r.IsMatch(text));
}
