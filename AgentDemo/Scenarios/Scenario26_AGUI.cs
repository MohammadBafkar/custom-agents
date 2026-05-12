using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.AGUI;
using Microsoft.Extensions.AI;

namespace AgentDemo.Scenarios;

// Scenario 26 — AG-UI: standardized agent ↔ UI protocol.
//
// THE PROTOCOL STACK YOU'RE BUILDING
//
//   The Agent Framework sits at the centre of three open protocols, each
//   solving a different "across the boundary" problem:
//
//                ┌─────────────────────────────────────┐
//                │              YOUR AGENT             │
//                └───┬─────────────────────────────┬───┘
//                    │                             │
//          ┌─────────▼─────────┐         ┌─────────▼─────────┐
//          │       MCP         │         │       AG-UI       │
//          │  agent → tools    │         │   agent → UI      │
//          │  (Scenario 08)    │         │   (this scenario) │
//          └─────────┬─────────┘         └─────────┬─────────┘
//                    │                             │
//                    ▼                             ▼
//             [external tools]              [web / mobile UI,
//                                            CopilotKit, etc.]
//
//                          ┌─────────────────┐
//                          │       A2A       │
//                          │ agent → agent   │
//                          │ (Scenario 12)   │
//                          └─────────────────┘
//
//   AG-UI is the protocol your *frontend* speaks. Pick it when:
//
//     • You deploy the agent as a remote service used by web/mobile clients.
//     • Multiple concurrent users hit the same agent and you need a
//       consistent wire shape.
//     • You want CopilotKit / AG-UI Dojo / any compatible UI to plug into
//       your backend with zero glue code.
//     • You need any of the seven AG-UI features:
//          1. Agentic chat
//          2. Backend tool rendering
//          3. Human-in-the-loop approvals
//          4. Agentic generative UI (long-running async tools)
//          5. Tool-based generative UI
//          6. Shared state (bidirectional)
//          7. Predictive state updates
//
//   Don't pick AG-UI when you're staying in-process — just call
//   `agent.RunAsync` / `RunStreamingAsync` directly (Scenario 01).
//   Don't pick AG-UI when the consumer is another agent — use A2A.
//
// HOW IT MAPS ONTO AGENT FRAMEWORK (from MS Learn integration docs)
//
//     AIAgent                       → AG-UI endpoint (one HTTP route)
//     agent.RunAsync()              → HTTP POST request
//     agent.RunStreamingAsync()     → SSE stream
//     AgentResponseUpdate           → AG-UI events (auto-translated)
//     AIFunctionFactory.Create(...) → "backend tool" events
//     ApprovalRequiredAIFunction    → "human-in-the-loop" events
//     AgentSession                  → ConversationId session
//     ChatResponseFormat.ForJsonSchema<T>() → "state snapshot" events
//
// SERVER SIDE — ASP.NET CORE (illustrative; this scenario consumes it)
//
//   In ProductionAssistant/Program.cs:
//
//     using Microsoft.Agents.AI.Hosting.AGUI.AspNetCore;
//     ...
//     var aguiAgent = app.Services.GetRequiredService<AIAgent>();
//     app.MapAGUI("/agui/devops-assistant", aguiAgent);
//
//   That's the whole server. The endpoint accepts HTTP POST with AG-UI
//   message payload, runs the agent, and streams AG-UI events back as SSE.
//   ApprovalRequiredAIFunction wrappers automatically translate into
//   AG-UI human-in-the-loop events; sessions are protocol-managed.
//
// CLIENT SIDE — WHAT THIS SCENARIO ACTUALLY DOES
//
//   Microsoft.Agents.AI.AGUI provides `AGUIChatClient`, an `IChatClient`
//   that speaks AG-UI to a remote endpoint. Wrap it in `.AsAIAgent()` and
//   you get a normal `AIAgent` whose Run methods stream over the wire.
//   The translation is transparent to your console code.
//
//   This scenario expects ProductionAssistant to be running locally with
//   the AG-UI endpoint mapped. Set `AGUI_SERVER_URL` to override.
//
//      cd ProductionAssistant && dotnet run         # in one terminal
//      cd AgentDemo && dotnet run -- 21              # in another
public sealed class Scenario26_AGUI : IScenario
{
    public string Number => "26";
    public string Title => "AG-UI: standardized agent ↔ UI protocol";
    public string OneLiner => "AGUIChatClient over SSE. Agent-to-UI, complement to MCP and A2A.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var endpoint = Environment.GetEnvironmentVariable("AGUI_SERVER_URL")
                       ?? "http://localhost:5000/agui/devops-assistant";

