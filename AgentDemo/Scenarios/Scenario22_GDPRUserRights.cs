using System.Text.Json;
using AgentDemo.Support;

namespace AgentDemo.Scenarios;

// Scenario 22 — GDPR data subject rights: access, rectification, erasure,
//                portability, retention.
//
// THE PROBLEM
//
//   GDPR Chapter III is not a feature — it is an enforceable user right.
//   Articles 15 (access), 16 (rectification), 17 (erasure), 20 (portability)
//   apply to any controller processing personal data. An AI assistant that
//   stores conversations, embeddings, and tool-call audit logs IS processing
//   personal data. You owe each data subject a *correct* response within
//   one month (Art. 12(3)).
//
// WHAT YOU NEED ON DAY ONE
//
//   1. A SUBJECT IDENTIFIER. Without a stable user id you can't honor any
//      right. Pulled from Scenario 18's TenantContext.UserId.
//
//   2. AN INVENTORY OF DATA STORES touching that subject. For ProductionAssistant
//      today that's: conversation transcripts, the PII vault (Scenario 19),
//      the policy/privacy audit logs, the vector store entries derived from
//      user content, and any OTel traces with user-identifiable spans.
//
//   3. A SINGLE CHOREOGRAPHER. One service that, given a user id, fans out
//      to every store. If you let each store implement its own delete, you
//      will miss one.
//
//   4. RETENTION POLICIES. Art. 5(1)(e) "storage limitation". Each store
//      needs a TTL or a periodic purge job.
//
// WHAT THIS SCENARIO IMPLEMENTS
//
//   • `IPersonalDataStore` — minimal contract every store satisfies.
//   • In-memory implementations for: conversation transcripts, PII vault,
//     audit entries. The vault deliberately reuses Scenario 19's shape.
//   • `GdprRightsService` with `ExportAsync`, `EraseAsync`, `RectifyAsync`.
//     Erase fans out to every registered store and returns a per-store
//     report — so you can prove to a regulator (or the user) that the
//     deletion was complete.
//   • A `RetentionScheduler` that purges entries older than a configurable
//     window. Demonstrated in-process; production would be a hosted job.
//
// WHAT IT DELIBERATELY DOES NOT DO
//
//   • Real database delete. Each in-memory store would be a Postgres/Cosmos
//     repository in production; the contract is what matters.
//   • Cryptographic erasure. For stores that retain encrypted backups,
//     "delete the key" is the operational answer. Outside scope here.
//   • DSAR workflow tickets. Production would integrate with OneTrust /
//     ServiceNow / similar. The service below produces the *payload*; how
//     you queue it is a separate problem.
public sealed class Scenario22_GDPRUserRights : IScenario
{
    public string Number => "22";
    public string Title => "GDPR rights: access, erasure, portability, retention";
    public string OneLiner => "Stable user id → fan-out delete across stores; portable export.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        // ----- Seed three stores with data for two users -----
        var convStore = new ConversationStore();
        var vault = new VaultStore();
        var auditStore = new AuditStore();

        var alice = "alice@acme.de";
        var bob = "bob@contoso.com";

        convStore.Append(alice, "How do I roll back DEP-19271?");
        convStore.Append(alice, "What's the SLA for auth-service?");
        convStore.Append(bob, "Show open PRs.");
        vault.Add(alice, "EMAIL", "alice@acme.de");
        vault.Add(alice, "STEUER_ID", "78695322817");
        vault.Add(bob, "EMAIL", "bob@contoso.com");
        auditStore.Add(alice, "policy.allow", "GetServiceMetrics");
        auditStore.Add(alice, "policy.approval", "DeployToProduction");
        auditStore.Add(bob, "policy.block", "DeployToProduction (role 'viewer')");

        var rights = new GdprRightsService(new IPersonalDataStore[] { convStore, vault, auditStore });

        // --- Part 1: Right of access (Art. 15) ---
        Ui.Section("Part 1: Right of access (Art. 15) — export everything we have on alice");
        var exportAlice = await rights.ExportAsync(alice, ct);
        Console.WriteLine(JsonSerializer.Serialize(exportAlice, new JsonSerializerOptions { WriteIndented = true }));

        // --- Part 2: Right to data portability (Art. 20) ---
        Ui.Section("Part 2: Right to portability (Art. 20) — same payload is the answer");
        Ui.Note("Art. 20 requires a structured, commonly used, machine-readable format. " +
                "Same JSON shape as Art. 15 works. The 'directly transmit' clause (Art. 20(2)) " +
                "applies only where 'technically feasible'.");
        Console.WriteLine($"  bytes: {JsonSerializer.SerializeToUtf8Bytes(exportAlice).Length}");

        // --- Part 3: Right to rectification (Art. 16) ---
        Ui.Section("Part 3: Right to rectification (Art. 16) — update an email");
        var rect = await rights.RectifyAsync(alice, field: "EMAIL",
            oldValue: "alice@acme.de", newValue: "a.mueller@acme.de", ct);
        foreach (var r in rect.PerStore)
            Console.WriteLine($"  {r.Store,-20} updated={r.Count}");

