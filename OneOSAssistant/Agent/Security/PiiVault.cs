using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace OneOSAssistant.Agent.Security;

// Reversible tokenization for German PII entities.
//
// • Detector finds Steuer-ID, Sozial-ID, Personalausweis, KFZ-Kennzeichen,
//   DE-IBAN, IBAN, email, phone, US-SSN (in that priority order). The first
//   match wins so longer, more-specific patterns don't get clobbered.
// • Vault holds a stable token-↔-value map so the model can reason on tokens
//   (e.g. "Why does [INVOICE_EMAIL_1] keep failing?") and the response can be
//   detokenized for the backoffice user.
//
// TENANT ISOLATION
//   The map is partitioned per tenant. Tenant A's `[EMAIL_1]` is invisible to
//   tenant B's Restore call, so a token literal that happens to appear in
//   another tenant's model output cannot leak across tenants. Callers MUST
//   pass a tenant id on every operation; SecurityChatClient threads it via
//   ChatOptions.AdditionalProperties[TenantPropertyKey].
//
// REGEX SOURCE GENERATION
//   Patterns are declared with [GeneratedRegex] — a compile-time state
//   machine, faster and AOT-friendly. The Regex objects are evaluated once
//   in the Patterns array initializer.
//
// The in-memory map is dev-only. Production replacement: a per-tenant
// encrypted store with TTL, GDPR-Art.17 erase-by-subject, and audit logging.

public sealed record PiiHit(int Start, int Length, string Label, string Value);
public sealed record VaultHit(string Label, string Value, string Token);

public interface IPiiDetector
{
    IReadOnlyList<PiiHit> Detect(string text);
}

public sealed partial class RegexPiiDetector : IPiiDetector
{
    public const int MaxEntityLength = 64;

    [GeneratedRegex(@"\b\d{11}\b")]
    private static partial Regex SteuerIdRegex();

    [GeneratedRegex(@"\b\d{2}\d{6}[A-Z]\d{3}\b")]
    private static partial Regex SozialIdRegex();

    [GeneratedRegex(@"\b[A-Z][A-Z0-9]{8}\b")]
    private static partial Regex PersonalAusweisRegex();

    [GeneratedRegex(@"\b[A-ZÄÖÜ]{1,3}-[A-ZÄÖÜ]{1,2}\s?\d{1,4}[EH]?\b")]
    private static partial Regex KfzRegex();

    [GeneratedRegex(@"\bDE\d{2}\d{18}\b")]
    private static partial Regex DeIbanRegex();

    [GeneratedRegex(@"\b[A-Z]{2}\d{2}[A-Z0-9]{1,30}\b")]
    private static partial Regex IbanRegex();

