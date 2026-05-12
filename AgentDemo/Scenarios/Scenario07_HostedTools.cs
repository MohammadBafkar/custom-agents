using AgentDemo.Support;
using Microsoft.Agents.AI;
using OpenAI;
using OpenAI.Responses;

namespace AgentDemo.Scenarios;

// Scenario 07 — Hosted tools and the OpenAI Responses API.
//
// THE TWO OPENAI SURFACES (.NET)
//
//   OpenAI exposes (at least) three API surfaces; the .NET SDK ships
//   a typed client for each:
//
//     • Chat Completions  → `OpenAIClient.GetChatClient(model)`
//         The classic surface. Stateless: every call re-sends the full
//         message history. Function tools execute client-side. Used by
//         Scenarios 01-25 in this repo.
//
//     • Responses         → `OpenAIClient.GetResponsesClient()`
//         The new surface (since 2025). STATEFUL: each response carries
//         a `responseId` you can pass to continue the conversation
//         server-side. Supports HOSTED TOOLS that run on OpenAI's
//         infrastructure: code interpreter, file search, web search,
//         image generation, hosted MCP.
//
//     • Assistants        → `OpenAIClient.GetAssistantClient()` (legacy)
//         Older stateful surface; superseded by Responses for new work.
//         Microsoft.Agents.AI.OpenAI has explicit bindings for all three.
//
// WHY MOVE FROM CHAT COMPLETIONS TO RESPONSES
//
//   • Hosted tools — code execution, web search, file search without
//     standing up your own infrastructure for those operations.
//   • Server-managed state — no need to re-send the full history each
//     turn. Lower latency, cheaper, simpler client.
//   • Background mode — long-running responses you poll later.
//   • Same MEAI / Agent Framework abstractions on top. From your
//     application code's point of view, this is a one-line swap.
//
// WHAT THIS SCENARIO DOES
//
//   • Part 1: Side-by-side comparison of the client construction.
//   • Part 2: Build an agent over the Responses client and exercise it.
//   • Part 3: Survey the available hosted tools (illustrative only —
//     running code-interpreter costs real money and isn't necessary
//     to teach the concept). The shape is exactly the same as Scenario
//     02's function tools: hand the tool to the agent and the framework
//     wires the rest.
//   • Part 4: Server-managed conversation continuity via responseId.
//
// PACKAGES
//
//     OpenAI                       (already in the project)
//     Microsoft.Agents.AI.OpenAI   (already in the project — provides
//                                   `OpenAIResponseClientExtensions.AsAIAgent(...)`)
public sealed class Scenario07_HostedTools : IScenario
{
    public string Number => "07";
    public string Title => "Hosted tools + the OpenAI Responses API";
    public string OneLiner => "GetResponsesClient().AsAIAgent(...) for server-side state and hosted tools.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var openAi = config.CreateOpenAIClient();

        // --- Part 1: side-by-side client construction ---
        Ui.Section("Part 1: Chat Completions vs Responses — one line difference");
        Console.WriteLine("  // Chat Completions (every other scenario in this repo):");
        Console.WriteLine("  var chatClient = openAi.GetChatClient(\"gpt-4o-mini\");");
        Console.WriteLine("  var agent = chatClient.AsAIAgent(name: ..., instructions: ...);");
        Console.WriteLine();
        Console.WriteLine("  // Responses (this scenario):");
        Console.WriteLine("  var respClient = openAi.GetResponsesClient();");
        Console.WriteLine("  var agent = respClient.AsAIAgent(name: ..., model: \"gpt-4o-mini\", instructions: ...);");
        Console.WriteLine();
        Ui.Note("Same `AIAgent` surface afterward. The Responses client just keeps state " +
                "on the server side and unlocks hosted tools.");

        // --- Part 2: build a Responses-backed agent and run it ---
        Ui.Section("Part 2: Build a Responses-backed agent");

        ResponsesClient respClient = openAi.GetResponsesClient();
        AIAgent agent = respClient.AsAIAgent(
            name: "ResponsesBot",
            description: "Backed by the OpenAI Responses API.",
            instructions: "You are a terse senior engineer. Answer in one sentence.",
            model: config.Model);

        Ui.User("In one sentence, what's the difference between Chat Completions and Responses?");
        var resp1 = await agent.RunAsync(
            "In one sentence, what's the difference between Chat Completions and Responses?",
            cancellationToken: ct);
        Ui.AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(resp1.Text);