        // --- Part 4: Right to erasure (Art. 17) ---
        Ui.Section("Part 4: Right to erasure (Art. 17) — fan-out delete for bob");
        var erase = await rights.EraseAsync(bob, ct);
        foreach (var r in erase.PerStore)
            Console.WriteLine($"  {r.Store,-20} deleted={r.Count}");
        Console.WriteLine($"  total deleted: {erase.PerStore.Sum(r => r.Count)} record(s)");

        // Verify: bob is gone from every store.
        Ui.Note("Verification — re-exporting bob should return an empty object.");
        var verifyBob = await rights.ExportAsync(bob, ct);
        Console.WriteLine(JsonSerializer.Serialize(verifyBob));

        // --- Part 5: Retention policy (Art. 5(1)(e)) ---
        Ui.Section("Part 5: Storage limitation (Art. 5(1)(e)) — retention sweep");
        Ui.Note("This sweep deletes entries older than the retention window across every store. " +
                "In production this is a daily cron, not an in-process call.");

        // Force-age some of alice's records.
        convStore.AgeFirst(alice, TimeSpan.FromDays(400));
        var scheduler = new RetentionScheduler(TimeSpan.FromDays(365),
            new IPersonalDataStore[] { convStore, vault, auditStore });
        var swept = scheduler.Sweep();
        foreach (var r in swept)
            Console.WriteLine($"  {r.Store,-20} purged={r.Count}");