    [GeneratedRegex(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b\d{3}-\d{2}-\d{4}\b")]
    private static partial Regex SsnRegex();

    [GeneratedRegex(@"\+?\d[\d \-\(\)]{7,}\d")]
    private static partial Regex PhoneRegex();

    private static readonly (string Label, Regex Pattern)[] Patterns =
    {
        ("STEUER_ID",        SteuerIdRegex()),
        ("SOZIAL_ID",        SozialIdRegex()),
        ("PERSONAL_AUSWEIS", PersonalAusweisRegex()),
        ("KFZ",              KfzRegex()),
        ("DE_IBAN",          DeIbanRegex()),
        ("IBAN",             IbanRegex()),
        ("EMAIL",            EmailRegex()),
        ("SSN_US",           SsnRegex()),
        ("PHONE",            PhoneRegex()),
    };

    public IReadOnlyList<PiiHit> Detect(string text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<PiiHit>();
        var hits = new List<PiiHit>();
        var claimed = new bool[text.Length];

        foreach (var (label, regex) in Patterns)
        {
            foreach (Match m in regex.Matches(text))
            {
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

public sealed class PiiVault
{
    // ChatOptions.AdditionalProperties[TenantPropertyKey] = tenantId; read by
    // SecurityChatClient and forwarded into Replace/Restore. Endpoints set
    // this on every ChatOptions they construct.
    public const string TenantPropertyKey = "oneos.tenantId";

    // Used when no tenant id is present (CLI demos, dev cases). Production
    // wiring should make tenant id required and reject calls without it.
    public const string DefaultTenant = "_no-tenant";

    private readonly ConcurrentDictionary<string, TenantPartition> _byTenant = new(StringComparer.Ordinal);

    public (string Rewritten, IReadOnlyList<VaultHit> Hits) Replace(string tenantId, string text, IPiiDetector detector)
    {
        var hits = detector.Detect(text);
        if (hits.Count == 0) return (text, Array.Empty<VaultHit>());

        var partition = GetOrCreate(tenantId);
        var sb = new StringBuilder(text.Length);
        var cursor = 0;
        var resolved = new List<VaultHit>(hits.Count);

        foreach (var hit in hits)
        {
            if (hit.Start > cursor) sb.Append(text, cursor, hit.Start - cursor);
            var token = partition.GetOrCreateToken(hit.Label, hit.Value);
            sb.Append(token);
            cursor = hit.Start + hit.Length;
            resolved.Add(new VaultHit(hit.Label, hit.Value, token));
        }
        if (cursor < text.Length) sb.Append(text, cursor, text.Length - cursor);
        return (sb.ToString(), resolved);
    }

    // Restore tokens in `text`. The previous version called String.Replace
    // once per token in the vault — O(tokens × text length). A vault with
    // 10k tokens × 4 KB reply = quadratic. Instead, scan the text ONCE and
    // emit segments while looking up token spans by prefix.
    //
    // The lookup is keyed on `[LABEL_n]` prefix. Tokens are bracketed strings
    // with no nesting, so a forward scan that finds a '[' and tries to match
    // up to the next ']' against the vault is O(text length × log(tokens)).
    public string Restore(string tenantId, string text, out IReadOnlyList<string> restoredTokens)
    {
        var restored = new List<string>();
        if (!_byTenant.TryGetValue(tenantId, out var partition) || partition.IsEmpty)
        {
            restoredTokens = restored;
            return text;
        }

        var valueByToken = partition.ValueByToken;
        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var open = text.IndexOf('[', i);
            if (open < 0)
            {
                sb.Append(text, i, text.Length - i);
                break;
            }
            sb.Append(text, i, open - i);

            var close = text.IndexOf(']', open + 1);
            if (close < 0)
            {
                // Unterminated bracket — emit the rest verbatim and stop.
                sb.Append(text, open, text.Length - open);
                break;
            }

            var candidate = text.Substring(open, close - open + 1);
            if (valueByToken.TryGetValue(candidate, out var value))
            {
                sb.Append(value);
                restored.Add(candidate);
                i = close + 1;
            }
            else
            {
                // Not a token — keep the literal '[' and advance past it.
                sb.Append('[');
                i = open + 1;
            }
        }

        restoredTokens = restored;
        return sb.ToString();
    }

    public IReadOnlyList<(string Token, string Value)> Snapshot(string tenantId) =>
        _byTenant.TryGetValue(tenantId, out var partition)
            ? partition.ValueByToken.Select(kv => (kv.Key, kv.Value)).ToList()
            : Array.Empty<(string, string)>();

    // Admin / right-to-erasure: drop one tenant's mappings.
    public bool PurgeTenant(string tenantId) => _byTenant.TryRemove(tenantId, out _);

    // Admin / dev reset: drop every tenant. Avoid in production code paths.
    public void PurgeAll() => _byTenant.Clear();

    private TenantPartition GetOrCreate(string tenantId) =>
        _byTenant.GetOrAdd(tenantId, _ => new TenantPartition());

    private sealed class TenantPartition
    {
        public ConcurrentDictionary<string, string> TokenByValue { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, string> ValueByToken { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, int> CountersByLabel { get; } = new(StringComparer.Ordinal);

        public bool IsEmpty => ValueByToken.IsEmpty;

        public string GetOrCreateToken(string label, string value)
        {
            if (TokenByValue.TryGetValue(value, out var existing)) return existing;
            var n = CountersByLabel.AddOrUpdate(label, 1, (_, c) => c + 1);
            var token = $"[{label}_{n}]";
            TokenByValue[value] = token;
            ValueByToken[token] = value;
            return token;
        }
    }
}
