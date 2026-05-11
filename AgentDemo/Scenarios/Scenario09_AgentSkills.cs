using System.ComponentModel;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

namespace AgentDemo.Scenarios;

// Scenario 09 — Agent Skills: portable capability packages with progressive disclosure.
//
// WHAT AGENT SKILLS ARE
//
//   Skills are an OPEN SPECIFICATION (agentskills.io) for packaging:
//     • instructions (what the skill teaches the agent to do),
//     • resources    (reference docs, templates, look-up tables),
//     • scripts      (executable helpers the agent can invoke),
//   into a single portable unit with kebab-case identity.
//
//   Microsoft Agent Framework implements the spec via `AgentSkillsProvider`
//   (an `AIContextProvider`), so skills plug into any agent the same way
//   `RunbookRagProvider` did in Scenario 04 — by being added to the agent's
//   `AIContextProviders` list.
//
// HOW SKILLS DIFFER FROM TOOLS / RAG / SYSTEM PROMPT
//
//   • Tools (Scenario 03) are PRIMITIVES. One verb, one resource. The model
//     decides per turn which to call. No bundled instructions.
//   • RAG (Scenario 04) ALWAYS retrieves and injects content into the prompt.
//     Use it for free-form knowledge ("what's our SLA?").
//   • System prompt content is ALWAYS in context. Spending 5,000 tokens of
//     procedure on a turn that doesn't need that procedure is wasteful.
//
//   Skills sit between these. They follow a FOUR-STAGE PROGRESSIVE DISCLOSURE:
//
//      ┌──────────┐    ┌──────────┐    ┌────────────────┐    ┌──────────┐
//      │ ADVERTISE│ ─▶ │   LOAD   │ ─▶ │ READ RESOURCES │ ─▶ │  RUN     │
//      │ ~100 tok │    │ <5K tok  │    │  on demand     │    │  SCRIPTS │
//      └──────────┘    └──────────┘    └────────────────┘    └──────────┘
//
//   Names + descriptions live in the system prompt. The agent calls
//   `load_skill` when a task matches one. Resources and scripts are pulled
//   only as needed. Context stays lean while domain expertise stays deep.
//
// THREE SKILL PROVIDER (SOURCE) TYPES
//
//   1) `AgentInlineSkill` — defined entirely in code with `.AddResource(...)`
//      and `.AddScript(...)`. In-process scripts as delegates. Best for
//      skills that live next to the app that uses them, or that need to
//      compute resource content at read time.
//
//   2) `AgentClassSkill<TSelf>` — a class with members annotated by
//      `[AgentSkillResource]` and `[AgentSkillScript]`. AOT-friendly.
//      Best for skills you ship as a typed unit (testable, DI-friendly).
//
//   3) File-based via `AgentSkillsProvider(skillPath, ...)` — reads
//      `SKILL.md` files from a directory. Best for portable skills the
//      organization shares across agents and products (the same SKILL.md
//      works in any Agent Skills–compatible runtime).
//
//   `AgentSkillsProviderBuilder` combines all three, with `UseFilter` for
//   curation and `UseScriptApproval` to gate script execution behind a
//   human-in-the-loop approval (composes with Scenario 13).
//
// USE-CASE GUIDE — WHEN TO REACH FOR WHICH
//
//   • Capability with a *procedure*: "How to write an incident postmortem,"
//     "How to file a GDPR DSAR" → **Skill** (the procedure is the asset).
//   • One-shot, deterministic side effect: "Look up ticket TCK-1234" → **Tool**.
//   • Free-form retrieval over a corpus: "What does runbook X say?" → **RAG**.
//   • Behavior that must apply to *every* turn: "Always answer in JSON" →
//     **system prompt**.
//
//   And by provider type:
//
//   • Skill content changes per environment / per request → **AgentInlineSkill**
//     (e.g., load resource content from a database at read time).
//   • Skill ships with your service binary, AOT, no filesystem dependency
//     → **AgentClassSkill<T>**.
//   • Skill is shared across teams, languages, and products → **file-based**
//     (the SKILL.md is the contract).
//   • Heterogeneous portfolio (some shared, some app-local) →
//     **AgentSkillsProviderBuilder**.
//
// SECURITY NOTES (the docs are explicit about these)
//
//   • Skill metadata is XML-escaped before prompt embedding; resource reads
//     are guarded against path traversal and symlink escape. Still: only
//     load skills from TRUSTED SOURCES.
//   • The subprocess-based file-script runner is "for demonstration
//     purposes only." Production needs sandboxing (containers/isolation),
//     resource limits, input validation, structured logging.
//   • `UseScriptApproval(true)` is the right default if scripts touch the
//     outside world. Pair with Scenario 13's approval pattern.
public sealed class Scenario09_AgentSkills : IScenario
{
    public string Number => "09";
    public string Title => "Agent Skills: inline, class-based, file-based + builder";
    public string OneLiner => "AgentSkillsProvider as an AIContextProvider with three source types.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var openAi = config.CreateOpenAIClient();
        ChatClient chatClient = openAi.GetChatClient(config.Model);

