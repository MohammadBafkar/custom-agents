using System.Text;

namespace AgentDemo.Support.Pii;

// Bi-directional token ↔ value map. Server-side, in-memory, dev-only.
//
// Production replacement: a per-tenant encrypted store with a TTL and a
// delete-by-subject API for GDPR Art. 17 right-to-erasure. The OneOSAssistant
// project shows the per-tenant variant — same shape, tenant-partitioned.

public sealed record VaultHit(string Label, string Value, string Token);

public sealed class PiiVault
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

    // Right-to-erasure hook (Scenario 22 exercises this).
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
