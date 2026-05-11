using System.ComponentModel;
using System.Text.Json;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using OpenAI;
using OpenAI.Chat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace AgentDemo.Scenarios;

// Scenario 08 — Model Context Protocol (MCP): discover, classify, curate, approve.
//
// WHY THIS MATTERS
//   MCP turns "what tools does my agent have?" from a compile-time question into
//   a runtime one. Tools are discovered from a server you didn't write, with
//   names and descriptions you didn't choose. That is powerful — and exactly
//   why you can't hand the raw list to the model without thinking about it.
//
// THE PIPELINE we teach here:
//
//     [MCP server] --discover--> [raw tools]
//                                    │
//                                    ▼
//                          ┌───────────────────┐
//                          │  RISK CLASSIFIER  │   read-only / mutating /
//                          └─────────┬─────────┘   external / blocked
//                                    │
//                                    ▼
//                          ┌───────────────────┐
//                          │      CURATOR      │   drop blocked
//                          │                   │   wrap mutating in
//                          │                   │   ApprovalRequiredAIFunction
//                          └─────────┬─────────┘
//                                    │
//                                    ▼
//                              [agent toolset]
//
// OFFLINE BY DEFAULT
//   This scenario uses an in-memory "mock catalog" that imitates the shape an
//   MCP client returns, so the demo is reproducible and runs offline. Set
//   MCP_SERVER_COMMAND (e.g. "npx") and MCP_SERVER_ARGS (e.g.
//   "-y @modelcontextprotocol/server-everything") to swap in a real MCP server.
//   The downstream pipeline (classify → curate → run) is identical either way —
//   which is exactly the point: integration risk lives in your curation layer,
//   not in the wire protocol.
//
// CITATION
//   See Microsoft Learn: "Using MCP tools with Agents" for the canonical
//   StdioClientTransport + McpClientFactory shape used by the real path.
public sealed class Scenario08_MCPTools : IScenario
{
    public string Number => "08";
    public string Title => "MCP tools: discover, classify, curate, approve";
    public string OneLiner => "ModelContextProtocol → risk-classify → wrap mutating with approval.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var openAi = config.CreateOpenAIClient();
        ChatClient chatClient = openAi.GetChatClient(config.Model);

        // --- Part 1: discover tools ---
        Ui.Section("Part 1: Discover tools from an MCP catalog");
        await using IDemoToolCatalog catalog = await OpenCatalogAsync(ct);
        IReadOnlyList<AITool> raw = await catalog.ListToolsAsync(ct);

        Ui.Note($"Catalog: {catalog.SourceDescription}");
        foreach (var t in raw)
        {
            var fn = t as AIFunction;
            Console.WriteLine($"  • {fn?.Name ?? t.GetType().Name}: {fn?.Description}");
        }

        // --- Part 2: classify by risk ---
        Ui.Section("Part 2: Risk-classify each tool");
        Ui.Note("Heuristic: verb prefix in name + description keywords. " +
                "Production: explicit per-tool policy (Scenario 20).");

        var classified = raw.Select(t => new ClassifiedTool(t, ClassifyRisk(t))).ToList();
        foreach (var c in classified)
        {
            var color = c.Risk switch
            {
                ToolRisk.ReadOnly => ConsoleColor.Green,
                ToolRisk.Mutating => ConsoleColor.Yellow,
                ToolRisk.External => ConsoleColor.Yellow,
                ToolRisk.Blocked => ConsoleColor.Red,
                _ => ConsoleColor.Gray,
            };
            Console.ForegroundColor = color;
            Console.Write($"  [{c.Risk,-8}] ");
            Console.ResetColor();
            Console.WriteLine(((AIFunction)c.Tool).Name);
        }

        // --- Part 3: curate ---
        Ui.Section("Part 3: Curate — drop blocked, wrap mutating in approval");

        var curated = new List<AITool>();
        foreach (var c in classified)
        {
            switch (c.Risk)
            {
                case ToolRisk.Blocked:
                    Console.WriteLine($"  dropped:    {((AIFunction)c.Tool).Name}");
                    break;
                case ToolRisk.Mutating:
                case ToolRisk.External:
                    if (c.Tool is AIFunction fn)
                    {
                        curated.Add(new ApprovalRequiredAIFunction(fn));
                        Console.WriteLine($"  wrapped:    {fn.Name}  (approval required)");
                    }
                    else
                    {
                        // Non-function tools can't be wrapped; drop them defensively.
                        Console.WriteLine($"  dropped:    {c.Tool.GetType().Name}  (non-function tool, can't wrap)");
                    }
                    break;
                case ToolRisk.ReadOnly:
                    curated.Add(c.Tool);
                    Console.WriteLine($"  passthrough:{((AIFunction)c.Tool).Name}");
                    break;
            }
        }