        // --- Part 1: Code-defined skill (AgentInlineSkill) ---
        Ui.Section("Part 1: Code-defined skill via AgentInlineSkill");
        Ui.Note("Best when the skill lives next to the code that uses it, " +
                "or when a resource needs to be computed at read time.");

        var expenseSkill = new AgentInlineSkill(
            name: "expense-report-helper",
            description: "Guides the agent through preparing a compliant expense report submission.",
            instructions:
                "When the user mentions filing or submitting an expense report, first read the " +
                "'policy-summary' resource to recall current per-diem caps and approval rules. " +
                "Ask the user for the missing fields one at a time. Finally, run the " +
                "'validate-line-items' script to check each line against policy.",
            license: null,
            compatibility: null,
            allowedTools: null,
            metadata: null,
            serializerOptions: null);

        // Static resource — fixed content.
        expenseSkill.AddResource(
            "policy-summary",
            (object)("Per-diem caps (EUR): meals 60, hotel 220 (DE), 280 (other EU). " +
                     "Receipts required for items > 25 EUR. Approver: line manager."),
            "One-line summary of the current expense policy.");

        // Dynamic resource — computed at read time. Useful for snapshots that
        // change per user / per environment.
        expenseSkill.AddResource(
            "active-fiscal-year",
            (Delegate)(() => $"FY{DateTime.UtcNow.Year}"),
            "Returns the active fiscal year label.");

        // In-process script — invoked as a typed delegate. No subprocess required.
        expenseSkill.AddScript(
            "validate-line-items",
            (Delegate)((decimal totalEur, int receiptsAttached, int lineItems) =>
            {
                if (totalEur > 25m && receiptsAttached < lineItems)
                    return "FAIL: receipts missing for items > 25 EUR.";
                return "PASS: line items satisfy current policy.";
            }),
            "Validates that submitted line items satisfy the policy.");

        Console.WriteLine($"  inline skill: {expenseSkill.Frontmatter.Name}");
        Console.WriteLine($"    resources: {string.Join(", ", (expenseSkill.Resources ?? Array.Empty<AgentSkillResource>()).Select(r => r.Name))}");
        Console.WriteLine($"    scripts:   {string.Join(", ", (expenseSkill.Scripts ?? Array.Empty<AgentSkillScript>()).Select(s => s.Name))}");

        // --- Part 2: Class-based skill (AgentClassSkill<TSelf>) ---
        Ui.Section("Part 2: Class-based skill via AgentClassSkill<T>");
        Ui.Note("Attribute-driven, AOT-friendly, DI-compatible through the class constructor. " +
                "Best when the skill is a unit you want to test or version with the binary.");

        var converter = new UnitConverterSkill();
        Console.WriteLine($"  class skill: {converter.Frontmatter.Name}");
        Console.WriteLine($"    resources: {string.Join(", ", (converter.Resources ?? Array.Empty<AgentSkillResource>()).Select(r => r.Name))}");
        Console.WriteLine($"    scripts:   {string.Join(", ", (converter.Scripts ?? Array.Empty<AgentSkillScript>()).Select(s => s.Name))}");

        // --- Part 3: File-based skill ---
        Ui.Section("Part 3: File-based skill via AgentSkillsProvider(skillPath)");
        Ui.Note("The portable form. The same SKILL.md works across Agent Skills-compatible " +
                "runtimes (Claude Code, Copilot, Codex, Cursor, this framework).");

        // Create a SKILL.md and a reference file in a temp directory so the
        // scenario is self-contained. Production: ship as part of the repo.
        var tmpRoot = Path.Combine(Path.GetTempPath(),
            "agentdemo-skills-" + Guid.NewGuid().ToString("N")[..8]);
        var skillDir = Path.Combine(tmpRoot, "pr-review-checklist");
        var referencesDir = Path.Combine(skillDir, "references");
        Directory.CreateDirectory(referencesDir);

