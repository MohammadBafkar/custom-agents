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
// The in-memory map is dev-only. Production replacement: a per-tenant
// encrypted store with TTL, GDPR-Art.17 erase-by-subject, and audit logging.

public sealed record PiiHit(int Start, int Length, string Label, string Value);
public sealed record VaultHit(string Label, string Value, string Token);

public interface IPiiDetector
{
    IReadOnlyList<PiiHit> Detect(string text);
}

public sealed class RegexPiiDetector : IPiiDetector
{
    public const int MaxEntityLength = 64;

    private static readonly (string Label, Regex Pattern)[] Patterns =
    {
        ("STEUER_ID",        new Regex(@"\b\d{11}\b", RegexOptions.Compiled)),
        ("SOZIAL_ID",        new Regex(@"\b\d{2}\d{6}[A-Z]\d{3}\b", RegexOptions.Compiled)),
        ("PERSONAL_AUSWEIS", new Regex(@"\b[A-Z][A-Z0-9]{8}\b", RegexOptions.Compiled)),
        ("KFZ",              new Regex(@"\b[A-ZÄÖÜ]{1,3}-[A-ZÄÖÜ]{1,2}\s?\d{1,4}[EH]?\b", RegexOptions.Compiled)),
        ("DE_IBAN",          new Regex(@"\bDE\d{2}\d{18}\b", RegexOptions.Compiled)),
        ("IBAN",             new Regex(@"\b[A-Z]{2}\d{2}[A-Z0-9]{1,30}\b", RegexOptions.Compiled)),
        ("EMAIL",            new Regex(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("SSN_US",           new Regex(@"\b\d{3}-\d{2}-\d{4}\b", RegexOptions.Compiled)),
        ("PHONE",            new Regex(@"\+?\d[\d \-\(\)]{7,}\d", RegexOptions.Compiled)),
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
    private readonly ConcurrentDictionary<string, string> _tokenByValue = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _valueByToken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _countersByLabel = new(StringComparer.Ordinal);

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

    public string Restore(string text, out IReadOnlyList<string> restoredTokens)
    {
        var restored = new List<string>();
        if (_valueByToken.IsEmpty) { restoredTokens = restored; return text; }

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

    public void PurgeAll()
    {
        _tokenByValue.Clear();
        _valueByToken.Clear();
        _countersByLabel.Clear();
    }

    private string GetOrCreateToken(string label, string value)
    {
        if (_tokenByValue.TryGetValue(value, out var existing)) return existing;
        var n = _countersByLabel.AddOrUpdate(label, 1, (_, c) => c + 1);
        var token = $"[{label}_{n}]";
        _tokenByValue[value] = token;
        _valueByToken[token] = value;
        return token;
    }
}