        // --- Part 4: run an agent with the curated toolset ---
        Ui.Section("Part 4: Run the agent against the curated toolset");

        AIAgent agent = chatClient.AsAIAgent(
            name: "DevOpsBot",
            instructions:
                "You help with devops tasks. Use the provided tools. " +
                "If a tool needs approval, propose it and explain why.",
            tools: curated);

        AgentSession session = await agent.CreateSessionAsync(ct);

        // Read-only turn — should auto-execute, no approval needed.
        Ui.Section("4a) A read-only request");
        await Turn(agent, session, "Look up ticket TCK-2031 and summarize its status.", ct);

        // Mutating turn — should surface a ToolApprovalRequestContent.
        Ui.Section("4b) A mutating request (approval required)");
        Ui.User("Open a new change request for upgrading the auth-service to v2.1.0.");
        var resp = await agent.RunAsync(
            "Open a new change request for upgrading the auth-service to v2.1.0.",
            session, cancellationToken: ct);

        var approvalRequests = resp.Messages
            .SelectMany(m => m.Contents)
            .OfType<ToolApprovalRequestContent>()
            .ToList();

        if (approvalRequests.Count == 0)
        {
            Ui.AgentPrefix(agent.Name ?? "agent");
            Console.WriteLine(resp.Text);
            Ui.Note("Model didn't request a wrapped tool. (Models vary — re-run if needed.)");
        }
        else
        {
            foreach (var req in approvalRequests)
            {
                var fn = req.ToolCall as FunctionCallContent;
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"  [approval needed] tool={fn?.Name}  args={JsonSerializer.Serialize(fn?.Arguments)}");
                Console.ResetColor();
            }
            Ui.Note("Auto-approving for demo. In production this would be a human decision " +
                    "(Slack button, web modal, ServiceNow ticket).");

