using System.ComponentModel;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Chat;

namespace AgentDemo.Scenarios;

// Scenario 20 — Policy engine: tool risk taxonomy, declarative policies,
//                role/env/region/data-class evaluation, audit trail.
//
// WHY THIS EXISTS
//
//   Scenarios 05 (HITL), 08 (security), 12 (MCP curation) and 13 (privacy
//   gateway) all decided when a tool was "dangerous enough to need approval"
//   based on a hard-coded check or a verb-prefix heuristic. That works for
//   a demo. It does not survive a real enterprise rollout, where the same
//   tool can be:
//
//     • allowed unconditionally for one role in one environment,
//     • allowed only with approval for another role,
//     • flat-out blocked for a third — and audited in every case.
//
//   What you need is policy expressed as DATA, not code: a declarative table
//   of (tool, risk, data class, allowed roles, allowed environments, allowed
//   regions, approval-required) that a policy engine evaluates against the
//   caller's context at curation time.
//
// THE TAXONOMY
//
//   ToolRiskLevel : ReadOnly < SensitiveRead < Mutating < Regulated
//     ReadOnly       — public/observational, no privacy concern
//     SensitiveRead  — reads personal or business-confidential data
//     Mutating       — changes system state outside the conversation
//     Regulated      — mutates and triggers external compliance obligations
//                      (deployments, deletions, financial actions)
//
//   DataClass     : Public, Internal, Personal, SpecialCategory
//     SpecialCategory maps to GDPR Art. 9 (health, ethnicity, biometrics, etc.)
//     and is the strictest tier.
//
// THE PIPELINE  (extension of Scenario 08's discover→classify→curate→approve)
//
//     [tools] + [calling context]
//                  │
//                  ▼
//        ┌─────────────────────┐
//        │   PolicyEngine      │   declarative table, role/env/region/class
//        └─────────┬───────────┘
//                  │
//      Allow ──────┼────── RequireApproval ─────── Block
//                  │
//                  ▼
//          [curated toolset]   + audit trail
//
// AUDIT
//   Every evaluation is logged, including denials — so a security review can
//   see what the agent *would have done* in another context, not just what
//   it did. The audit references tool names + context + decision; raw tool
//   arguments are not stored here (they're in OTel traces).
//
// LINK TO OTHER SCENARIOS
//   • Scenario 19 contributes the DataClass taxonomy (PII labels feed into
//     SensitiveRead vs Regulated classification).
//   • Scenario 22 will use the audit to satisfy GDPR Art. 30 + Art. 15
//     subject-access export.
//   • Scenario 23 (AI Act readiness) uses the same audit shape for the
//     high-risk-system logging requirement landing Aug 2, 2026.
public sealed class Scenario20_PolicyEngine : IScenario
{
    public string Number => "20";
    public string Title => "Policy engine: declarative tool policy + audit";
    public string OneLiner => "ToolPolicy table → PolicyEngine.Evaluate(ctx) → curated tools + audit.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var chatClient = config.CreateChatClient();

        // --- Part 1: define the policy table ---
        Ui.Section("Part 1: Policy table (data, not code)");
        Ui.Note("In production this is YAML/JSON loaded from a versioned source. " +
                "Reviewable by security and compliance without a code change.");

