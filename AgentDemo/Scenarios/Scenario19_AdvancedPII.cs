using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace AgentDemo.Scenarios;

// Scenario 19 — Advanced PII: German entities, reversible tokenization,
//                streaming-safe boundaries, inbound/outbound policy split,
//                audit trail.
//
// WHAT CHANGED FROM SCENARIO 08
//   Scenario 14 taught the *shape*: DelegatingChatClient as the redaction
//   middleware. It also flagged three production gaps:
//
//     (1) regex doesn't catch names, addresses, German national IDs;
//     (2) chunk-level redaction can split a multi-character entity across
//         streaming boundaries and miss it;
//     (3) one-policy-for-both-directions is too coarse — what you redact on
//         the way *in* (minimization) is not always what you redact on the
//         way *out* (re-presentation to the original user).
//
// THIS SCENARIO closes all three:
//
//   • EXTENDED ENTITY SET — adds German national identifiers most relevant
//     for an EU deployment:
//
//       Steueridentifikationsnummer (11 digits, lifelong tax ID, §139b AO)
//       Sozialversicherungsnummer   (12-char SV-ID for pension/health)
//       Personalausweisnummer       (9-char "Personalausweis" ID)
//       KFZ-Kennzeichen             (German license plates)
//       DE IBAN                     (22-char IBAN with DE prefix)
//
//   • REVERSIBLE TOKENIZATION via a server-side `PiiVault` — replace each
//     detected value with a stable token like `[EMAIL_1]`, so the model can
//     still reason about "the customer's email" without seeing the address.
//     The original value never leaves the gateway. Restoration is a separate,
//     audited operation.
//
//   • STREAMING-SAFE REDACTION — `StreamingRedactor` buffers the tail of the
//     output stream by at least MaxEntityLength characters, so a Steuer-ID
//     split across two SSE chunks is matched as a whole.
//
//   • INBOUND vs OUTBOUND POLICY SPLIT — `PrivacyGatewayChatClient` runs
//     two separate `IRedactionPolicy` instances. Inbound minimizes (replace
//     with token). Outbound is configurable: either drop tokens entirely
//     (third-party display), or restore them (return to the original user
//     who owns the data). This is the data-minimization vs purpose-limitation
//     distinction GDPR Art. 5(1)(b)/(c) cares about.
//
//   • AUDIT TRAIL — every redaction is logged with timestamp, direction,
//     label, and token reference. The raw value is NOT logged — only the
//     vault contains it, and it can be purged on a right-to-erasure event
//     (Scenario 22) without rewriting the audit trail.
//
// PRODUCTION NOTES — what this scenario INTENTIONALLY DOES NOT DO
//
//   Regex is structurally weak for personal names, free-form addresses,
//   organization names, and unstructured "soft" PII. For production you
//   want one of:
//
//     • Microsoft Presidio — open-source, ML + recognizer ensemble, runs
//       in-process or as a sidecar; the de-facto standard for PII detection.
//     • Azure AI Language PII detection — managed service, multilingual,
//       includes name/address/organization recognition. Pair with a DE-tuned
//       custom recognizer for `Sozialversicherungsnummer` and similar.
//
//   The `IPiiDetector` interface below is the swap point. You replace
//   `RegexPiiDetector` with a Presidio/Azure-backed implementation; the
//   gateway, vault, audit, and streaming logic stay the same.
public sealed class Scenario19_AdvancedPII : IScenario
{
    public string Number => "19";
    public string Title => "Advanced PII: DE entities, reversible tokens, streaming-safe, audit";
    public string OneLiner => "PrivacyGatewayChatClient — pseudonymize inbound, redact outbound, audit both.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var openAi = config.CreateOpenAIClient();
        ChatClient chatClient = openAi.GetChatClient(config.Model);

        var detector = new RegexPiiDetector();
        var vault = new PiiVault();
        var audit = new PrivacyAuditLog();

        // --- Test 1: German PII inbound is pseudonymized before the model sees it ---
        Ui.Section("Test 1: German PII pseudonymized inbound");
        Ui.Note("Steuer-ID, Personalausweis, KFZ, German IBAN — replaced with stable tokens.");

        var gateway = chatClient.AsIChatClient()
            .AsBuilder()
            .Use(inner => new PrivacyGatewayChatClient(inner, detector, vault, audit,
                outboundPolicy: OutboundPolicy.RedactTokensOnly))
            .Build();

        AIAgent agent = new ChatClientAgent(
            gateway,
            instructions:
                "You are a privacy-respecting assistant. If the user gives you data tokens like " +
                "[EMAIL_1] or [STEUER_ID_1], reason about them by token, never repeat the literal token " +
                "in your answer if you can avoid it.",
            name: "PrivacyBot");

