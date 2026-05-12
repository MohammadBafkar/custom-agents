using System.ComponentModel;
using System.Threading.RateLimiting;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Chat;

namespace AgentDemo.Scenarios;

// Scenario 18 — Enterprise auth & multi-tenancy.
//
// SCOPE
//   • An identity model (TenantContext) that carries everything downstream
//     scenarios already use: TenantId, UserId, Roles, Region.
//   • Where Entra ID / OAuth plugs in (real wiring is in ASP.NET Core, not
//     a console scenario — see comments and ProductionAssistant for the
//     web-side equivalent).
//   • Tenant-scoped tool curation (composes with Scenario 20's PolicyEngine).
//   • Per-tenant rate limits with partition keys derived from TenantContext.
//   • Tenant-scoped session keys so two tenants can't see each other's data.
//
// WHY THIS LANDS HERE (before GDPR rights / AI Act compliance)
//   Scenarios 15 and 16 need a concrete user identity to act on. "Delete
//   my data" is fuzzy without auth; logging "who used the model for what"
//   needs a stable subject identifier. This scenario establishes the
//   identity primitives the rest of the chapter assumes.
//
// PRODUCTION WIRING (NOT shown here — this is a console demo)
//
//   In ASP.NET Core you would:
//
//     services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
//             .AddMicrosoftIdentityWebApi(configuration);
//
//   then resolve TenantContext from `HttpContext.User`:
//
//     tid    = User.FindFirstValue("tid")            // Entra tenant id
//     oid    = User.FindFirstValue("oid")            // Entra user object id
//     roles  = User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray()
//     region = ResolveTenantRegion(tid)              // your mapping
//
//   The TenantContext below is what you would END UP WITH per request —
//   independent of which IdP issued the token. That decoupling is the point.
public sealed class Scenario18_EnterpriseAuthTenancy : IScenario
{
    public string Number => "18";
    public string Title => "Enterprise auth & multi-tenancy";
    public string OneLiner => "TenantContext from claims → per-tenant tools, sessions, quotas.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var chatClient = config.CreateChatClient();

        // --- Part 1: the identity primitive ---
        Ui.Section("Part 1: TenantContext from claims (mock)");
        Ui.Note("In production this is built from HttpContext.User. Here we hard-code two " +
                "tenants to demonstrate the downstream effects.");

        var acme = new TenantContext(
            TenantId: "tenant-acme-de",
            UserId:   "alice@acme.de",
            Roles:    new[] { "devops-engineer" },
            Region:   "eu-west",
            Tier:     TenantTier.Enterprise);

        var contoso = new TenantContext(
            TenantId: "tenant-contoso-us",
            UserId:   "bob@contoso.com",
            Roles:    new[] { "viewer" },
            Region:   "us-east",
            Tier:     TenantTier.Free);

        PrintContext("Tenant A (Enterprise, EU)", acme);
        PrintContext("Tenant B (Free, US)", contoso);

        // --- Part 2: tenant-scoped tool catalog ---
        Ui.Section("Part 2: Catalog scoped by tenant tier + role");

        var catalog = new TenantToolCatalog();
        var acmeTools = catalog.For(acme);
        var contosoTools = catalog.For(contoso);

        Console.WriteLine($"  Tenant A → {acmeTools.Count} tool(s):  {string.Join(", ", acmeTools.Select(t => ((AIFunction)t).Name))}");
        Console.WriteLine($"  Tenant B → {contosoTools.Count} tool(s):  {string.Join(", ", contosoTools.Select(t => ((AIFunction)t).Name))}");

        // --- Part 3: per-tenant rate limiter ---
        Ui.Section("Part 3: Per-tenant rate limiter (partition key = TenantId|UserId)");

