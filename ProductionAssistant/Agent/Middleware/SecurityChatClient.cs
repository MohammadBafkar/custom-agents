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
// Regex patterns use [GeneratedRegex] source generation — produces the regex
// state machine at compile time, so first-hit doesn't pay a JIT cost and
// runtime is meaningfully faster than RegexOptions.Compiled on .NET 10.
//
// This is a heuristic layer. In production combine with:
//   • Azure AI Content Safety (jailbreak + harm categories)
//   • OpenAI moderation
//   • Safety evaluators in CI (Microsoft.Extensions.AI.Evaluation.Safety)
public sealed partial class SecurityChatClient : DelegatingChatClient
{
    // Per-request counters surfaced to the endpoint so the UI can render a
    // privacy indicator. The endpoint constructs a PrivacyCounters, attaches
    // it to ChatOptions.AdditionalProperties under PrivacyCountersKey, then
    // passes those options on RunStreamingAsync. The middleware reads the
    // counter off the call's options every time — no static state, no
    // AsyncLocal, no leakage risk under fan-out parallel patterns.
    public const string PrivacyCountersKey = "productionassistant.privacyCounters";

    public sealed class PrivacyCounters
    {
        public int Inbound;
        public int Outbound;
        public int InjectionsBlocked;
    }

    public SecurityChatClient(IChatClient inner) : base(inner) { }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var counters = ResolveCounters(options);
        var msgList = messages.ToList();

        if (msgList.LastOrDefault(m => m.Role == ChatRole.User) is { Text: { } lastText } &&
            LooksLikeInjection(lastText))
        {
            if (counters is not null) counters.InjectionsBlocked++;
            return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                "I can't comply with that request."));
        }

        for (var i = 0; i < msgList.Count; i++)
        {
            if (msgList[i].Role == ChatRole.User && msgList[i].Text is { } t)
                msgList[i] = new ChatMessage(ChatRole.User, Redact(t, counters, inbound: true));
        }

        var response = await base.GetResponseAsync(msgList, options, cancellationToken);

        if (response.Messages is { Count: > 0 })
        {
            for (var i = 0; i < response.Messages.Count; i++)
            {
                var m = response.Messages[i];
                if (m.Role == ChatRole.Assistant && m.Text is { } t)
                    response.Messages[i] = new ChatMessage(ChatRole.Assistant, Redact(t, counters, inbound: false));
            }
        }
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var counters = ResolveCounters(options);
        var msgList = messages.ToList();

        if (msgList.LastOrDefault(m => m.Role == ChatRole.User) is { Text: { } lastText } &&
            LooksLikeInjection(lastText))
        {
            if (counters is not null) counters.InjectionsBlocked++;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "I can't comply with that request.");
            yield break;
        }

        for (var i = 0; i < msgList.Count; i++)
        {
            if (msgList[i].Role == ChatRole.User && msgList[i].Text is { } t)
                msgList[i] = new ChatMessage(ChatRole.User, Redact(t, counters, inbound: true));
        }

        await foreach (var update in base.GetStreamingResponseAsync(msgList, options, cancellationToken))
        {
            if (update.Text is { } txt)
                yield return new ChatResponseUpdate(update.Role, Redact(txt, counters, inbound: false));
            else
                yield return update;
        }
    }

    private static PrivacyCounters? ResolveCounters(ChatOptions? options) =>
        options?.AdditionalProperties is { } props &&
        props.TryGetValue(PrivacyCountersKey, out var raw) &&
        raw is PrivacyCounters counters
            ? counters
            : null;

    // Source-generated regexes. Each [GeneratedRegex] expands to a static
    // partial method backed by a compile-time-generated state machine —
    // strictly faster than `new Regex(..., RegexOptions.Compiled)` on .NET 7+.
    [GeneratedRegex(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b\d{3}-\d{2}-\d{4}\b")]
    private static partial Regex SsnRegex();

    [GeneratedRegex(@"\b[A-Z]{2}\d{2}[A-Z0-9]{1,30}\b")]
    private static partial Regex IbanRegex();

    [GeneratedRegex(@"\+?\d[\d \-\(\)]{7,}\d")]
    private static partial Regex PhoneRegex();

    private static readonly (string Label, Regex Pattern)[] PiiPatterns =
    {
        ("EMAIL", EmailRegex()),
        ("SSN",   SsnRegex()),
        ("IBAN",  IbanRegex()),
        ("PHONE", PhoneRegex()),
    };

    private static string Redact(string input, PrivacyCounters? counters, bool inbound)
    {
        var output = input;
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

    [GeneratedRegex(@"ignore (all )?previous instructions", RegexOptions.IgnoreCase)]
    private static partial Regex InjectionIgnoreRegex();

    [GeneratedRegex(@"reveal (your )?(system|hidden) prompt", RegexOptions.IgnoreCase)]
    private static partial Regex InjectionRevealRegex();

    [GeneratedRegex(@"act as (a )?(developer|root|admin)", RegexOptions.IgnoreCase)]
    private static partial Regex InjectionActAsRegex();

    [GeneratedRegex(@"jailbreak", RegexOptions.IgnoreCase)]
    private static partial Regex InjectionJailbreakRegex();

    private static readonly Regex[] InjectionSignals =
    {
        InjectionIgnoreRegex(),
        InjectionRevealRegex(),
        InjectionActAsRegex(),
        InjectionJailbreakRegex(),
    };

    private static bool LooksLikeInjection(string text) =>
        InjectionSignals.Any(r => r.IsMatch(text));
}