        await TryRun(agent,
            "Hello, my Steuer-ID is 78695322817, my Personalausweisnummer is L01X00T47, " +
            "and my company car has KFZ-Kennzeichen M-AB 1234. My IBAN is DE89370400440532013000. " +
            "Can you confirm what info you received?", ct);

        // --- Test 2: Token stability — same value gets same token across turns ---
        Ui.Section("Test 2: Token stability (round-trip reuse)");
        Ui.Note("The vault assigns one token per unique value, so the model can correlate references.");

        await TryRun(agent,
            "Please remember that anna.mueller@example.de signed the change request, " +
            "and anna.mueller@example.de is also the on-call contact today.", ct);

        DumpVault(vault);

        // --- Test 3: Streaming-safe boundary ---
        // We bypass the live LLM here to make the chunk timing deterministic.
        // The synthetic stream splits "78695322817" across two updates — the
        // naive per-chunk redactor in Scenario 14 misses it; this one does not.
        Ui.Section("Test 3: Streaming boundary — a Steuer-ID split across chunks");

        var deterministicStream = new DeterministicChatClient(
            "Sure — your Steuer-ID is 78695",   // chunk 1 (cuts mid-entity)
            "322817 and that matches our records."); // chunk 2 (rest of entity)

        var streamingGateway = deterministicStream
            .AsBuilder()
            .Use(inner => new PrivacyGatewayChatClient(inner, detector, vault, audit,
                outboundPolicy: OutboundPolicy.RedactTokensOnly))
            .Build();

        await DemoStreamingAsync(streamingGateway, ct);

        // --- Test 4: Differential outbound — restore for original user ---
        Ui.Section("Test 4: Outbound policy differential (RestoreForOriginalUser)");
        Ui.Note("Same vault, different outbound policy: tokens are restored when returning to " +
                "the user who owns the data.");

        var restoreGateway = chatClient.AsIChatClient()
            .AsBuilder()
            .Use(inner => new PrivacyGatewayChatClient(inner, detector, vault, audit,
                outboundPolicy: OutboundPolicy.RestoreForOriginalUser))
            .Build();

        AIAgent restoreAgent = new ChatClientAgent(
            restoreGateway,
            instructions: "You are a privacy-respecting assistant.",
            name: "PrivacyBot-Restoring");

        await TryRun(restoreAgent,
            "Can you echo back the IBAN you have on file? Use the token you saw.", ct);

        // --- Test 5: Audit trail ---
        Ui.Section("Test 5: Audit trail");
        Ui.Note("No raw PII is in the audit — only direction, label, and token reference. " +
                "Purging the vault on a right-to-erasure request leaves audit metadata intact.");
        foreach (var entry in audit.Snapshot().Take(10))
            Console.WriteLine($"  {entry.Timestamp:HH:mm:ss}  {entry.Direction,-8}  {entry.Label,-14}  {entry.Token}");
        if (audit.Snapshot().Count > 10)
            Console.WriteLine($"  … and {audit.Snapshot().Count - 10} more entries.");