            var approvalContents = approvalRequests
                .Select(req => (AIContent)req.CreateResponse(true))
                .ToList();
            var followUp = new ChatMessage(ChatRole.User, approvalContents);
            var final = await agent.RunAsync(followUp, session, cancellationToken: ct);
            Ui.AgentPrefix(agent.Name ?? "agent");
            Console.WriteLine(final.Text);
        }

        // --- Takeaways ---
        Ui.Section("Takeaways");
        Console.WriteLine("  • MCP discovery is runtime input. Treat it like untrusted user data.");
        Console.WriteLine("  • Classify before exposing — verb prefix + description keywords is");
        Console.WriteLine("    a starting heuristic; declarative per-tool policy belongs in");
        Console.WriteLine("    Scenario 20 (PolicyEngine).");
        Console.WriteLine("  • ApprovalRequiredAIFunction is your safety net — same pattern as");
        Console.WriteLine("    Scenario 13, applied to tools you didn't write.");
        Console.WriteLine("  • Real MCP server: set MCP_SERVER_COMMAND + MCP_SERVER_ARGS env vars.");
        Console.WriteLine("    The curation pipeline downstream does not change.");
    }

    private static async Task Turn(AIAgent agent, AgentSession session, string text, CancellationToken ct)
    {
        Ui.User(text);
        var resp = await agent.RunAsync(text, session, cancellationToken: ct);
        Ui.AgentPrefix(agent.Name ?? "agent");
        Console.WriteLine(resp.Text);
    }

    // ----- Catalog selection -----

    private static async Task<IDemoToolCatalog> OpenCatalogAsync(CancellationToken ct)
    {
        var command = Environment.GetEnvironmentVariable("MCP_SERVER_COMMAND");
        if (!string.IsNullOrWhiteSpace(command))
        {
            try
            {
                var args = (Environment.GetEnvironmentVariable("MCP_SERVER_ARGS") ?? "")
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return await McpServerToolCatalog.ConnectAsync(command, args, ct);
            }
            catch (Exception ex)
            {
                Ui.Note($"MCP server connect failed ({ex.GetType().Name}: {ex.Message}). " +
                        "Falling back to mock catalog.");
            }
        }
        return new MockToolCatalog();
    }

    // ----- Risk classification -----

    private enum ToolRisk { ReadOnly, Mutating, External, Blocked }

    private sealed record ClassifiedTool(AITool Tool, ToolRisk Risk);

    private static readonly string[] ReadOnlyPrefixes =
        ["get", "list", "search", "find", "read", "describe", "show", "lookup", "fetch", "query"];

    private static readonly string[] MutatingPrefixes =
        ["create", "update", "delete", "patch", "set", "trigger", "deploy", "open", "close", "merge", "push"];

    private static readonly string[] ExternalKeywords =
        ["email", "sms", "slack", "webhook", "notify", "publish", "send"];

    private static readonly string[] BlockedKeywords =
        ["exec", "shell", "eval", "sql_raw", "run_arbitrary"];

    private static ToolRisk ClassifyRisk(AITool tool)
    {
        if (tool is not AIFunction fn) return ToolRisk.Blocked;
        var name = fn.Name.ToLowerInvariant();
        var desc = (fn.Description ?? "").ToLowerInvariant();

        if (BlockedKeywords.Any(k => name.Contains(k) || desc.Contains(k)))
            return ToolRisk.Blocked;
        if (ExternalKeywords.Any(k => name.Contains(k) || desc.Contains(k)))
            return ToolRisk.External;

        // Match a verb prefix at the start of the name. Real MCP servers
        // surface tools in many naming styles (camelCase, snake_case,
        // kebab-case) so we look for any known verb at the start rather
        // than splitting on a single delimiter.
        if (MutatingPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
            return ToolRisk.Mutating;
        if (ReadOnlyPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
            return ToolRisk.ReadOnly;

        // Unknown verb — be conservative.
        return ToolRisk.Mutating;
    }

    // ----- Catalog abstractions -----

    private interface IDemoToolCatalog : IAsyncDisposable
    {
        string SourceDescription { get; }
        Task<IReadOnlyList<AITool>> ListToolsAsync(CancellationToken ct);
    }

    // Real path: spawns an MCP server over stdio and lists its tools.
    private sealed class McpServerToolCatalog : IDemoToolCatalog
    {
        private readonly McpClient _client;
        private readonly string _label;

        private McpServerToolCatalog(McpClient client, string label)
        {
            _client = client;
            _label = label;
        }

        public string SourceDescription => $"MCP server ({_label})";

        public static async Task<McpServerToolCatalog> ConnectAsync(
            string command, string[] args, CancellationToken ct)
        {
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "AgentDemoScenario12",
                Command = command,
                Arguments = args,
            });
            var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
            return new McpServerToolCatalog(client, $"{command} {string.Join(' ', args)}");
        }

        public async Task<IReadOnlyList<AITool>> ListToolsAsync(CancellationToken ct)
        {
            var tools = await _client.ListToolsAsync(cancellationToken: ct);
            return tools.Cast<AITool>().ToList();
        }

        public async ValueTask DisposeAsync() => await _client.DisposeAsync();
    }

    // Mock path: deterministic, offline, same shape as a real catalog.
    private sealed class MockToolCatalog : IDemoToolCatalog
    {
        public string SourceDescription => "in-memory mock (set MCP_SERVER_COMMAND for real MCP)";

        public Task<IReadOnlyList<AITool>> ListToolsAsync(CancellationToken ct)
        {
            IReadOnlyList<AITool> tools =
            [
                AIFunctionFactory.Create(LookupTicket),
                AIFunctionFactory.Create(SearchRunbooks),
                AIFunctionFactory.Create(CreateChangeRequest),
                AIFunctionFactory.Create(SendSlackNotification),
                AIFunctionFactory.Create(ExecShell),
            ];
            return Task.FromResult(tools);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        // --- Mock MCP tools ---

        [Description("Looks up a devops ticket by id and returns its current status.")]
        private static string LookupTicket(
            [Description("Ticket id, e.g. 'TCK-2031'.")] string ticketId) =>
            $$"""
            {"id":"{{ticketId}}","title":"Auth service intermittent 5xx","status":"investigating","severity":"P2","assignee":"oncall-eu"}
            """;

        [Description("Searches the internal runbook library for matching procedures.")]
        private static string SearchRunbooks(
            [Description("Free-text query.")] string query) =>
            $$"""
            {"query":"{{query}}","results":[{"id":"RB-014","title":"Roll back a service deployment"},{"id":"RB-022","title":"Rotate JWT signing keys"}]}
            """;

        [Description("Creates a new change request and returns its id. Mutates the change-management system.")]
        private static string CreateChangeRequest(
            [Description("Service name.")] string service,
            [Description("Target version, semver.")] string version) =>
            $$"""
            {"id":"CHG-9001","service":"{{service}}","version":"{{version}}","state":"draft"}
            """;

        [Description("Sends a Slack notification to a channel. External side effect.")]
        private static string SendSlackNotification(
            [Description("Channel, e.g. '#devops'.")] string channel,
            [Description("Message body.")] string message) =>
            $$"""
            {"channel":"{{channel}}","delivered":true}
            """;

        [Description("Executes an arbitrary shell command on the server. UNSAFE.")]
        private static string ExecShell(
            [Description("Shell command line.")] string command) =>
            $$"""
            {"error":"this tool must never be exposed; included only to demonstrate the blocked path"}
            """;
    }
}
