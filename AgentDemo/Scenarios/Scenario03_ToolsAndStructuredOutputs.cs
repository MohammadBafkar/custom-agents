using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Chat;

namespace AgentDemo.Scenarios;

// Scenario 03 — Function tools, agent-as-tool, and structured outputs.
//
// WHAT this shows
//   • Wrapping a plain C# method as a tool via AIFunctionFactory.Create()
//   • Letting the model decide when to call which tool (auto function-calling)
//   • Composing agents: turning one agent into a tool used by another
//   • Forcing strict structured output with RunAsync<T> (JSON Schema enforced)
//
// WHEN to use what
//   • Function tools: anything that needs to read/write the outside world
//     (databases, APIs, filesystem). Keep each tool *scoped* — one verb, one
//     resource. "RunArbitrarySql" is a security smell; "GetTicketById" is fine.
//   • Agent-as-tool: when a sub-task wants its own system prompt, its own tools,
//     or its own model. Cheaper than spinning up a full workflow for simple cases.
//   • Structured outputs: API responses, downstream parsing, evals. If the next
//     step in your pipeline is `JsonSerializer.Deserialize<T>`, use RunAsync<T>.
//
// COMMON pitfalls
//   • Don't dump every tool you own onto every agent. More tools = more tokens =
//     worse selection. Curate per-agent.
//   • Tool descriptions are part of the prompt. "Does stuff with data" wastes
//     tokens and confuses the model. Write them as if for a careful intern.
//   • For RunAsync<T>, T must serialize as a JSON *object*. A bare List<T>
//     won't work — wrap it in a class.
public sealed class Scenario03_ToolsAndStructuredOutputs : IScenario
{
    public string Number => "03";
    public string Title => "Function tools, agent-as-tool, structured outputs";
    public string OneLiner => "AIFunctionFactory, AsAIFunction, RunAsync<T> with JSON Schema.";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        var chatClient = config.CreateChatClient();

        // --- Part 1: Plain function tools ---
        Ui.Section("Part 1: Function tools");
        Ui.Note("Tools are described by [Description] attributes — those become the model's prompt.");

        var weatherAgent = chatClient.AsAIAgent(
            name: "WeatherBot",
            instructions:
                "You are a weather assistant. Use the provided tools to answer. " +
                "If the user asks something outside weather, politely decline.",
            tools: new List<AITool>
            {
                AIFunctionFactory.Create(GetWeather),
                AIFunctionFactory.Create(GetForecast),
            });

        Ui.User("Is it warmer today in Amsterdam or Berlin? Use the tools, don't guess.");
        var resp = await weatherAgent.RunAsync(
            "Is it warmer today in Amsterdam or Berlin? Use the tools, don't guess.",
            cancellationToken: ct);
        Ui.AgentPrefix("WeatherBot");
        Console.WriteLine(resp.Text);

        // --- Part 2: Agent-as-tool composition ---
        Ui.Section("Part 2: Agent-as-tool (composition)");
        Ui.Note("Turn a specialist agent into a tool other agents can call via .AsAIFunction().");

        // A specialist: small, focused, has its own instructions + tools.
        var billingSpecialist = chatClient.AsAIAgent(
            name: "BillingSpecialist",
            instructions:
                "You answer questions about invoices only. Use your tools. " +
                "Do not answer anything not invoice-related.",
            tools: new List<AITool> { AIFunctionFactory.Create(LookupInvoice) });

        // A coordinator that *uses* the specialist as a tool.
        var coordinator = chatClient.AsAIAgent(
            name: "SupportCoordinator",
            instructions:
                "You triage customer support questions. " +
                "For billing/invoice questions, call the BillingSpecialist tool. " +
                "For anything else, answer briefly yourself.",
            tools: new List<AITool> { billingSpecialist.AsAIFunction() });

        Ui.User("Hi! Can you tell me the status of invoice INV-4711?");
        resp = await coordinator.RunAsync(
            "Hi! Can you tell me the status of invoice INV-4711?",
            cancellationToken: ct);
        Ui.AgentPrefix("SupportCoordinator");
        Console.WriteLine(resp.Text);

        // --- Part 3: Strict structured outputs ---
        Ui.Section("Part 3: Structured outputs with RunAsync<T>");
        Ui.Note("The framework derives a JSON Schema from T and the model is forced to obey it.");

        var extractor = chatClient.AsAIAgent(
            name: "TicketExtractor",
            instructions:
                "Extract ticket fields from the user's report. " +
                "If a field is missing, leave it null. Never invent data.");

        const string raw =
            "Hey team — saw an outage on the auth-service in eu-west-1 around 9:42 CET. " +
            "Looks high impact, customers can't log in. I'd say P1.";

        Ui.User(raw);
        AgentResponse<Ticket> structured = await extractor.RunAsync<Ticket>(raw, cancellationToken: ct);

        Ui.AgentPrefix("TicketExtractor");
        Console.WriteLine(JsonSerializer.Serialize(
            structured.Result, new JsonSerializerOptions { WriteIndented = true }));

        Ui.Section("Takeaways");
        Console.WriteLine("  • Function tools: small, well-described, scoped to one verb.");
        Console.WriteLine("  • Agent-as-tool: cheap composition without a full workflow.");
        Console.WriteLine("  • RunAsync<T>: when the next step in your pipeline is deserialize.");
        Console.WriteLine("  • MCP: same pattern as function tools, but tools are discovered");
        Console.WriteLine("    from an MCP server at startup. See ProductionAssistant for an example.");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 13 (approval-gated tools for side-effects),");
        Console.WriteLine("                SC 06 (function-invocation middleware — per-tool policy).");
    }

    // ---- Tool implementations ----
    // Side-effect-free here. In production, inject dependencies via DI; the
    // helper AIFunctionFactory.Create(MethodInfo, Func<AIFunctionArguments, object>, ...)
    // overload lets you bind from a service provider.

    [Description("Returns current weather for a city.")]
    private static string GetWeather(
        [Description("City name, e.g. 'Amsterdam'.")] string city)
    {
        // Fake but deterministic so the demo is reproducible.
        var seed = city.Sum(c => (int)c);
        var tempC = 5 + (seed % 20);
        return $"{{\"city\":\"{city}\",\"tempC\":{tempC},\"conditions\":\"partly cloudy\"}}";
    }

    [Description("Returns a 3-day high-temperature forecast for a city.")]
    private static string GetForecast(
        [Description("City name.")] string city)
    {
        var seed = city.Sum(c => (int)c);
        return $"{{\"city\":\"{city}\",\"forecastC\":[{5 + seed % 20},{6 + seed % 20},{4 + seed % 20}]}}";
    }

    [Description("Looks up an invoice by its ID and returns status + total.")]
    private static string LookupInvoice(
        [Description("Invoice id, e.g. 'INV-4711'.")] string invoiceId)
    {
        return $"{{\"id\":\"{invoiceId}\",\"status\":\"paid\",\"totalEur\":1234.56,\"customer\":\"Acme GmbH\"}}";
    }

    // ---- Structured output DTO ----
    public sealed class Ticket
    {
        [Description("Short title summarizing the issue.")]
        public string? Title { get; set; }

        [Description("Affected service or component name.")]
        public string? Service { get; set; }

        [Description("Region the issue is observed in, if any.")]
        public string? Region { get; set; }

        [Description("Severity. One of: P1, P2, P3, P4.")]
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public Severity? Severity { get; set; }

        [Description("Plain-English impact description, one sentence.")]
        public string? Impact { get; set; }
    }

    public enum Severity { P1, P2, P3, P4 }
}