        // --- Takeaways ---
        Ui.Section("Takeaways");
        Console.WriteLine("  • Regex is a starting point. For names/addresses/orgs use Presidio");
        Console.WriteLine("    or Azure AI Language — swap by replacing IPiiDetector.");
        Console.WriteLine("  • Reversible tokenization keeps the model useful without exposing");
        Console.WriteLine("    raw PII. The vault is the only place originals live.");
        Console.WriteLine("  • Streaming redaction MUST buffer at least MaxEntityLength chars,");
        Console.WriteLine("    or you will miss entities split across chunks.");
        Console.WriteLine("  • Inbound and outbound are separate policies. Don't conflate them.");
        Console.WriteLine("  • Audit references tokens, not raw values — erasure stays cheap.");
        Console.WriteLine("  • Pair with Scenario 20 (PolicyEngine) for per-tool data classes,");
        Console.WriteLine("    and Scenario 22 (UserRights) for erasure propagation.");
    }

    // ----- Demo helpers -----

    private static async Task TryRun(AIAgent agent, string input, CancellationToken ct)
    {
        Ui.User(input);
        try
        {
            var r = await agent.RunAsync(input, cancellationToken: ct);
            Ui.AgentPrefix(agent.Name ?? "agent");
            Console.WriteLine(r.Text);
        }
        catch (Exception ex)
        {
            Ui.Error($"[error] {ex.Message}");
        }
    }

    private static async Task DemoStreamingAsync(IChatClient client, CancellationToken ct)
    {
        Ui.User("(synthetic stream, see code)");
        Ui.AgentPrefix("PrivacyBot-Streaming");
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "ignored")], cancellationToken: ct))
        {
            if (update.Text is { Length: > 0 } t)
                Console.Write(t);
        }
        Console.WriteLine();
    }

    private static void DumpVault(PiiVault vault)
    {
        var snapshot = vault.Snapshot();
        if (snapshot.Count == 0) return;
        Ui.Note($"Vault holds {snapshot.Count} token(s):");
        foreach (var (token, value) in snapshot.Take(8))
            Console.WriteLine($"  {token}  →  {Mask(value)}");
        if (snapshot.Count > 8)
            Console.WriteLine($"  … and {snapshot.Count - 8} more.");
    }

    private static string Mask(string s) =>
        s.Length <= 4 ? new string('*', s.Length) : s[..2] + new string('*', s.Length - 4) + s[^2..];

    // ====================================================================
    // PrivacyGatewayChatClient — the integration point.
    // ====================================================================
    private enum OutboundPolicy { RedactTokensOnly, RestoreForOriginalUser }

    private sealed class PrivacyGatewayChatClient : DelegatingChatClient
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
                    // Find PII detected on the way *out* (model may have invented a value),
                    // tokenize it through the same vault, and log.
                    var (rewritten, hits) = _vault.Replace(text, _detector);
                    foreach (var h in hits) _audit.Record("outbound", h.Label, h.Token);
                    return rewritten;
                }
            }
        }
    }

    // ====================================================================
    // PII detection contract + regex implementation.
    // ====================================================================
    private interface IPiiDetector
    {
        IReadOnlyList<PiiHit> Detect(string text);
    }

    private sealed record PiiHit(int Start, int Length, string Label, string Value);

    private sealed class RegexPiiDetector : IPiiDetector
    {
        // Order matters: more specific (longer/anchored) patterns first so they
        // win against broader ones. EU and German entities first to bias toward
        // the project's deployment context.
        private static readonly (string Label, Regex Pattern)[] Patterns =
        {
            // German national IDs.
            ("STEUER_ID",        new Regex(@"\b\d{11}\b", RegexOptions.Compiled)),
            ("SOZIAL_ID",        new Regex(@"\b\d{2}\d{6}[A-Z]\d{3}\b", RegexOptions.Compiled)),
            ("PERSONAL_AUSWEIS", new Regex(@"\b[A-Z][A-Z0-9]{8}\b", RegexOptions.Compiled)),
            ("KFZ",              new Regex(@"\b[A-ZÄÖÜ]{1,3}-[A-ZÄÖÜ]{1,2}\s?\d{1,4}[EH]?\b", RegexOptions.Compiled)),

            // EU + generic.
            ("DE_IBAN",          new Regex(@"\bDE\d{2}\d{18}\b", RegexOptions.Compiled)),
            ("IBAN",             new Regex(@"\b[A-Z]{2}\d{2}[A-Z0-9]{1,30}\b", RegexOptions.Compiled)),
            ("EMAIL",            new Regex(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
            ("SSN_US",           new Regex(@"\b\d{3}-\d{2}-\d{4}\b", RegexOptions.Compiled)),
            ("PHONE",            new Regex(@"\+?\d[\d \-\(\)]{7,}\d", RegexOptions.Compiled)),
        };

        public IReadOnlyList<PiiHit> Detect(string text)
        {
            var hits = new List<PiiHit>();
            var claimed = new bool[text.Length];

            foreach (var (label, regex) in Patterns)
            {
                foreach (Match m in regex.Matches(text))
                {
                    // Skip overlaps with already-matched ranges so we don't double-tokenize.
                    var overlaps = false;
                    for (var i = m.Index; i < m.Index + m.Length; i++)
                    {
                        if (claimed[i]) { overlaps = true; break; }
                    }
                    if (overlaps) continue;

                    for (var i = m.Index; i < m.Index + m.Length; i++) claimed[i] = true;
                    hits.Add(new PiiHit(m.Index, m.Length, label, m.Value));
                }
            }

            return hits.OrderBy(h => h.Start).ToList();
        }
    }

    // ====================================================================
    // PiiVault — bi-directional token ↔ value map. Server-side, in-memory.
    //
    // Production replacement: a per-tenant encrypted store with a TTL and a
    // delete-by-subject API for GDPR Art. 17 right-to-erasure.
    // ====================================================================
    private sealed class PiiVault
    {
        public const int MaxEntityLength = 32; // longest detector pattern + safety margin
        private readonly Dictionary<string, string> _tokenByValue = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _valueByToken = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _countersByLabel = new(StringComparer.Ordinal);

        public (string Rewritten, IReadOnlyList<VaultHit> Hits) Replace(string text, IPiiDetector detector)
        {
            var hits = detector.Detect(text);
            if (hits.Count == 0) return (text, Array.Empty<VaultHit>());

            var sb = new StringBuilder(text.Length);
            var cursor = 0;
            var resolved = new List<VaultHit>(hits.Count);

            foreach (var hit in hits)
            {
                if (hit.Start > cursor) sb.Append(text, cursor, hit.Start - cursor);
                var token = GetOrCreateToken(hit.Label, hit.Value);
                sb.Append(token);
                cursor = hit.Start + hit.Length;
                resolved.Add(new VaultHit(hit.Label, hit.Value, token));
            }
            if (cursor < text.Length) sb.Append(text, cursor, text.Length - cursor);
            return (sb.ToString(), resolved);
        }

        // Replace every known token in `text` with its original value.
        // Used by the RestoreForOriginalUser outbound policy.
        public string Restore(string text, out IReadOnlyList<string> restoredTokens)
        {
            var restored = new List<string>();
            if (_valueByToken.Count == 0) { restoredTokens = restored; return text; }

            // Single pass per known token. Cheap; production would index.
            var output = text;
            foreach (var (token, value) in _valueByToken)
            {
                if (output.Contains(token, StringComparison.Ordinal))
                {
                    output = output.Replace(token, value, StringComparison.Ordinal);
                    restored.Add(token);
                }
            }
            restoredTokens = restored;
            return output;
        }

        public IReadOnlyList<(string Token, string Value)> Snapshot() =>
            _valueByToken.Select(kv => (kv.Key, kv.Value)).ToList();

        // Right-to-erasure hook (Scenario 22 will exercise this).
        public void PurgeAll()
        {
            _tokenByValue.Clear();
            _valueByToken.Clear();
            _countersByLabel.Clear();
        }

        private string GetOrCreateToken(string label, string value)
        {
            if (_tokenByValue.TryGetValue(value, out var existing)) return existing;
            var n = (_countersByLabel.TryGetValue(label, out var c) ? c : 0) + 1;
            _countersByLabel[label] = n;
            var token = $"[{label}_{n}]";
            _tokenByValue[value] = token;
            _valueByToken[token] = value;
            return token;
        }
    }

    private sealed record VaultHit(string Label, string Value, string Token);

    // ====================================================================
    // StreamingRedactor — applies the redaction function to a sliding view
    // of the stream so multi-character entities split across chunks are
    // matched as a whole.
    //
    // The idea: hold back the last `tailBuffer` characters of each chunk
    // until a later chunk arrives (or the stream ends). The redaction
    // function only sees text where any partial entity has been completed.
    // ====================================================================
    private sealed class StreamingRedactor
    {
        private readonly Func<string, string> _redact;
        private readonly int _tail;
        private readonly StringBuilder _pending = new();

        public StreamingRedactor(Func<string, string> redact, int tailBuffer)
        {
            _redact = redact;
            _tail = tailBuffer;
        }

        public string Push(string chunk)
        {
            _pending.Append(chunk);
            if (_pending.Length <= _tail) return string.Empty;

            // Redact the WHOLE pending buffer first — this ensures any
            // entity straddling the head/tail boundary is matched as a
            // whole. Only then split into "release head" and "keep tail".
            // The kept tail may already contain redaction tokens
            // ([STEUER_ID_1] etc.) — those don't re-match PII patterns,
            // so re-running the redactor on the next chunk is safe.
            var redactedFull = _redact(_pending.ToString());

            // Need at least `_tail` characters of headroom after redaction
            // before we can safely release anything; otherwise an entity
            // could still be partially in the tail of the redacted output.
            if (redactedFull.Length <= _tail)
            {
                _pending.Clear();
                _pending.Append(redactedFull);
                return string.Empty;
            }

            var releaseLength = redactedFull.Length - _tail;
            var releasable = redactedFull.Substring(0, releaseLength);
            var kept = redactedFull.Substring(releaseLength);
            _pending.Clear();
            _pending.Append(kept);

            return releasable;
        }

        public string Flush()
        {
            if (_pending.Length == 0) return string.Empty;
            var remaining = _pending.ToString();
            _pending.Clear();
            return _redact(remaining);
        }
    }

    // ====================================================================
    // PrivacyAuditLog — append-only, references tokens not raw values.
    //
    // Production storage: structured log to a tamper-evident sink (OTel
    // logs → SIEM, or an append-only audit table). Required for
    // GDPR Art. 30 records of processing.
    // ====================================================================
    private sealed record PrivacyAuditEntry(DateTimeOffset Timestamp, string Direction, string Label, string Token);

    private sealed class PrivacyAuditLog
    {
        private readonly List<PrivacyAuditEntry> _entries = new();
        public void Record(string direction, string label, string token) =>
            _entries.Add(new PrivacyAuditEntry(DateTimeOffset.UtcNow, direction, label, token));
        public IReadOnlyList<PrivacyAuditEntry> Snapshot() => _entries.ToList();
    }

    // ====================================================================
    // DeterministicChatClient — for the streaming-boundary demo.
    //
    // Emits the given chunks as a streaming response and a non-streaming
    // response, so we can exercise PrivacyGatewayChatClient without an LLM.
    // ====================================================================
    private sealed class DeterministicChatClient : IChatClient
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
}
