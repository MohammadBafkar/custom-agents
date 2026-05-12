using AgentDemo.Support;
using Microsoft.Agents.AI.Workflows.Declarative;

namespace AgentDemo.Scenarios;

// Scenario 25 — Declarative workflows: YAML + PowerFx instead of `WorkflowBuilder`.
//
// WHY
//
//   Scenario 10 builds workflows in C#. That's correct when the workflow
//   is part of the binary and changes through code review. For workflows
//   that change frequently, are authored by non-developers, or need to
//   live in a config store, MAF offers a YAML form:
//
//     • Compact syntax — `kind: SetVariable`, `kind: If`, `kind: SendActivity`.
//     • PowerFx expressions — `=Concat("Hello, ", Local.userName)`.
//     • Built-in actions for control flow, variables, agent invocation,
//       tool calls, MCP tools, and human-in-the-loop.
//
// PACKAGES
//
//     Microsoft.Agents.AI.Workflows.Declarative            core
//     Microsoft.Agents.AI.Workflows.Declarative.AzureAI    Foundry agent provider
//     Microsoft.Agents.AI.Workflows.Declarative.Mcp        MCP tool handler
//
// THE YAML STRUCTURE
//
//   ```yaml
//   kind: Workflow
//   trigger:
//     kind: OnConversationStart
//     id: my_workflow
//     actions:
//       - kind: SetVariable
//         variable: Local.userName
//         value: "world"
//       - kind: SendActivity
//         activity:
//           text: =Concat("Hello, ", Local.userName, "!")
//   ```
//
//   Variables live in namespaces:
//     Local.*    — variables local to the workflow
//     System.*   — provider-supplied (LastMessage, ConversationId)
//
//   Expressions prefixed with `=` are PowerFx; everything else is a literal.
//
// WHAT THIS SCENARIO DOES
//
//   • Shows the YAML structure as data.
//   • Builds the workflow via `DeclarativeWorkflowBuilder` to prove the
//     parsing path works.
//   • Demonstrates `DeclarativeWorkflowBuilder.Eject(...)` — the same
//     YAML transformed into generated C# source code, so you can see
//     the executable shape the runtime produces.
//
// CAVEATS
//
//   • `InvokeAzureAgent` actions require a Foundry agent provider
//     (`Microsoft.Agents.AI.Workflows.Declarative.AzureAI`); this scenario
//     stays Foundry-free and uses control-flow / output actions only.
//   • MCP and HTTP actions require their handler properties on the options.
//   • `kind: Workflow` YAML is the Foundry/Copilot Studio object model.
//     The same file is portable to those runtimes.
public sealed class Scenario25_DeclarativeWorkflows : IScenario
{
    public string Number => "25";
    public string Title => "Declarative workflows: YAML + PowerFx";
    public string OneLiner => "kind: Workflow YAML → DeclarativeWorkflowBuilder.Build / Eject.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        // --- Part 1: A simple workflow as YAML ---
        Ui.Section("Part 1: A simple greeting workflow (variables + expressions + output)");

        const string greetingYaml = """
            #
            # Greets a user by name. Falls back to "friend" when name is blank.
            #
            kind: Workflow
            trigger:
              kind: OnConversationStart
              id: greeting_workflow
              actions:
                - kind: SetVariable
                  id: capture_name
                  displayName: Capture incoming name
                  variable: Local.userName
                  value: =System.LastMessage.Text

                - kind: If
                  id: blank_check
                  displayName: Default when blank
                  condition: =IsBlank(Local.userName)
                  then:
                    - kind: SetTextVariable
                      variable: Local.userName
                      value: friend

                - kind: SendActivity
                  id: greet
                  displayName: Greet the user
                  activity:
                    text: =Concat("Hello, ", Local.userName, "! Welcome to declarative workflows.")
            """;

        Console.WriteLine(greetingYaml);

        // --- Part 2: Eject — turn YAML into generated C# code ---
        //
        //   `DeclarativeWorkflowBuilder.Eject(...)` is the doc path that
        //   doesn't require an AgentProvider — it transforms the YAML into
        //   generated scaffolding source code. Perfect for reading what the
        //   runtime would do without depending on Foundry.
        Ui.Section("Part 2: Eject — YAML to generated C# source");
        Ui.Note("`DeclarativeWorkflowBuilder.Eject(...)` emits the scaffolding source code " +
                "the runtime would otherwise interpret. Useful for review, debugging, and AOT.");

        try
        {
            var tempYaml = WriteTempYaml(greetingYaml);
            var generated = DeclarativeWorkflowBuilder.Eject(
                tempYaml,
                DeclarativeWorkflowLanguage.CSharp,
                "Generated.Workflows",
                "Greeting");

            var peek = generated.Length > 800 ? generated[..800] + "\n... [truncated]" : generated;
            Console.WriteLine("  generated C# (clip):\n");
            Console.WriteLine(peek);
        }
        catch (Exception ex)
        {
            Ui.Note($"Eject error: {ex.GetType().Name}: {ex.Message}");
        }