        var limiter = new TenantRateLimiter(perMinuteByTier: new()
        {
            [TenantTier.Free] = 5,
            [TenantTier.Enterprise] = 1000,
        });
        for (var i = 0; i < 7; i++)
        {
            var ok = await limiter.TryAcquireAsync(contoso, ct);
            Console.WriteLine($"  contoso request {i + 1}: {(ok ? "ok" : "throttled (Free tier window full)")}");
        }
        for (var i = 0; i < 3; i++)
        {
            var ok = await limiter.TryAcquireAsync(acme, ct);
            Console.WriteLine($"  acme    request {i + 1}: {(ok ? "ok" : "throttled")}");
        }

        // --- Part 4: tenant-scoped sessions ---
        Ui.Section("Part 4: Tenant-scoped session keys");
        Ui.Note("Session storage keys are {TenantId}:{UserId}:{ConversationId} so two tenants " +
                "with colliding conversation ids cannot read each other's transcripts.");

        var sessionA = TenantSessionKey.For(acme, conversationId: "conv-7");
        var sessionB = TenantSessionKey.For(contoso, conversationId: "conv-7"); // same conv-id
        Console.WriteLine($"  Tenant A session key: {sessionA}");
        Console.WriteLine($"  Tenant B session key: {sessionB}");
        Console.WriteLine($"  Equal? {sessionA == sessionB}  ← isolation requires false");

        // --- Part 5: live run with Tenant A's curated toolset ---
        Ui.Section("Part 5: Live run with Tenant A (Enterprise, EU)");
        AIAgent agent = chatClient.AsAIAgent(
            name: "TenantAwareBot",
            instructions:
                "You are an enterprise assistant. Use the tools provided. " +
                "Never reference tenants other than the one calling you.",
            tools: acmeTools.ToList());

        Ui.User("Show me my recent deployments and ticket TCK-2031.");
        var resp = await agent.RunAsync(
            "Show me my recent deployments and ticket TCK-2031.",
            cancellationToken: ct);
        Ui.AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(resp.Text);