        // --- Part 1: explain the wire shape ---
        Ui.Section("Part 1: Wire shape");
        Ui.Note("AG-UI = HTTP POST + Server-Sent Events. Each SSE event has a typed shape:");
        Console.WriteLine("    RUN_STARTED   { runId, threadId }");
        Console.WriteLine("    TEXT_MESSAGE_START / CONTENT / END");
        Console.WriteLine("    TOOL_CALL_START / ARGS / END / RESULT");
        Console.WriteLine("    STATE_SNAPSHOT / STATE_DELTA   (JSON Patch)");
        Console.WriteLine("    STEP_STARTED / STEP_FINISHED   (workflow scenarios)");
        Console.WriteLine("    RUN_FINISHED  { runId, threadId }");
        Console.WriteLine("    RUN_ERROR     { code, message }");

        // --- Part 2: connect ---
        Ui.Section("Part 2: Connect AGUIChatClient → remote AG-UI endpoint");
        Console.WriteLine($"  endpoint: {endpoint}");
        Ui.Note("Pre-flight check: is ProductionAssistant running with MapAGUI registered?");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        if (!await IsReachableAsync(http, endpoint, ct))
        {
            Ui.Error("AG-UI endpoint not reachable. The scenario completed its structural " +
                     "explanation but cannot demonstrate a live round-trip without the server.");
            Console.WriteLine();
            Console.WriteLine("  To run the live round-trip:");
            Console.WriteLine("    1. In one terminal:  cd ProductionAssistant && dotnet run");
            Console.WriteLine("    2. In another:       cd AgentDemo && dotnet run -- 21");
            Console.WriteLine();
            PrintTakeaways();
            return;
        }

        IChatClient chatClient = new AGUIChatClient(
            httpClient: http,
            endpoint: endpoint,
            loggerFactory: null!,
            jsonSerializerOptions: null!,
            serviceProvider: null!);

        AIAgent agent = chatClient.AsAIAgent(
            name: "RemoteDevOpsAssistant",
            instructions: null); // server-side agent already has its instructions

        // --- Part 3: streamed round-trip ---
        Ui.Section("Part 3: Streamed round-trip via SSE");

        var session = await agent.CreateSessionAsync(ct);
        Ui.User("What's the build status for auth-service?");
        Ui.AgentPrefix(agent.Name ?? "agent");

        try
        {
            await foreach (var update in agent.RunStreamingAsync(
                "What's the build status for auth-service?", session, cancellationToken: ct))
            {
                if (update.Text is { Length: > 0 } text)
                    Console.Write(text);
            }
            Console.WriteLine();
        }
        catch (Exception ex)
        {
            Ui.Error($"stream error: {ex.GetType().Name}: {ex.Message}");
        }

        // --- Part 4: ConversationId continuity ---
        Ui.Section("Part 4: ConversationId continuity across turns");
        Ui.Note("The same AgentSession carries the AG-UI threadId, so server-side " +
                "context (tool history, RAG citations, approvals) persists.");

        Ui.User("And how about the rollback playbook for it?");
        Ui.AgentPrefix(agent.Name ?? "agent");
        try
        {
            await foreach (var update in agent.RunStreamingAsync(
                "And how about the rollback playbook for it?", session, cancellationToken: ct))
            {
                if (update.Text is { Length: > 0 } text)
                    Console.Write(text);
            }
            Console.WriteLine();
        }
        catch (Exception ex)
        {
            Ui.Error($"stream error: {ex.GetType().Name}: {ex.Message}");
        }

        PrintTakeaways();
    }

    private static async Task<bool> IsReachableAsync(HttpClient http, string endpoint, CancellationToken ct)
    {
        try
        {
            // Try the host root rather than the AG-UI path — POSTing to the
            // AG-UI endpoint with no body would error inside the protocol code.
            var uri = new Uri(endpoint);
            var rootUrl = $"{uri.Scheme}://{uri.Authority}/api/health";
            using var resp = await http.GetAsync(rootUrl, ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static void PrintTakeaways()
    {
        Ui.Section("Takeaways");
        Console.WriteLine("  • AG-UI is the agent↔UI complement to MCP (agent↔tools) and");
        Console.WriteLine("    A2A (agent↔agent). One protocol stack, three boundary problems.");
        Console.WriteLine("  • Server side is one line: app.MapAGUI(path, agent).");
        Console.WriteLine("    Client side is one line: new AGUIChatClient(http, endpoint).AsAIAgent().");
        Console.WriteLine("  • All seven AG-UI features map onto existing MEAI/Agent Framework");
        Console.WriteLine("    primitives — approvals (Scenario 13), tools (02), state (struct");
        Console.WriteLine("    outputs), etc. AG-UI is the wire, not a new programming model.");
        Console.WriteLine("  • Pair with CopilotKit on the frontend for ready-made React");
        Console.WriteLine("    components (chat, approvals, generative UI, shared state).");
        Console.WriteLine("  • Don't reach for AG-UI in-process — use direct agent calls.");
        Console.WriteLine("  • Don't reach for AG-UI for agent-to-agent — use A2A (Scenario 12).");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 12 (A2A — agent↔agent sibling of AG-UI's agent↔UI),");
        Console.WriteLine("                SC 07 (hosted tools — Responses + AG-UI is a natural pair).");
    }
}
