using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AgentDemo.Scenarios;

// Scenario 24 — Declarative agents: YAML/JSON instead of `new ChatClientAgent(...)`.
//
// WHAT
//   `Microsoft.Agents.AI.Declarative` adds two things to the framework:
//
//     • `PromptAgentFactory` — abstract base. Its concrete forms include
//       `ChatClientPromptAgentFactory` (the one we use here) and the
//       `AggregatorPromptAgentFactory` (chains multiple factories).
//     • `YamlAgentFactoryExtensions.CreateFromYamlAsync(factory, yaml, ct)`
//       — parses the YAML and instantiates an `AIAgent` bound to the
//       factory's `IChatClient`.
//
//   The YAML schema is `kind: Prompt`. Properties:
//
//     name             string  (kebab-case identifier)
//     description      string  (human-readable; surfaces in A2A / AG-UI cards)
//     instructions     string  (the system message)
//     model.options.*  temperature, topP, presencePenalty, frequencyPenalty
//     outputSchema     JSON-Schema-like structured-output spec
//     tools            [...]   (file search, web search, function names)
//     knowledgeSources [...]   (RAG sources)
//
// WHY
//
//   1. Configuration over code. Compliance / security / product owners can
//      review an agent's behaviour without reading C#. Same instinct as
//      Scenario 20's policy-as-data.
//
//   2. Hot-swappable. Drop a new YAML into a config store (Scenario 20's
//      Azure App Config example, or a versioned git repo) and the agent
//      changes without a redeploy.
//
//   3. Portable across the Microsoft AI ecosystem. The same `kind: Prompt`
//      YAML is consumed by Copilot Studio's declarative-agent runtime,
//      Foundry's prompt-agent surface, and this MAF factory.
//
// HOW IT COMPOSES WITH OTHER SCENARIOS
//
//   • Scenario 09 (Agent Skills): SKILL.md files are skills that augment
//     an agent. THIS scenario defines the AGENT itself in YAML. The two
//     stack — a declarative agent can use skills from an
//     `AgentSkillsProvider`.
//
//   • Scenario 20 (PolicyEngine): policies wrap tools. Declarative agents
//     don't replace the policy engine — they declare instructions and
//     output shape, while the tool-risk policy still gates execution.
//
//   • Scenario 02 (multiple providers): swap the `IChatClient` passed to
//     `ChatClientPromptAgentFactory` and the same YAML runs against any
//     provider.
//
// CAVEATS (from the docs)
//
//   • `Microsoft.Agents.AI.Declarative` is preview (`MAAI001`).
//   • The runtime YAML→agent path uses PowerFx for expression evaluation
//     (e.g., `=Env.MODEL_NAME` style placeholders). For our self-contained
//     demo we hard-code values, but production should reference env/config.
//   • `outputSchema` is a structured-output declaration. The model must
//     support JSON-mode / response-format-as-schema (gpt-4o family does).
public sealed class Scenario24_DeclarativeAgents : IScenario
{
    public string Number => "24";
    public string Title => "Declarative agents: YAML/JSON agent definitions";
    public string OneLiner => "ChatClientPromptAgentFactory + kind: Prompt YAML = an AIAgent.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        // Build a plain IChatClient — same shape as Scenario 00 Part 3.
        IChatClient chatClient = config.CreateChatClient().AsIChatClient();

        // --- Part 1: simplest possible declarative agent ---
        Ui.Section("Part 1: Minimal YAML — name + description + instructions");
        Ui.Note("The whole agent is data. No `new ChatClientAgent(...)` anywhere in user code.");

        const string minimalYaml = """
            kind: Prompt
            name: Concierge
            description: A terse hotel-concierge assistant.
            instructions: |
              You are a terse hotel concierge. Answer in one sentence.
              If you don't know, say "I'll have to check on that."
            """;

        var factory = new ChatClientPromptAgentFactory(chatClient);
        AIAgent concierge = (await factory.CreateFromYamlAsync(minimalYaml, ct))!;

        Console.WriteLine($"  agent name:        {concierge.Name}");
        Console.WriteLine($"  agent description: {concierge.Description}");

