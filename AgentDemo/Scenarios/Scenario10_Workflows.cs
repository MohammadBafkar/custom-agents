using System.ComponentModel;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using OpenAI.Chat;

namespace AgentDemo.Scenarios;

// Scenario 10 — Workflows: explicit multi-agent orchestration.
//
// AGENT vs WORKFLOW — the decision rule
//   • Use an AGENT when the path is dynamic and the LLM should plan.
//   • Use a WORKFLOW when the path is known and you want type-safe,
//     deterministic, observable, checkpoint-able orchestration.
//
// THIS SCENARIO covers three patterns, from simplest to most flexible.
//   Part 1 — SEQUENTIAL: writer → editor → publisher, prebuilt one-liner.
//   Part 2 — CONCURRENT: three reviewers in parallel, aggregated by the framework.
//   Part 3 — CUSTOM GRAPH: WorkflowBuilder with a typed router + conditional edges.
//
// PRODUCTION notes
//   • Workflows support checkpointing (CheckpointManager). Long-running
//     or HITL workflows must checkpoint to survive process restarts.
//   • Edges carry conditions: AddEdge<T>(src, dst, predicate). Use this
//     instead of stuffing if/else into your executors — keeps the graph readable
//     and the routing inspectable.
//   • Fan-in: AddFanInBarrierEdge collects messages from N sources into one.
public sealed class Scenario10_Workflows : IScenario
{
    public string Number => "10";
    public string Title => "Workflows: sequential, concurrent, custom graphs";
    public string OneLiner => "AgentWorkflowBuilder + WorkflowBuilder with typed executors.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var chatClient = config.CreateChatClient();

        AIAgent Writer = chatClient.AsAIAgent(
            name: "Writer",
            instructions:
                "Write a single tight paragraph (60-90 words) on the user's topic. " +
                "Aim at a technical audience. No preamble.");
        AIAgent Editor = chatClient.AsAIAgent(
            name: "Editor",
            instructions:
                "Edit the previous draft for clarity, voice and concision. " +
                "Return ONLY the revised paragraph, no commentary.");
        AIAgent Publisher = chatClient.AsAIAgent(
            name: "Publisher",
            instructions:
                "Prepend a 5-7 word headline as a Markdown H2. Keep the paragraph below unchanged.");

        // --- Part 1: Sequential ---
        Ui.Section("Part 1: Sequential pipeline (Writer → Editor → Publisher)");

        var seq = AgentWorkflowBuilder.BuildSequential(new[] { Writer, Editor, Publisher });
        await RunAndStreamEvents(seq, "Topic: why structured logging beats string interpolation in production", ct);

        // --- Part 2: Concurrent (multi-reviewer voting) ---
        Ui.Section("Part 2: Concurrent reviewers (parallel)");
        Ui.Note("Three reviewers score the same draft in parallel. Aggregation is automatic.");

        AIAgent Reviewer(string role, string bias) => chatClient.AsAIAgent(
            name: $"Reviewer_{role}",
            instructions:
                $"You review technical writing through a {bias} lens. " +
                "Reply with ONE sentence: a thumbs-up/down and the single most important reason.");

        var draft =
            "Structured logging emits key-value pairs that downstream tools can index, " +
            "filter and aggregate, whereas string-interpolated logs degrade to free text that " +
            "must be parsed back into structure (often poorly).";

        var concurrent = AgentWorkflowBuilder.BuildConcurrent(new[]
        {
            Reviewer("Clarity",     "clarity-and-readability"),
            Reviewer("Accuracy",    "technical-accuracy"),
            Reviewer("Brevity",     "concision"),
        });
        await RunAndStreamEvents(concurrent, draft, ct);

        // --- Part 3: Custom graph with a typed router and conditional edges ---
        Ui.Section("Part 3: Custom WorkflowBuilder with conditional routing");
        Ui.Note("Two specialist agents; a router picks one. Pure-code routing, no LLM in the router.");

