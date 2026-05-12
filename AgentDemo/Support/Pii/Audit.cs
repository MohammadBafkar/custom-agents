namespace AgentDemo.Support.Pii;

// Append-only privacy audit. References TOKENS, never raw values — the raw
// value lives in the vault and can be purged on a right-to-erasure event
// without rewriting the audit. Required for GDPR Art. 30 records of
// processing.
//
// Production storage: structured log to a tamper-evident sink (OTel logs →
// SIEM, or an append-only audit table).

public sealed record PrivacyAuditEntry(DateTimeOffset Timestamp, string Direction, string Label, string Token);

public sealed class PrivacyAuditLog
{
    private readonly List<PrivacyAuditEntry> _entries = new();

    public void Record(string direction, string label, string token) =>
        _entries.Add(new PrivacyAuditEntry(DateTimeOffset.UtcNow, direction, label, token));

    public IReadOnlyList<PrivacyAuditEntry> Snapshot() => _entries.ToList();
}