        await File.WriteAllTextAsync(Path.Combine(skillDir, "SKILL.md"),
            """
            ---
            name: pr-review-checklist
            description: A standard checklist for reviewing engineering pull requests.
            ---

            # When to use this skill

            Use this skill whenever the user asks to "review a PR", "check a change",
            or evaluate proposed code.

            # Process

            1. Read the `checklist` resource and apply each item in order.
            2. If the PR touches a migration, also read `migration-checklist`.
            3. Comment on any item that fails; otherwise approve.
            """, ct);

        await File.WriteAllTextAsync(Path.Combine(referencesDir, "checklist.md"),
            """
            - [ ] Green CI
            - [ ] One approving review
            - [ ] No unresolved comments
            - [ ] Linked work item
            - [ ] Migrations: two reviewers, one from owning team
            """, ct);

        await File.WriteAllTextAsync(Path.Combine(referencesDir, "migration-checklist.md"),
            """
            - [ ] Forward + backward compatible for at least one release
            - [ ] No long-running locks on tables > 1M rows
            - [ ] Dry-run output captured in PR description
            """, ct);

        // Provide a tiny in-process file-script runner. Production would use
        // a sandbox / container; the docs' SubprocessScriptRunner is explicitly
        // labelled "demonstration only".
        AgentFileSkillScriptRunner echoRunner = (skill, script, arguments, services, cancellationToken) =>
            Task.FromResult<object?>($"[script:{script.Name}] in-process echo runner; args={arguments}");

        var fileProvider = new AgentSkillsProvider(
            skillPath: tmpRoot,
            scriptRunner: echoRunner,
            fileOptions: null,
            options: null,
            loggerFactory: null);

        Console.WriteLine($"  scanning: {tmpRoot}");
        Console.WriteLine($"  discovered skills will be advertised in the system prompt at run time.");