        // --- Takeaways ---
        Ui.Section("Takeaways");
        Console.WriteLine("  • TenantContext is the load-bearing primitive — every other");
        Console.WriteLine("    enterprise concern (tools, quotas, sessions, audit) keys off it.");
        Console.WriteLine("  • Compose with Scenario 20: pass {Role, Environment, Region} from");
        Console.WriteLine("    TenantContext into PolicyEngine.Evaluate(). Same engine; new input.");
        Console.WriteLine("  • Session keys MUST include TenantId. The 'two users with the same");
        Console.WriteLine("    conversation id' bug is how cross-tenant leaks happen in prod.");
        Console.WriteLine("  • Real auth (Entra ID, OIDC) belongs in the ASP.NET Core pipeline,");
        Console.WriteLine("    not in the agent code. The agent only sees TenantContext.");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 05 (session keys — tenant-namespace them or leak),");
        Console.WriteLine("                SC 20 (policy engine — same context, declarative rules),");
        Console.WriteLine("                SC 22 (erasure — TenantId scopes the GDPR subject sweep).");
    }

    private static void PrintContext(string label, TenantContext c)
    {
        Console.WriteLine($"  {label}:");
        Console.WriteLine($"    TenantId={c.TenantId}  UserId={c.UserId}  Tier={c.Tier}");
        Console.WriteLine($"    Roles=[{string.Join(", ", c.Roles)}]  Region={c.Region}");
    }

    // ====================================================================
    // Identity types
    // ====================================================================
    public enum TenantTier { Free, Pro, Enterprise }

    public sealed record TenantContext(
        string TenantId,
        string UserId,
        IReadOnlyList<string> Roles,
        string Region,
        TenantTier Tier);

    // ====================================================================
    // Tenant-scoped tool catalog
    //
    //   Mirrors what TenantToolCatalogService would look like in production:
    //   resolves which tools a given (tenant, user, roles) is entitled to
    //   *before* you hand the list to the agent.
    // ====================================================================
    public sealed class TenantToolCatalog
    {
        public IReadOnlyList<AITool> For(TenantContext ctx)
        {
            var tools = new List<AITool>
            {
                AIFunctionFactory.Create(ListDeployments),  // available to all roles, all tiers
                AIFunctionFactory.Create(LookupTicket),     // available to all roles, all tiers
            };

            // Enterprise-only tools.
            if (ctx.Tier == TenantTier.Enterprise)
                tools.Add(AIFunctionFactory.Create(QueryAuditLog));

            // Role-bound tools.
            if (ctx.Roles.Contains("devops-engineer", StringComparer.Ordinal))
                tools.Add(AIFunctionFactory.Create(GetServiceMetrics));

            // Region-gated tools — example: a tool that reads from a sovereign
            // EU data plane is only exposed to EU-region tenants.
            if (ctx.Region.StartsWith("eu-", StringComparison.OrdinalIgnoreCase))
                tools.Add(AIFunctionFactory.Create(GetEuComplianceReport));

            return tools;
        }

        [Description("Lists recent deployments for the calling tenant.")]
        private static string ListDeployments() =>
            """{"deployments":[{"id":"DEP-19271","at":"2026-05-10T14:02Z","status":"success"},{"id":"DEP-19272","at":"2026-05-11T07:45Z","status":"success"}]}""";

        [Description("Returns a ticket by id.")]
        private static string LookupTicket(string ticketId) =>
            $$"""{"id":"{{ticketId}}","title":"Auth-service latency","status":"investigating"}""";

        [Description("Returns recent metrics for a service. DevOps-engineer only.")]
        private static string GetServiceMetrics(string service) =>
            $$"""{"service":"{{service}}","p95":182,"errorRate":0.004,"window":"15m"}""";

        [Description("Reads enterprise audit log (Enterprise tier only).")]
        private static string QueryAuditLog() =>
            """{"recent":[{"at":"2026-05-11T08:00Z","user":"alice@acme.de","action":"deploy.approved"}]}""";

        [Description("EU compliance summary (only available to EU-region tenants).")]
        private static string GetEuComplianceReport() =>
            """{"gdprDsarBacklog":0,"dpiaReviews":["2026-Q2"],"residency":"eu-west","aiAct":{"deployerArt4Literacy":"complete"}}""";
    }

    // ====================================================================
    // Per-tenant rate limiter
    //
    //   Production uses .NET's RateLimiter primitives with a partition key.
    //   The point of this scenario is that the partition key is derived from
    //   TenantContext, not from a plain IP or user id — so a noisy free
    //   tenant can't degrade enterprise customers, and a compromised user
    //   token can't exhaust another tenant's budget.
    // ====================================================================
    public sealed class TenantRateLimiter
    {
        private readonly Dictionary<TenantTier, int> _perMinuteByTier;
        private readonly Dictionary<string, FixedWindowRateLimiter> _byKey =
            new(StringComparer.Ordinal);

        public TenantRateLimiter(Dictionary<TenantTier, int> perMinuteByTier) =>
            _perMinuteByTier = perMinuteByTier;

        public async Task<bool> TryAcquireAsync(TenantContext ctx, CancellationToken ct)
        {
            var key = $"{ctx.TenantId}|{ctx.UserId}";
            if (!_byKey.TryGetValue(key, out var limiter))
            {
                var permit = _perMinuteByTier.GetValueOrDefault(ctx.Tier, 60);
                limiter = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
                {
                    PermitLimit = permit,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                });
                _byKey[key] = limiter;
            }

            using var lease = await limiter.AcquireAsync(permitCount: 1, ct);
            return lease.IsAcquired;
        }
    }

    // ====================================================================
    // TenantSessionKey — namespacing for session storage keys.
    // ====================================================================
    public static class TenantSessionKey
    {
        public static string For(TenantContext ctx, string conversationId) =>
            $"{ctx.TenantId}:{ctx.UserId}:{conversationId}";
    }
}