        var policies = new Dictionary<string, ToolPolicy>(StringComparer.Ordinal)
        {
            ["GetBuildStatus"] = new(
                Risk: ToolRiskLevel.ReadOnly,
                Data: DataClass.Public,
                AllowedRoles: new[] { "*" },
                AllowedEnvironments: new[] { "*" },
                AllowedRegions: new[] { "*" },
                RequiresApproval: false),

            ["LookupCustomer"] = new(
                Risk: ToolRiskLevel.SensitiveRead,
                Data: DataClass.Personal,
                AllowedRoles: new[] { "devops-engineer", "support" },
                AllowedEnvironments: new[] { "*" },
                AllowedRegions: new[] { "eu-west", "eu-central" }, // EU data must stay in EU
                RequiresApproval: false),

            ["CreateChangeRequest"] = new(
                Risk: ToolRiskLevel.Mutating,
                Data: DataClass.Internal,
                AllowedRoles: new[] { "devops-engineer" },
                AllowedEnvironments: new[] { "*" },
                AllowedRegions: new[] { "*" },
                RequiresApproval: true),

            ["DeployToProduction"] = new(
                Risk: ToolRiskLevel.Regulated,
                Data: DataClass.Internal,
                AllowedRoles: new[] { "devops-engineer" },
                AllowedEnvironments: new[] { "prod" },
                AllowedRegions: new[] { "*" },
                RequiresApproval: true),

            ["DeleteUserData"] = new(
                Risk: ToolRiskLevel.Regulated,
                Data: DataClass.SpecialCategory,
                AllowedRoles: new[] { "data-protection-officer", "devops-engineer" },
                AllowedEnvironments: new[] { "prod" },
                AllowedRegions: new[] { "eu-west" },
                RequiresApproval: true),
        };

        var engine = new PolicyEngine(policies);
        var audit = new PolicyAuditLog();

        // --- The toolset (same across contexts) ---
        var rawTools = new List<AIFunction>
        {
            AIFunctionFactory.Create(GetBuildStatus),
            AIFunctionFactory.Create(LookupCustomer),
            AIFunctionFactory.Create(CreateChangeRequest),
            AIFunctionFactory.Create(DeployToProduction),
            AIFunctionFactory.Create(DeleteUserData),
        };

        // --- Part 2: curate twice from two different contexts ---
        var ctxDevopsEUDev = new CallingContext(
            Role: "devops-engineer",
            Environment: "dev",
            Region: "eu-west",
            User: "alice@example.de");

        var ctxContractorProdUS = new CallingContext(
            Role: "contractor-oncall",
            Environment: "prod",
            Region: "us-east",
            User: "vendor.bob@partner.com");

        Ui.Section("Part 2a: Curate for devops-engineer in dev / eu-west");
        var devopsTools = Curate(engine, audit, rawTools, ctxDevopsEUDev);

        Ui.Section("Part 2b: Curate for contractor-oncall in prod / us-east");
        var contractorTools = Curate(engine, audit, rawTools, ctxContractorProdUS);

        // --- Part 3: live run with the devops-engineer context ---
        Ui.Section("Part 3: Run the agent with the devops-engineer toolset");

        AIAgent agent = chatClient.AsAIAgent(
            name: "PolicyAwareBot",
            instructions:
                "You are a devops assistant. Use the provided tools. " +
                "Mutating tools may surface approval requests; explain them clearly.",
            tools: devopsTools);

        var session = await agent.CreateSessionAsync(ct);
        Ui.User("What's the build status for the auth-service?");
        var resp = await agent.RunAsync(
            "What's the build status for the auth-service?", session, cancellationToken: ct);
        Ui.AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(resp.Text);

        // --- Part 4: audit dump ---
        Ui.Section("Part 4: Audit trail");
        Ui.Note("Every policy decision is recorded, including denials. " +
                "Tool arguments are NOT in this log — they belong in OTel traces.");
        foreach (var e in audit.Snapshot())
        {
            var color = e.Outcome switch
            {
                PolicyOutcome.Allow => ConsoleColor.Green,
                PolicyOutcome.RequireApproval => ConsoleColor.Yellow,
                PolicyOutcome.Block => ConsoleColor.Red,
                _ => ConsoleColor.Gray,
            };
            Console.ForegroundColor = color;
            Console.Write($"  [{e.Outcome,-15}]");
            Console.ResetColor();
            Console.WriteLine($" {e.ToolName,-22} role={e.Context.Role,-22} env={e.Context.Environment,-5} region={e.Context.Region,-10} reason={e.Reason}");
        }

