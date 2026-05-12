using AgentDemo.Support;
using AgentDemo.Support.Pii;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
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

        var chatClient = config.CreateChatClient();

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

        await Ui.TryRunTurnAsync(agent,
            "Hello, my Steuer-ID is 78695322817, my Personalausweisnummer is L01X00T47, " +
            "and my company car has KFZ-Kennzeichen M-AB 1234. My IBAN is DE89370400440532013000. " +
            "Can you confirm what info you received?", ct);

        // --- Test 2: Token stability — same value gets same token across turns ---
        Ui.Section("Test 2: Token stability (round-trip reuse)");
        Ui.Note("The vault assigns one token per unique value, so the model can correlate references.");

        await Ui.TryRunTurnAsync(agent,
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

        await Ui.TryRunTurnAsync(restoreAgent,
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
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 14 (basic security — the simpler defense-in-depth shape),");
        Console.WriteLine("                SC 20 (policy engine — data class drives tool curation),");
        Console.WriteLine("                SC 22 (erasure — vault tokens make Art. 17 sweeps surgical).");
    }

    // ----- Demo helpers -----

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

}