        // --- Takeaways ---
        Ui.Section("Takeaways");
        Console.WriteLine("  • One identifier, one service, every store. Anything else misses a record.");
        Console.WriteLine("  • Audit entries reference subject ids that erasure can sweep — but");
        Console.WriteLine("    they reference tokens (from Scenario 19's vault) rather than raw");
        Console.WriteLine("    values, so deletion can be selective.");
        Console.WriteLine("  • Art. 15 and Art. 20 share a payload; build it once.");
        Console.WriteLine("  • Retention isn't optional — Art. 5(1)(e). Schedule it.");
        Console.WriteLine("  • Vector store entries derived from user content count too. Wire");
        Console.WriteLine("    deletion into your RAG pipeline (referenced in Scenario 23 too).");
        Console.WriteLine("  • Document this whole flow in your DPIA — it's the answer to");
        Console.WriteLine("    'how do you honor data subject rights?'");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 19 (PII vault + audit trail to erase),");
        Console.WriteLine("                SC 18 (tenant-namespaced session keys),");
        Console.WriteLine("                SC 23 (Art. 50 disclosure, Art. 4 literacy).");
        await Task.CompletedTask;
    }

    // ====================================================================
    // Contract every store satisfies. Keep it small.
    // ====================================================================
    public interface IPersonalDataStore
    {
        string Name { get; }
        Task<IReadOnlyList<object>> ExportForSubjectAsync(string subjectId, CancellationToken ct);
        Task<int> EraseForSubjectAsync(string subjectId, CancellationToken ct);
        Task<int> RectifyAsync(string subjectId, string field, string oldValue, string newValue, CancellationToken ct);
        int PurgeOlderThan(DateTimeOffset cutoff);
    }

    // ====================================================================
    // Choreographer
    // ====================================================================
    public sealed class GdprRightsService
    {
        private readonly IReadOnlyList<IPersonalDataStore> _stores;
        public GdprRightsService(IReadOnlyList<IPersonalDataStore> stores) => _stores = stores;

        public async Task<Dictionary<string, IReadOnlyList<object>>> ExportAsync(string subjectId, CancellationToken ct)
        {
            var bundle = new Dictionary<string, IReadOnlyList<object>>(StringComparer.Ordinal);
            foreach (var s in _stores)
                bundle[s.Name] = await s.ExportForSubjectAsync(subjectId, ct);
            return bundle;
        }

        public async Task<RightsReport> EraseAsync(string subjectId, CancellationToken ct)
        {
            var per = new List<StoreReport>();
            foreach (var s in _stores)
                per.Add(new StoreReport(s.Name, await s.EraseForSubjectAsync(subjectId, ct)));
            return new RightsReport(subjectId, "erase", per, DateTimeOffset.UtcNow);
        }

        public async Task<RightsReport> RectifyAsync(string subjectId, string field, string oldValue, string newValue, CancellationToken ct)
        {
            var per = new List<StoreReport>();
            foreach (var s in _stores)
                per.Add(new StoreReport(s.Name, await s.RectifyAsync(subjectId, field, oldValue, newValue, ct)));
            return new RightsReport(subjectId, "rectify", per, DateTimeOffset.UtcNow);
        }
    }

    public sealed record StoreReport(string Store, int Count);
    public sealed record RightsReport(string SubjectId, string Action, IReadOnlyList<StoreReport> PerStore, DateTimeOffset At);

    // ====================================================================
    // Retention sweeper
    // ====================================================================
    public sealed class RetentionScheduler
    {
        private readonly TimeSpan _retention;
        private readonly IReadOnlyList<IPersonalDataStore> _stores;

        public RetentionScheduler(TimeSpan retention, IReadOnlyList<IPersonalDataStore> stores)
        {
            _retention = retention;
            _stores = stores;
        }

        public IReadOnlyList<StoreReport> Sweep()
        {
            var cutoff = DateTimeOffset.UtcNow - _retention;
            var report = new List<StoreReport>();
            foreach (var s in _stores)
                report.Add(new StoreReport(s.Name, s.PurgeOlderThan(cutoff)));
            return report;
        }
    }

    // ====================================================================
    // In-memory stores (production replacements live in your repositories).
    // ====================================================================
    public sealed class ConversationStore : IPersonalDataStore
    {
        private readonly List<(string Subject, string Text, DateTimeOffset At)> _items = new();
        public string Name => "conversations";

        public void Append(string subject, string text) =>
            _items.Add((subject, text, DateTimeOffset.UtcNow));

        public void AgeFirst(string subject, TimeSpan age)
        {
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i].Subject == subject)
                {
                    _items[i] = (_items[i].Subject, _items[i].Text, DateTimeOffset.UtcNow - age);
                    return;
                }
            }
        }

        public Task<IReadOnlyList<object>> ExportForSubjectAsync(string subjectId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<object>>(_items
                .Where(x => x.Subject == subjectId)
                .Select(x => (object)new { x.Text, x.At })
                .ToList());

        public Task<int> EraseForSubjectAsync(string subjectId, CancellationToken ct)
        {
            var n = _items.RemoveAll(x => x.Subject == subjectId);
            return Task.FromResult(n);
        }

        public Task<int> RectifyAsync(string subjectId, string field, string oldValue, string newValue, CancellationToken ct)
        {
            // Conversation text rectification isn't typical — we expose the field
            // here only for interface uniformity.
            return Task.FromResult(0);
        }

        public int PurgeOlderThan(DateTimeOffset cutoff) =>
            _items.RemoveAll(x => x.At < cutoff);
    }

    public sealed class VaultStore : IPersonalDataStore
    {
        private readonly List<(string Subject, string Field, string Value, DateTimeOffset At)> _items = new();
        public string Name => "pii-vault";

        public void Add(string subject, string field, string value) =>
            _items.Add((subject, field, value, DateTimeOffset.UtcNow));

        public Task<IReadOnlyList<object>> ExportForSubjectAsync(string subjectId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<object>>(_items
                .Where(x => x.Subject == subjectId)
                .Select(x => (object)new { x.Field, x.Value, x.At })
                .ToList());

        public Task<int> EraseForSubjectAsync(string subjectId, CancellationToken ct)
        {
            var n = _items.RemoveAll(x => x.Subject == subjectId);
            return Task.FromResult(n);
        }

        public Task<int> RectifyAsync(string subjectId, string field, string oldValue, string newValue, CancellationToken ct)
        {
            var count = 0;
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i].Subject == subjectId && _items[i].Field == field && _items[i].Value == oldValue)
                {
                    _items[i] = (subjectId, field, newValue, DateTimeOffset.UtcNow);
                    count++;
                }
            }
            return Task.FromResult(count);
        }

        public int PurgeOlderThan(DateTimeOffset cutoff) =>
            _items.RemoveAll(x => x.At < cutoff);
    }

    public sealed class AuditStore : IPersonalDataStore
    {
        private readonly List<(string Subject, string Event, string Detail, DateTimeOffset At)> _items = new();
        public string Name => "audit";

        public void Add(string subject, string evt, string detail) =>
            _items.Add((subject, evt, detail, DateTimeOffset.UtcNow));

        public Task<IReadOnlyList<object>> ExportForSubjectAsync(string subjectId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<object>>(_items
                .Where(x => x.Subject == subjectId)
                .Select(x => (object)new { x.Event, x.Detail, x.At })
                .ToList());

        public Task<int> EraseForSubjectAsync(string subjectId, CancellationToken ct)
        {
            // Audit erasure has a nuance: regulators may require you to retain
            // the *existence* of an event for security-investigation purposes
            // even after deleting the subject's personal data. A real implementation
            // would tombstone-with-anonymized-subject rather than hard delete. We
            // keep it simple here; document the trade-off.
            var n = _items.RemoveAll(x => x.Subject == subjectId);
            return Task.FromResult(n);
        }

        public Task<int> RectifyAsync(string subjectId, string field, string oldValue, string newValue, CancellationToken ct) =>
            Task.FromResult(0);

        public int PurgeOlderThan(DateTimeOffset cutoff) =>
            _items.RemoveAll(x => x.At < cutoff);
    }
}
