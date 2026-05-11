using System.ComponentModel;
using System.Text.Json;

namespace ProductionAssistant.Agent.Tools;

// In a real DevOps assistant these tools would call:
//   • GitHub / Azure DevOps API for repos, PRs, builds
//   • Prometheus / Azure Monitor for metrics
//   • PagerDuty / OpsGenie for incidents
//   • ArgoCD / Octopus for deployments
// Here they return canned data so the demo is reproducible without secrets.
//
// Design rule: each tool returns JSON (string). The model parses it and
// composes prose for the user.
public static class DevOpsTools
{
    [Description("List a user's pull requests filtered by state.")]
    public static string ListPullRequests(
        [Description("GitHub-like user or team handle.")] string owner,
        [Description("One of: open, closed, merged, draft.")] string state = "open")
    {
        var prs = new[]
        {
            new { number = 412, title = "feat(auth): rotate refresh tokens daily",       state = "open",   owner = "alice",     ci = "green",  reviewers = new[]{"bob","carol"} },
            new { number = 411, title = "fix(billing): correct VAT for cross-border",    state = "open",   owner = "mohammad", ci = "red",    reviewers = new[]{"dave"} },
            new { number = 410, title = "chore(deps): bump otel libs to 1.10",           state = "draft",  owner = "mohammad", ci = "yellow", reviewers = new string[0] },
            new { number = 409, title = "feat(api): paginate /events endpoint",          state = "merged", owner = "carol",    ci = "green",  reviewers = new[]{"alice"} },
        };
        var filtered = prs
            .Where(p => string.Equals(p.state, state, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return JsonSerializer.Serialize(new { owner, state, prs = filtered });
    }

    [Description("Get the latest build status for a given service and branch.")]
    public static string GetBuildStatus(
        [Description("Service or repo name.")] string service,
        [Description("Branch name; defaults to 'main'.")] string branch = "main")
    {
        var hash = (service + ":" + branch).Sum(c => (int)c);
        var pass = hash % 3 != 0;
        return JsonSerializer.Serialize(new
        {
            service,
            branch,
            buildId = 1000 + (hash % 9000),
            status = pass ? "success" : "failed",
            durationSeconds = 90 + (hash % 240),
            failedStep = pass ? null : "integration-tests/auth-flow",
            artifactUrl = pass ? $"https://ci.internal/{service}/{branch}/build-{1000 + (hash % 9000)}.tar.gz" : null,
        });
    }

    [Description("Look up active production incidents, optionally filtered by service.")]
    public static string ListIncidents(
        [Description("Service filter; omit to list all.")] string? service = null)
    {
        var all = new[]
        {
            new { id = "INC-2031", service = "auth-service",   severity = "P2", status = "investigating", summary = "Elevated 5xx on /token endpoint", oncall = "alice" },
            new { id = "INC-2032", service = "billing-api",    severity = "P3", status = "mitigated",     summary = "Slow VAT lookup p95 > 1.2s",       oncall = "dave"  },
            new { id = "INC-2033", service = "search-indexer", severity = "P1", status = "investigating", summary = "Indexer queue backlog growing",     oncall = "carol" },
        };
        var filtered = service is null
            ? all
            : all.Where(i => string.Equals(i.service, service, StringComparison.OrdinalIgnoreCase)).ToArray();
        return JsonSerializer.Serialize(new { count = filtered.Length, incidents = filtered });
    }

    [Description("Fetch p50/p95/p99 latency for a service over a recent window.")]
    public static string GetServiceMetrics(
        [Description("Service name.")] string service,
        [Description("Window: 5m, 1h, or 24h.")] string window = "1h")
    {
        var seed = (service + window).Sum(c => (int)c);
        var p50 = 40 + seed % 50;
        return JsonSerializer.Serialize(new
        {
            service,
            window,
            qps = 800 + seed % 1200,
            latencyMs = new { p50, p95 = p50 + 80, p99 = p50 + 220 },
            errorRate = Math.Round((seed % 100) / 1000.0, 4),
        });
    }

    // --- Sensitive: tools below mutate state. The factory wraps them in
    //     ApprovalRequiredAIFunction so a human must approve each call. ---

    [Description("Trigger a deployment of a service to an environment. This causes real changes.")]
    public static string TriggerDeployment(
        [Description("Service or repo name.")] string service,
        [Description("Semantic version, e.g. '1.4.2'.")] string version,
        [Description("Target environment, e.g. 'staging' or 'production'.")] string environment)
    {
        return JsonSerializer.Serialize(new
        {
            service,
            version,
            environment,
            jobId = $"deploy-{Guid.NewGuid():N}"[..16],
            status = "started",
            startedAtUtc = DateTimeOffset.UtcNow,
        });
    }

    [Description("Page the on-call engineer for a service with a brief context message.")]
    public static string PageOnCall(
        [Description("Service name.")] string service,
        [Description("Short context for the page (max 240 chars).")] string message)
    {
        var trimmed = message.Length > 240 ? message[..240] : message;
        return JsonSerializer.Serialize(new
        {
            service,
            message = trimmed,
            pageId = $"page-{Guid.NewGuid():N}"[..12],
            queuedAtUtc = DateTimeOffset.UtcNow,
        });
    }
}