        var billingAgent = chatClient.AsAIAgent(
            name: "Billing",
            instructions: "You handle billing/invoice questions only. Answer in 1-2 sentences.",
            tools: new List<AITool> { AIFunctionFactory.Create(LookupInvoice) });

        var techAgent = chatClient.AsAIAgent(
            name: "TechSupport",
            instructions: "You handle technical questions only. Answer in 1-2 sentences.");

        // A Workflow instance is single-use in MAF v1.5 — each `InProcessExecution.Run*`
        // call takes ownership of the graph for the duration of the run, so reusing
        // the same instance across two calls throws "already owned by another runner".
        // Build a fresh workflow per call via a local factory.
        Workflow BuildRouterWorkflow()
        {
            var router = new RouterExecutor();
            return new WorkflowBuilder(router)
                .AddEdge<Routed>(router, billingAgent, r => r?.Kind == RouteKind.Billing)
                .AddEdge<Routed>(router, techAgent,    r => r?.Kind == RouteKind.Tech)
                .Build();
        }

        await RunAndStreamEvents(BuildRouterWorkflow(), "My invoice INV-9001 looks wrong, was I double-charged?", ct);
        await RunAndStreamEvents(BuildRouterWorkflow(), "The webhook keeps returning 502 — any ideas?", ct);

        Ui.Section("Takeaways");
        Console.WriteLine("  • Prebuilt helpers (BuildSequential/BuildConcurrent) cover 80% of needs.");
        Console.WriteLine("  • Drop to WorkflowBuilder when you need typed routing, fan-out/fan-in, or non-agent nodes.");
        Console.WriteLine("  • Routers should be pure code when the decision is deterministic — saves a model call.");
        Console.WriteLine("  • Add a CheckpointManager for long-running or HITL workflows.");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 11 (dynamic teams — let the orchestrator pick the topology),");
        Console.WriteLine("                SC 25 (declarative workflows — same shape, authored as YAML),");
        Console.WriteLine("                SC 13 (RequestInfoEvent + ToolApprovalRequestContent in workflows).");
    }

    private static async Task RunAndStreamEvents(Workflow workflow, string input, CancellationToken ct)
    {
        Ui.User(input);
        var run = await InProcessExecution.RunStreamingAsync(workflow, input, cancellationToken: ct);
        await foreach (var evt in run.WatchStreamAsync(ct))
        {
            switch (evt)
            {
                case AgentResponseEvent r when r.Response is not null:
                    Ui.AgentPrefix(r.ExecutorId ?? "agent");
                    Console.WriteLine(r.Response.Text);
                    break;
                case WorkflowOutputEvent o when o.GetType() == typeof(WorkflowOutputEvent):
                    Ui.AgentPrefix("output");
                    Console.WriteLine(o.Data);
                    break;
            }
        }
    }

    // ------- Custom typed executor (the router) -------
    //
    // To make a typed executor:
    //   • Derive from Executor<TInput, TOutput>.
    //   • Pass a unique id to the base ctor.
    //   • Override HandleAsync.

    private enum RouteKind { Billing, Tech }
    private sealed record Routed(string Question, RouteKind Kind);

    private sealed class RouterExecutor : Executor<string, Routed>
    {
        public RouterExecutor() : base("router") { }

        public override ValueTask<Routed> HandleAsync(
            string message, IWorkflowContext context, CancellationToken cancellationToken = default)
        {
            // Simple keyword routing. In production this could be a regex, a
            // rules table, or even a tiny model — but pure code is auditable.
            var lower = message.ToLowerInvariant();
            var kind = lower.Contains("invoice") || lower.Contains("billing") || lower.Contains("charge")
                ? RouteKind.Billing
                : RouteKind.Tech;
            return new ValueTask<Routed>(new Routed(message, kind));
        }
    }

    [Description("Looks up an invoice by id.")]
    private static string LookupInvoice(string invoiceId) =>
        $"{{\"id\":\"{invoiceId}\",\"status\":\"paid\",\"totalEur\":1234.56}}";
}