        Ui.Section("Takeaways");
        Console.WriteLine("  • Policies are DATA. Reviewed by security, owned by compliance,");
        Console.WriteLine("    deployed independently of code. Treat them like firewall rules.");
        Console.WriteLine("  • Risk and data class are orthogonal. A ReadOnly tool over Personal");
        Console.WriteLine("    data is still SensitiveRead — restrict it.");
        Console.WriteLine("  • Curate per request, not per process. The calling context (role,");
        Console.WriteLine("    environment, region) decides the allowed set at the start of every");
        Console.WriteLine("    turn — not at process startup.");
        Console.WriteLine("  • Region constraints are how you enforce data-residency without");
        Console.WriteLine("    hard-coding endpoints (e.g., 'Personal data tools allowed only in");
        Console.WriteLine("    EU regions').");
        Console.WriteLine("  • The audit is the bridge to Scenario 22 (GDPR rights), Scenario 23");
        Console.WriteLine("    (AI Act high-risk logging), and Scenario 21 (red-team replay).");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 13 (approval — what RequireApproval outcomes resolve to),");
        Console.WriteLine("                SC 14 (security middleware — runtime defenses, this is the rule book),");
        Console.WriteLine("                SC 18 (tenant context — feeds the CallingContext input).");
    }

    private static List<AITool> Curate(
        PolicyEngine engine,
        PolicyAuditLog audit,
        IEnumerable<AIFunction> rawTools,
        CallingContext ctx)
    {
        Console.WriteLine($"  context: role={ctx.Role}  env={ctx.Environment}  region={ctx.Region}  user={ctx.User}");
        var curated = new List<AITool>();

        foreach (var fn in rawTools)
        {
            var decision = engine.Evaluate(fn.Name, ctx);
            audit.Record(decision);

            switch (decision.Outcome)
            {
                case PolicyOutcome.Allow:
                    curated.Add(fn);
                    Console.WriteLine($"    allow:    {fn.Name}");
                    break;
                case PolicyOutcome.RequireApproval:
                    curated.Add(new ApprovalRequiredAIFunction(fn));
                    Console.WriteLine($"    approval: {fn.Name}   ({decision.Reason})");
                    break;
                case PolicyOutcome.Block:
                    Console.WriteLine($"    block:    {fn.Name}   ({decision.Reason})");
                    break;
            }
        }

        Console.WriteLine($"  → {curated.Count} of {rawTools.Count()} tool(s) available for this context.");
        return curated;
    }

    // ====================================================================
    // Policy types
    // ====================================================================
    public enum ToolRiskLevel { ReadOnly, SensitiveRead, Mutating, Regulated }
    public enum DataClass { Public, Internal, Personal, SpecialCategory }
    public enum PolicyOutcome { Allow, RequireApproval, Block }

    public sealed record ToolPolicy(
        ToolRiskLevel Risk,
        DataClass Data,
        IReadOnlyList<string> AllowedRoles,
        IReadOnlyList<string> AllowedEnvironments,
        IReadOnlyList<string> AllowedRegions,
        bool RequiresApproval);

    public sealed record CallingContext(string Role, string Environment, string Region, string User);

    public sealed record PolicyDecision(
        string ToolName,
        PolicyOutcome Outcome,
        string Reason,
        ToolPolicy Policy,
        CallingContext Context,
        DateTimeOffset Timestamp);

    public sealed class PolicyEngine
    {
        private readonly IReadOnlyDictionary<string, ToolPolicy> _policies;

        public PolicyEngine(IReadOnlyDictionary<string, ToolPolicy> policies) => _policies = policies;

        public PolicyDecision Evaluate(string toolName, CallingContext ctx)
        {
            if (!_policies.TryGetValue(toolName, out var policy))
            {
                // Fail closed: no policy → block. Production tip: set up a
                // catch-all "default-deny" policy explicitly rather than relying
                // on missing entries.
                return new PolicyDecision(
                    toolName, PolicyOutcome.Block, "no policy registered (default-deny)",
                    DefaultDeny, ctx, DateTimeOffset.UtcNow);
            }

            if (!MatchAny(policy.AllowedRoles, ctx.Role))
                return new PolicyDecision(toolName, PolicyOutcome.Block,
                    $"role '{ctx.Role}' not in AllowedRoles", policy, ctx, DateTimeOffset.UtcNow);

            if (!MatchAny(policy.AllowedEnvironments, ctx.Environment))
                return new PolicyDecision(toolName, PolicyOutcome.Block,
                    $"environment '{ctx.Environment}' not in AllowedEnvironments",
                    policy, ctx, DateTimeOffset.UtcNow);

            if (!MatchAny(policy.AllowedRegions, ctx.Region))
                return new PolicyDecision(toolName, PolicyOutcome.Block,
                    $"region '{ctx.Region}' not in AllowedRegions (data-residency)",
                    policy, ctx, DateTimeOffset.UtcNow);

            if (policy.RequiresApproval)
                return new PolicyDecision(toolName, PolicyOutcome.RequireApproval,
                    $"{policy.Risk} tool over {policy.Data} data",
                    policy, ctx, DateTimeOffset.UtcNow);

            return new PolicyDecision(toolName, PolicyOutcome.Allow, "policy allows",
                policy, ctx, DateTimeOffset.UtcNow);
        }

        private static readonly ToolPolicy DefaultDeny = new(
            ToolRiskLevel.Regulated, DataClass.SpecialCategory,
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), true);

        private static bool MatchAny(IReadOnlyList<string> allowed, string value)
        {
            if (allowed.Count == 0) return false;
            foreach (var a in allowed)
                if (a == "*" || string.Equals(a, value, StringComparison.Ordinal)) return true;
            return false;
        }
    }

    public sealed class PolicyAuditLog
    {
        private readonly List<PolicyDecision> _entries = new();
        public void Record(PolicyDecision decision) => _entries.Add(decision);
        public IReadOnlyList<PolicyDecision> Snapshot() => _entries.ToList();
    }

    // ====================================================================
    // Mock tools — small, deterministic, named so the policy table can refer
    // to them. In production these would be real DevOpsTools-style functions.
    // ====================================================================
    [Description("Returns the latest build status for a service. Read-only.")]
    private static string GetBuildStatus(
        [Description("Service name.")] string service) =>
        $$"""{"service":"{{service}}","branch":"main","status":"green","at":"2026-05-11T08:14:22Z"}""";

    [Description("Looks up a customer by id. Returns personal contact data.")]
    private static string LookupCustomer(
        [Description("Customer id.")] string customerId) =>
        $$"""{"id":"{{customerId}}","name":"Anna Müller","email":"[REDACTED:EMAIL]","tier":"enterprise"}""";

    [Description("Creates a draft change request in the change-management system.")]
    private static string CreateChangeRequest(
        [Description("Service name.")] string service,
        [Description("Target version, semver.")] string version) =>
        $$"""{"id":"CHG-{{new Random().Next(8000, 9999)}}","service":"{{service}}","version":"{{version}}","state":"draft"}""";

    [Description("Triggers a production deployment for a service. Regulated mutating action.")]
    private static string DeployToProduction(
        [Description("Service name.")] string service,
        [Description("Target version, semver.")] string version) =>
        $$"""{"deployment":"DEP-19284","service":"{{service}}","version":"{{version}}","state":"started"}""";

    [Description("Deletes all personal data for a user (GDPR right-to-erasure). Regulated.")]
    private static string DeleteUserData(
        [Description("User identifier (email or stable id).")] string userId) =>
        $$"""{"userId":"{{userId}}","state":"queued","ticket":"DSR-4471"}""";
}