        // --- Part 3: hosted-tools survey ---
        Ui.Section("Part 3: Hosted tools available via the Responses API");
        Ui.Note("Each one is a typed object from `OpenAI.Responses.*`. You attach it to the " +
                "ResponseOptions (or via the agent's ChatOptions) and the model invokes it on " +
                "OpenAI's infrastructure. No client-side execution.");

        var hostedTools = new (string Tool, string Type, string UseFor)[]
        {
            ("Code Interpreter", "OpenAI.Responses.CodeInterpreterTool",
                "Run Python in a sandbox: data analysis, plotting, deterministic math, file processing."),
            ("File Search", "OpenAI.Responses.FileSearchTool (where available)",
                "Vector search over uploaded files. Hosted RAG without your own vector DB."),
            ("Web Search", "OpenAI.Responses.WebSearchTool (where available)",
                "Real-time web search with citations. Augments the model with current info."),
            ("Image Generation", "OpenAI.Responses.ImageGenerationTool",
                "Generate images inline with the response (gpt-image-1, etc.)."),
            ("Hosted MCP", "OpenAI.Responses.HostedMcpTool (where available)",
                "Call an MCP server URL directly from the model side — no local proxy needed " +
                "(contrast with Scenario 08's local MCP)."),
        };
        foreach (var (tool, type, useFor) in hostedTools)
        {
            Console.WriteLine($"  {tool,-18}  {type}");
            Console.WriteLine($"  {"",-18}  {useFor}");
        }

        Ui.Note("Not every tool is available on every model/account. Tool availability and " +
                "billing are governed by your OpenAI subscription; see https://platform.openai.com/.");

        // Illustrative wiring (not executed — code-interpreter runs cost money):
        Ui.Section("Part 4: Illustrative wiring (not executed)");
        Console.WriteLine("  // Adding code interpreter to a Responses-backed agent:");
        Console.WriteLine("  var codeInterp = new CodeInterpreterTool(");
        Console.WriteLine("      new CodeInterpreterToolContainer(");
        Console.WriteLine("          new AutomaticCodeInterpreterToolContainerConfiguration()));");
        Console.WriteLine("  var responseOptions = new ResponseCreationOptions");
        Console.WriteLine("  {");
        Console.WriteLine("      Tools = { codeInterp },");
        Console.WriteLine("  };");
        Console.WriteLine("  // pass responseOptions through the agent's run call");

        // --- Part 5: server-managed continuity ---
        Ui.Section("Part 5: Server-managed conversation continuity");
        Ui.Note("Each response carries a `responseId`. Pass it to the next call instead of the " +
                "full history. Saves tokens; the server picks up where it left off.");

        var session = await agent.CreateSessionAsync(ct);
        Ui.User("My ticket id is TCK-2031.");
        var t1 = await agent.RunAsync("My ticket id is TCK-2031.", session, cancellationToken: ct);
        Ui.AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(t1.Text);

        Ui.User("What ticket id did I just give you?");
        var t2 = await agent.RunAsync("What ticket id did I just give you?", session, cancellationToken: ct);
        Ui.AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(t2.Text);

        Ui.Note("With Chat Completions the session re-sends the full prior history. With " +
                "Responses, the session holds a server-side responseId and only the new turn " +
                "travels the wire. Functionally equivalent; cheaper and lower-latency.");

        // --- Takeaways ---
        Ui.Section("Takeaways");
        Console.WriteLine("  • Responses is the new OpenAI surface. Stateful, hosted-tool-aware,");
        Console.WriteLine("    background-run-aware. Use it for new agent builds going forward.");
        Console.WriteLine("  • Same MEAI abstractions on top — the swap is one line.");
        Console.WriteLine("  • Hosted tools (code interpreter, file search, web search, image gen,");
        Console.WriteLine("    hosted MCP) shift work from your infra to OpenAI's. Pick when:");
        Console.WriteLine("     • you don't want to operate the tool's infrastructure yourself,");
        Console.WriteLine("     • the model invoking the tool with no client round-trip is faster.");
        Console.WriteLine("  • For 'agent talks to YOUR external tool', Scenario 08 (local MCP)");
        Console.WriteLine("    is still the right answer.");
        Console.WriteLine("  • Pair with Scenario 05 (server-managed sessions): the responseId");
        Console.WriteLine("    flow is the natural fit for Responses-backed agents.");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 03 (local function tools — when you own the runtime),");
        Console.WriteLine("                SC 26 (AG-UI — wire hosted-tool agents to a frontend).");
    }
}
