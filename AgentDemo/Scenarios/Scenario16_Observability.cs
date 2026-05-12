using System.ComponentModel;
using System.Diagnostics;
using AgentDemo.Support;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace AgentDemo.Scenarios;

// Scenario 16 — Observability via OpenTelemetry.
//
// WHAT GETS EMITTED
//   Microsoft Agent Framework + Microsoft.Extensions.AI follow the
//   OpenTelemetry GenAI Semantic Conventions. You get spans like:
//     invoke_agent (Microsoft.Agents.AI source)
//       └─ chat (Microsoft.Extensions.AI source)
//             └─ execute_tool (per function call)
//   Each span carries attributes for model name, token counts, finish
//   reason, tool call args, etc. With sensitive-data enabled, you also
//   get prompts and responses on the spans.
//
// WHY YOU WANT THIS
//   • Debug: see which tool the model picked and what it returned.
//   • Performance: span timings show whether latency is the LLM or your tools.
//   • Cost: token-count attributes feed your cost dashboard.
//   • Audit: a trace per session is a defensible record of "what the agent did".
//
// SENSITIVE DATA
//   EnableSensitiveData = true puts prompts/responses on spans. Useful in
//   dev, dangerous in prod (logs may end up in low-trust systems). Gate it on
//   environment.
//
// THIS DEMO
//   We export to the console for visibility. In production, swap the console
//   exporter for OtlpExporter pointing at Azure Monitor, Aspire Dashboard,
//   Jaeger, Tempo, etc.
public sealed class Scenario16_Observability : IScenario
{
    public string Number => "16";
    public string Title => "Observability: OpenTelemetry traces and metrics";
    public string OneLiner => "UseOpenTelemetry on the agent + chat-client builders.";

    // Use a custom source name so we can selectively listen to it.
    private const string SourceName = "AgentDemo.Scenario07";

    public async Task RunAsync(AppConfig config, CancellationToken ct)
    {
        Ui.Header(Number, Title);

        // 1) Configure the OpenTelemetry pipeline.
        //    AddSource() must match the source names we pass to UseOpenTelemetry.
        //    The console exporter prints spans inline; swap for OTLP in production.
        var resourceBuilder = ResourceBuilder.CreateDefault()
            .AddService(serviceName: "AgentDemo", serviceVersion: "1.0.0");

        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(resourceBuilder)
            .AddSource(SourceName)
            .AddSource("Microsoft.Extensions.AI")        // chat-client spans
            .AddSource("Experimental.Microsoft.Agents.AI") // default agent source
            .AddConsoleExporter()
            // For Aspire/Jaeger/OTel Collector, uncomment:
            // .AddOtlpExporter(o => o.Endpoint = new Uri(config.OtlpEndpoint))
            .Build();

        var chatClient = config.CreateChatClient();

        // 2) Build the agent and decorate BOTH layers with OpenTelemetry.
        //    Chat-client layer captures LLM calls; agent layer captures the
        //    higher-level invoke_agent + execute_tool spans.
        //    To avoid duplicate data when EnableSensitiveData is on, you'd
        //    typically only instrument one layer in production.
        AIAgent agent = chatClient.AsAIAgent(
                name: "ObservedBot",
                instructions: "You are concise. Use tools when relevant.",
                tools: new List<AITool> { AIFunctionFactory.Create(GetWeather) },
                clientFactory: cc => cc.AsBuilder()
                    .UseOpenTelemetry(sourceName: SourceName,
                        configure: c => c.EnableSensitiveData = config.EnableSensitiveData)
                    .Build())
            .AsBuilder()
            .UseOpenTelemetry(
                sourceName: SourceName,
                configure: c => c.EnableSensitiveData = config.EnableSensitiveData)
            .Build();

        // 3) Demonstrate a session. Each turn becomes its own trace; wrap
        //    them in an outer activity so the example shows one trace tree.
        var session = await agent.CreateSessionAsync(ct);

        using var activitySource = new ActivitySource(SourceName);
        using (var outer = activitySource.StartActivity("scenario07.session", ActivityKind.Internal))
        {
            outer?.SetTag("demo.scenario", "07");

            Ui.User("What's the weather like in Berlin?");
            var r1 = await agent.RunAsync("What's the weather like in Berlin?", session, cancellationToken: ct);
            Ui.AgentPrefix("ObservedBot"); Console.WriteLine(r1.Text);

            Ui.User("And in Lisbon? Use the tool.");
            var r2 = await agent.RunAsync("And in Lisbon? Use the tool.", session, cancellationToken: ct);
            Ui.AgentPrefix("ObservedBot"); Console.WriteLine(r2.Text);
        }

        // Force the pipeline to flush before we exit (console exporter is async).
        tracerProvider.ForceFlush();

        Ui.Section("Takeaways");
        Console.WriteLine("  • Two layers of instrumentation: chat-client AND agent. Pick one to avoid duplication.");
        Console.WriteLine("  • Add OTLP exporter for Aspire Dashboard / Azure Monitor / Jaeger / Grafana.");
        Console.WriteLine("  • EnableSensitiveData: dev only — it puts prompts & responses on spans.");
        Console.WriteLine("  • Wrap multi-turn flows in an outer activity to get a single trace tree.");
        Console.WriteLine("  • Microsoft Agent 365 / Foundry expect spans matching the GenAI semantic");
        Console.WriteLine("    conventions — you get those for free by using UseOpenTelemetry as shown.");
        Console.WriteLine();
        Console.WriteLine("  Also seen in: SC 07 (Responses API — server-managed state to correlate with),");
        Console.WriteLine("                SC 23 (Annex IV high-risk run log — same trace id, audit shape).");
    }

    [Description("Returns weather for a city.")]
    private static string GetWeather(string city) =>
        $"{{\"city\":\"{city}\",\"tempC\":12,\"conditions\":\"breezy\"}}";
}
