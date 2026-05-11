using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace ProductionAssistant.Agent.ContextProviders;

// Toy in-memory RAG over engineering runbooks/policies.
//
// In production replace with:
//   • TextSearchProvider + a VectorStore (Azure AI Search, pgvector, Redis)
//   • Or call out to an internal docs search service (Glean, Confluence search)
//
// The pattern is identical: ProvideAIContextAsync injects matched docs as a
// system message so the model answers "from the corpus" rather than guessing.
public sealed class RunbookRagProvider : AIContextProvider
{
    // Per-request citation log — surfaced to the endpoint via AsyncLocal so the
    // inspector UI can render which runbooks grounded the answer. The endpoint
    // creates a fresh List<Citation>() before the agent run, reads it after.
    public sealed record Citation(string Id, string Title, int Score, string Snippet);

    private static readonly AsyncLocal<List<Citation>?> _current = new();
    public static List<Citation>? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }

    private static readonly (string Title, string Body)[] Runbooks =
    {
        ("Deploy Policy",
         "Production and staging deployments are frozen Friday 16:00 local through Monday 08:00 " +
         "unless a Sev1 incident is open. Off-hours deploys require on-call approval. " +
         "All prod deployments must complete the canary stage with <1% error budget burn."),

        ("Auth Service SLA",
         "Auth service availability SLA is 99.95% monthly. p95 latency target under 200ms for /login " +
         "and /token. On-call response under 5 minutes for Sev1, 30 minutes for Sev2."),

        ("Incident Severity Matrix",
         "P1: customer-facing outage or data loss risk. P2: degraded experience for >10% of users. " +
         "P3: limited impact, workaround exists. P4: cosmetic / internal only."),

        ("Rollback Playbook",
         "Step 1: identify last-known-good build via /api/builds?service=X&status=success. " +
         "Step 2: trigger redeploy with --version=<lkg>. " +
         "Step 3: monitor SLOs for 15 minutes before declaring resolved. " +
         "Step 4: write a 1-pager postmortem within 48 hours."),

        ("PR Review Standards",
         "Every PR needs: green CI, one approving review, no unresolved comments, " +
         "and a linked work item. Migrations, security changes, and prod config require " +
         "two reviewers with one from the owning team."),

        ("On-call Rotation",
         "Primary rotates weekly Tuesday 10:00 UTC. Secondary covers Sev1 escalations and " +
         "weekend overflow. Use the PageOnCall tool to dispatch; messages over 240 chars are truncated."),
    };

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken cancellationToken = default)
    {
        var latest = context.AIContext.Messages?
            .LastOrDefault(m => m.Role == ChatRole.User)?.Text;
        if (string.IsNullOrWhiteSpace(latest))
            return new ValueTask<AIContext>(new AIContext());

        var hits = Runbooks
            .Select(r => (r, Score: Score(latest, r.Body + " " + r.Title)))
            .Where(t => t.Score > 0)
            .OrderByDescending(t => t.Score)
            .Take(3)
            .ToList();

        if (hits.Count == 0)
            return new ValueTask<AIContext>(new AIContext());

        // Record citations for the inspector. Each hit gets a stable id derived
        // from the title slug; production would use the document's primary key.
        if (Current is { } sink)
        {
            foreach (var h in hits)
            {
                var id = Slugify(h.r.Title);
                var snippet = h.r.Body.Length <= 160 ? h.r.Body : h.r.Body[..160] + "…";
                sink.Add(new Citation(id, h.r.Title, h.Score, snippet));
            }
        }

        var grounding =
            "Reference runbooks (cite which one you used):\n" +
            string.Join("\n\n", hits.Select(h => $"## {h.r.Title}\n{h.r.Body}"));

        return new ValueTask<AIContext>(new AIContext
        {
            Messages = new List<ChatMessage> { new(ChatRole.System, grounding) },
        });
    }

    private static string Slugify(string title)
    {
        var sb = new System.Text.StringBuilder(title.Length);
        foreach (var ch in title)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    private static int Score(string query, string body)
    {
        var qWords = query.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim(',', '.', '?', '!').ToLowerInvariant())
            .Where(w => w.Length > 3)
            .ToHashSet();
        var bWords = body.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return bWords.Count(w => qWords.Contains(w.Trim(',', '.', '?', '!')));
    }
}