        // --- Part 4: Builder combining all three + filter + script approval ---
        Ui.Section("Part 4: AgentSkillsProviderBuilder — mix sources, filter, approval");

        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "expense-report-helper", "unit-converter", "pr-review-checklist",
        };

        var combined = new AgentSkillsProviderBuilder()
            .UseSkill(expenseSkill)
            .UseSkill(converter)
            .UseFileSkill(tmpRoot, options: null, scriptRunner: echoRunner)
            .UseFilter(s => allowed.Contains(s.Frontmatter.Name))
            // Gate script execution behind a human approval. This composes
            // with Scenario 13 — the agent surfaces a ToolApprovalRequest
            // before running anything that mutates state.
            .UseScriptApproval(true)
            .Build();

        Console.WriteLine("  builder configured: inline + class + file, with filter + script approval.");

        // --- Part 5: Wire into an agent and ask something relevant ---
        Ui.Section("Part 5: Run the agent with the combined skills provider");

        AIAgent agent = chatClient.AsAIAgent(new ChatClientAgentOptions
        {
            Name = "SkillfulBot",
            ChatOptions = new ChatOptions
            {
                Instructions =
                    "You are a helpful internal assistant. " +
                    "When a user request matches an advertised skill, call `load_skill` " +
                    "with the skill name before answering. " +
                    "Cite the skill name when you used one.",
            },
            AIContextProviders = new List<AIContextProvider> { combined },
        });

        await TryRun(agent, "Help me file an expense report for last week's Berlin trip.", ct);
        await TryRun(agent, "Review this PR for the auth-service rate-limiter change.", ct);

        // --- Part 6: Use-case quick reference ---
        Ui.Section("Use cases (recap)");
        Console.WriteLine("  Inline:");
        Console.WriteLine("    • A 'translate-customer-tier' skill whose policy summary is a SELECT");
        Console.WriteLine("      from your billing DB read at skill-read time.");
        Console.WriteLine("    • App-local skills you don't want to ship as separate files.");
        Console.WriteLine("  Class-based:");
        Console.WriteLine("    • A 'unit-converter' or 'date-math' skill that's pure logic and");
        Console.WriteLine("      ships AOT with the service binary.");
        Console.WriteLine("    • DI-needing skills (database client, secrets, telemetry).");
        Console.WriteLine("  File-based:");
        Console.WriteLine("    • Org-wide playbooks shared across teams (incident response,");
        Console.WriteLine("      onboarding, code-review checklists, DPIA template).");
        Console.WriteLine("    • Anything you also want VS Code Copilot / Claude / Codex agents");
        Console.WriteLine("      to use unchanged.");
        Console.WriteLine("  Builder + filter + approval:");
        Console.WriteLine("    • Mixed environments (tenant A gets skills X+Y; tenant B gets X+Z).");
        Console.WriteLine("    • Regulated rollouts where 'experimental' skills are excluded by");
        Console.WriteLine("      predicate in prod and re-enabled in staging.");
        Console.WriteLine("    • Any skill with side-effecting scripts → UseScriptApproval(true).");

        // Tidy up temp skill dir.
        try { Directory.Delete(tmpRoot, recursive: true); } catch { /* best-effort */ }

        // --- Takeaways ---
        Ui.Section("Takeaways");
        Console.WriteLine("  • Skills are the package for capability-with-a-procedure.");
        Console.WriteLine("    Tools are for primitives. RAG is for free-form knowledge.");
        Console.WriteLine("  • Three provider types, one consumer (AgentSkillsProvider).");
        Console.WriteLine("    Pick by where the skill lives, not by what it does.");
        Console.WriteLine("  • Progressive disclosure keeps tokens cheap. The full SKILL.md");
        Console.WriteLine("    only loads when the agent decides the task matches.");
        Console.WriteLine("  • Compose with Scenario 13 (approvals) for any skill that runs");
        Console.WriteLine("    scripts with side effects.");
        Console.WriteLine("  • Treat file-based skills like firewall rules: signed source,");
        Console.WriteLine("    versioned, reviewed. They alter agent behavior at runtime.");
    }

    private static async Task TryRun(AIAgent agent, string input, CancellationToken ct)
    {
        Ui.User(input);
        try
        {
            var r = await agent.RunAsync(input, cancellationToken: ct);
            Ui.AgentPrefix(agent.Name ?? "agent");
            Console.WriteLine(r.Text);
        }
        catch (Exception ex)
        {
            Ui.Error($"[error] {ex.Message}");
        }
    }

    // ====================================================================
    // Class-based skill (Part 2)
    //
    //   The `AgentClassSkill<TSelf>` base discovers members marked with
    //   `[AgentSkillResource]` and `[AgentSkillScript]` via reflection.
    //   `Frontmatter` and `Instructions` are abstract — the class is the
    //   contract.
    // ====================================================================
    public sealed class UnitConverterSkill : AgentClassSkill<UnitConverterSkill>
    {
        public override AgentSkillFrontmatter Frontmatter { get; } = new(
            name: "unit-converter",
            description: "Converts between common metric and imperial units.",
            compatibility: null);

        protected override string Instructions =>
            "When the user asks to convert a value between units, run the appropriate " +
            "script (e.g., 'convert-temperature'). Always show both the original value " +
            "and the converted result. Reference 'celsius-table' for common landmarks.";

        // Static reference table — discovered as a resource via the attribute.
        [AgentSkillResource("celsius-table")]
        [Description("Reference landmarks for °C.")]
        public string CelsiusTable =>
            "Common Celsius landmarks: 0=freezing (water), 20=room temperature, 37=body, 100=boiling (water at 1 atm).";

        // Method-based resource — computed at read time.
        [AgentSkillResource("current-utc")]
        [Description("Returns the current UTC time, ISO-8601.")]
        public string CurrentUtc() => DateTimeOffset.UtcNow.ToString("O");

        // Method-based script — invoked when the agent calls it. The framework
        // converts the typed parameters into a JSON Schema the model can call.
        [AgentSkillScript("convert-temperature")]
        [Description("Convert a temperature between C and F.")]
        public string ConvertTemperature(double value, string fromUnit, string toUnit)
        {
            string Norm(string u) => u.Trim().ToUpperInvariant();
            var from = Norm(fromUnit);
            var to = Norm(toUnit);

            double result = (from, to) switch
            {
                ("C", "F") => value * 9.0 / 5.0 + 32.0,
                ("F", "C") => (value - 32.0) * 5.0 / 9.0,
                _ when from == to => value,
                _ => double.NaN,
            };

            return double.IsNaN(result)
                ? $"unsupported conversion: {fromUnit} → {toUnit}"
                : $"{value} {from} = {result:0.##} {to}";
        }
    }
}