        Ui.User("What's the wifi password?");
        var resp1 = await concierge.RunAsync("What's the wifi password?", cancellationToken: ct);
        Ui.AgentPrefix(concierge.Name ?? "agent");
        Console.WriteLine(resp1.Text);

        // --- Part 2: model options (temperature/topP) ---
        Ui.Section("Part 2: `model.options` for temperature / topP");
        Ui.Note("Same agent shape, tuned for creativity vs. determinism via YAML alone.");

        const string creativeYaml = """
            kind: Prompt
            name: Poet
            description: A free-verse poet.
            instructions: You write four-line free-verse poems on any topic.
            model:
              options:
                temperature: 1.1
                topP: 0.95
            """;

        AIAgent poet = (await factory.CreateFromYamlAsync(creativeYaml, ct))!;
        Ui.User("Write a poem about declarative agents.");
        var resp2 = await poet.RunAsync("Write a poem about declarative agents.", cancellationToken: ct);
        Ui.AgentPrefix(poet.Name ?? "agent");
        Console.WriteLine(resp2.Text);

        // --- Part 3: structured output via outputSchema ---
        Ui.Section("Part 3: `outputSchema` declares the response shape");
        Ui.Note("Same idea as Scenario 03's RunAsync<T>, but declared in YAML — no C# DTO needed.");

        const string extractorYaml = """
            kind: Prompt
            name: TicketExtractor
            description: Extract structured ticket fields from a free-text report.
            instructions: |
              Extract the requested fields from the user's report. If a field is
              missing, return null. Never invent data. Always answer in JSON.
            outputSchema:
              properties:
                title:
                  type: string
                  required: true
                  description: One-line summary of the issue.
                service:
                  type: string
                  description: Affected service name.
                region:
                  type: string
                  description: Region the issue is observed in.
                severity:
                  type: string
                  description: One of P1, P2, P3, P4.
            """;

        AIAgent extractor = (await factory.CreateFromYamlAsync(extractorYaml, ct))!;
        const string raw =
            "Hey team — auth-service is degraded in eu-west-1. p95 is up by 4x. " +
            "Probably P2; not customer-down yet but logins are slow.";
        Ui.User(raw);
        var resp3 = await extractor.RunAsync(raw, cancellationToken: ct);
        Ui.AgentPrefix(extractor.Name ?? "agent");
        Console.WriteLine(resp3.Text);

        // --- Part 4: hot-swap by reloading the YAML ---
        Ui.Section("Part 4: Hot-swap by reloading the YAML");
        Ui.Note("In production this is the config-store read-loop; here we just rebuild from a new string.");

        const string updatedYaml = """
            kind: Prompt
            name: Concierge
            description: A terse hotel-concierge assistant (updated copy).
            instructions: |
              You are a terse hotel concierge. Answer in ONE sentence and
              ALWAYS end with: "Anything else?"
            """;

        AIAgent updated = (await factory.CreateFromYamlAsync(updatedYaml, ct))!;
        Ui.User("What time is breakfast?");
        var resp4 = await updated.RunAsync("What time is breakfast?", cancellationToken: ct);
        Ui.AgentPrefix(updated.Name ?? "agent");
        Console.WriteLine(resp4.Text);

        // --- Takeaways ---
        Ui.Section("Takeaways");
        Console.WriteLine("  • `kind: Prompt` YAML is the portable shape across Copilot Studio,");
        Console.WriteLine("    Foundry, and Microsoft Agent Framework. Same file, three runtimes.");
        Console.WriteLine("  • Move agent instructions OUT of your service binary. Treat them like");
        Console.WriteLine("    you treat database migrations: reviewable, versioned, hot-swappable.");
        Console.WriteLine("  • `outputSchema` makes structured output declarative — no C# DTO needed.");
        Console.WriteLine("  • Compose with Scenario 09: a declarative agent + an `AgentSkillsProvider`");
        Console.WriteLine("    gives you fully data-driven agents.");
        Console.WriteLine("  • Compose with Scenario 20: declarative agents don't bypass your policy");
        Console.WriteLine("    engine — they still hand tools to whatever curation pipeline you wired.");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 25 (declarative workflows — kind: Workflow, same idea),");
        Console.WriteLine("                SC 06 (middleware — still wraps a declarative agent the same way).");
    }
}
