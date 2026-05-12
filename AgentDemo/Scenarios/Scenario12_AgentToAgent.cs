using A2A;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using OpenAI.Chat;

namespace AgentDemo.Scenarios;

// Scenario 12 -- Agent-to-agent communication patterns.
//
// COMMUNICATION OPTIONS
//   1. Direct orchestration in code: one process owns all agents. Lowest
//      latency, easiest debugging, no network boundary.
//   2. Agent-as-tool: a coordinator calls a specialist via AsAIFunction().
//      Great when a sub-task deserves its own prompt/tools/model, but still
//      lives in the same trust boundary.
//   3. Workflow handoff: the framework decides which agent is currently
//      speaking and can return to the previous agent. Best for typed,
//      observable multi-agent conversations.
//   4. Shared blackboard: agents communicate through durable state
//      (database, issue, document, vector index). Best for long-lived work.
//   5. A2A: a remote agent is wrapped as an AIAgent. Best when another team,
//      service, language, or framework owns the agent.
//
// WHAT this shows
//   • A local agent-as-tool conversation that runs without extra services.
//   • Optional A2A direct configuration. Set A2A_AGENT_ENDPOINT to any
//     A2A-compliant endpoint, for example:
//       A2A_AGENT_ENDPOINT=http://localhost:5000/a2a/devops-assistant
//
// CURRENT DOCS NOTE
//   Microsoft Learn now documents three discovery modes for A2A:
//     A2ACardResolver.GetAIAgentAsync(), AgentCard.AsAIAgent(), and
//     new A2AClient(uri).AsAIAgent(...). HTTP+JSON is preferred by default,
//     with JSON-RPC available when selected by A2AClientOptions.
public sealed class Scenario12_AgentToAgent : IScenario
{
    public string Number => "12";
    public string Title => "Agent-to-agent: in-process, handoff, A2A";
    public string OneLiner => "Communication patterns and optional remote A2A agent call.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var chatClient = config.CreateChatClient();

        PrintDecisionMap();

        Ui.Section("Part 1: in-process agent-as-tool");
        Ui.Note("The coordinator talks to two specialists through AIAgent.AsAIFunction().");

        AIAgent incidentAnalyst = chatClient.AsAIAgent(
            name: "IncidentAnalyst",
            instructions:
                "You analyze incident evidence. Return exactly three bullets: likely cause, missing evidence, next check.");

        AIAgent commsWriter = chatClient.AsAIAgent(
            name: "CommsWriter",
            instructions:
                "You write concise internal incident updates. Return a Slack-ready update under 80 words.");

        AIAgent coordinator = chatClient.AsAIAgent(
            name: "A2ACoordinator",
            instructions:
                "You coordinate incident work. Use IncidentAnalyst for diagnosis and CommsWriter for stakeholder updates. " +
                "Make it clear which specialist contributed what.",
            tools:
            [
                incidentAnalyst.AsAIFunction(),
                commsWriter.AsAIFunction(),
            ]);

        const string prompt =
            "Auth-service 5xx is up after the last deploy. Build was green, p95 latency doubled, and rollback is available. " +
            "Diagnose the situation and draft an internal update.";

        Ui.User(prompt);
        AgentResponse local = await coordinator.RunAsync(prompt, cancellationToken: ct);
        Ui.AgentPrefix("A2ACoordinator");
        Console.WriteLine(local.Text);

        Ui.Section("Part 2: optional remote A2A call");
        await TryRemoteA2AAsync(ct);

        Ui.Section("Takeaways");
        Console.WriteLine("  • Same process + same owner: direct orchestration or agent-as-tool.");
        Console.WriteLine("  • Known path + audit/checkpoint needs: workflow handoff or explicit graph.");
        Console.WriteLine("  • Long-lived collaboration: shared blackboard state plus clear ownership.");
        Console.WriteLine("  • Cross-service or cross-framework boundary: A2A with agent-card discovery.");
        Console.WriteLine("  • Remote agents are services: handle latency, auth, timeouts, versioning, and state loss.");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 11 (in-process dynamic teams — same routing, no HTTP),");
        Console.WriteLine("                SC 26 (AG-UI — the agent↔UI complement to A2A's agent↔agent).");
    }

    private static void PrintDecisionMap()
    {
        Ui.Section("Decision map");
        Console.WriteLine("  direct code        same process, fastest path, full control");
        Console.WriteLine("  agent-as-tool      specialist prompt/tools/model, coordinator stays in charge");
        Console.WriteLine("  workflow handoff   typed graph, observable routing, checkpoint-friendly");
        Console.WriteLine("  shared blackboard  durable collaboration through database/docs/issues");
        Console.WriteLine("  A2A                remote agent behind an HTTP protocol boundary");
    }

    private static async Task TryRemoteA2AAsync(CancellationToken ct)
    {
        var endpoint = Environment.GetEnvironmentVariable("A2A_AGENT_ENDPOINT");
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            Ui.Note("A2A_AGENT_ENDPOINT is not set, so the remote call is skipped.");
            Console.WriteLine("  Example:");
            Console.WriteLine("  export A2A_AGENT_ENDPOINT=\"http://localhost:5000/a2a/devops-assistant\"");
            Console.WriteLine("  dotnet run -- 10");
            return;
        }

        try
        {
            A2AClient client = new(new Uri(endpoint));
            AIAgent remote = client.AsAIAgent(
                name: "RemoteA2AAgent",
                description: "Remote agent exposed through the Agent-to-Agent protocol.");

            Ui.User("Introduce your capabilities in one sentence, then answer: what should I send you?");
            AgentResponse response = await remote.RunAsync(
                "Introduce your capabilities in one sentence, then answer: what should I send you?",
                cancellationToken: ct);

            Ui.AgentPrefix("RemoteA2AAgent");
            Console.WriteLine(response.Text);
        }
        catch (Exception ex)
        {
            Ui.Error($"A2A call failed: {ex.Message}");
        }
    }
}