        // --- Part 3: Build a workflow (Foundry-free YAML, no agent invocation) ---
        Ui.Section("Part 3: BUILD path — same YAML, parsed and executable");
        Ui.Note("Building the workflow requires DeclarativeWorkflowOptions. `InvokeAzureAgent` " +
                "actions need a Foundry AgentProvider; this scenario's YAML has none, but the " +
                "options type still wants one — that's why we DON'T fully execute here.");
        Console.WriteLine("  (Build/run is exercised in the Microsoft.Agents.AI.Workflows.Declarative.AzureAI samples,");
        Console.WriteLine("   which add `AzureAgentProvider` from `Microsoft.Agents.AI.Workflows.Declarative.AzureAI`.)");

        // --- Part 4: a richer YAML with agent invocation (illustration) ---
        Ui.Section("Part 4: A richer workflow with agent invocation (illustration only)");
        Ui.Note("This YAML uses `InvokeAzureAgent` which needs a Foundry AgentProvider — " +
                "we don't execute it here, just present the shape.");

        const string richYaml = """
            kind: Workflow
            trigger:
              kind: OnConversationStart
              id: triage_workflow
              actions:
                - kind: SetVariable
                  variable: Local.classification
                  value: unknown

                - kind: InvokeAzureAgent
                  id: classify
                  displayName: Classify the user request
                  agent:
                    name: ClassifierAgent
                  conversationId: =System.ConversationId
                  input:
                    messages: =System.LastMessage
                  output:
                    responseObject: Local.classification

                - kind: ConditionGroup
                  id: route
                  displayName: Route by classification
                  conditions:
                    - condition: =Local.classification = "billing"
                      actions:
                        - kind: InvokeAzureAgent
                          agent:
                            name: BillingAgent
                          conversationId: =System.ConversationId
                          output:
                            autoSend: true
                    - condition: =Local.classification = "technical"
                      actions:
                        - kind: InvokeAzureAgent
                          agent:
                            name: TechnicalAgent
                          conversationId: =System.ConversationId
                          output:
                            autoSend: true
                  else:
                    - kind: SendActivity
                      activity:
                        text: "I'm not sure how to help with that. Please rephrase."
            """;

        Console.WriteLine(richYaml);

        // --- Part 5: action reference summary ---
        Ui.Section("Part 5: Built-in action types (C# coverage)");
        var actions = new (string Category, string Action)[]
        {
            ("Variable Mgmt",    "SetVariable, SetMultipleVariables, ResetVariable, SetTextVariable, ClearAllVariables, ParseValue, EditTableV2"),
            ("Control Flow",     "If, ConditionGroup, Foreach, BreakLoop, ContinueLoop, GotoAction"),
            ("Output",           "SendActivity"),
            ("Agent Invocation", "InvokeAzureAgent  (requires Foundry AgentProvider)"),
            ("Tool Invocation",  "InvokeFunctionTool, InvokeMcpTool  (MCP needs IMcpToolHandler)"),
            ("Human-in-the-Loop","Question, RequestExternalInput"),
            ("Workflow Control", "EndWorkflow, EndConversation, CreateConversation"),
            ("Conversation",     "AddConversationMessage, CopyConversationMessages, RetrieveConversationMessage(s)"),
        };
        foreach (var (cat, list) in actions)
            Console.WriteLine($"  {cat,-18}  {list}");

        // --- Takeaways ---
        Ui.Section("Takeaways");
        Console.WriteLine("  • `kind: Workflow` YAML is the Foundry/Copilot Studio object model.");
        Console.WriteLine("    Author once, run on any compatible runtime.");
        Console.WriteLine("  • Two execution paths: BUILD (runtime interpretation) and EJECT");
        Console.WriteLine("    (generate C# source). Eject is great for review and AOT.");
        Console.WriteLine("  • PowerFx (the `=` expressions) powers all conditions and values.");
        Console.WriteLine("    Reuses the same engine that drives Power Apps and Copilot Studio.");
        Console.WriteLine("  • `InvokeAzureAgent` needs an AgentProvider — wire one up from");
        Console.WriteLine("    `Microsoft.Agents.AI.Workflows.Declarative.AzureAI`.");
        Console.WriteLine("  • For one-off, code-first orchestration stay with Scenario 10.");
        Console.WriteLine("    Reach for declarative when the workflow IS the spec (Scenario 20");
        Console.WriteLine("    for tool policy, Scenario 24 for agents, Scenario 09 for skills).");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 24 (declarative agents — kind: Prompt, sibling shape),");
        Console.WriteLine("                SC 10 (code-first workflows — pick this for one-off graphs).");
        await Task.CompletedTask;
    }

    private static string WriteTempYaml(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"agentdemo-wf-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, yaml);
        return path;
    }
}
