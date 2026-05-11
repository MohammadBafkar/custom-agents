using System.Threading.RateLimiting;
using A2A;
using A2A.AspNetCore;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hosting.AGUI.AspNetCore;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using ProductionAssistant.Agent;
using ProductionAssistant.Endpoints;

var builder = WebApplication.CreateBuilder(args);
const string A2AAgentName = "devops-assistant";

// ----- Configuration -----
builder.Configuration
    .AddJsonFile("appsettings.json", optional: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true)
    .AddUserSecrets<Program>(optional: true)
    .AddEnvironmentVariables();

var openAiConfigured = !string.IsNullOrWhiteSpace(
    Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? builder.Configuration["OpenAI:ApiKey"]);

// ----- Services -----

// Agent factory + the AIAgent itself as a singleton.
// The agent is stateless across sessions (sessions hold the per-conversation
// state), so it's safe to share.
builder.Services.AddSingleton<DevOpsAssistantFactory>();
builder.Services.AddSingleton<AIAgent>(sp => sp.GetRequiredService<DevOpsAssistantFactory>().Create());
if (openAiConfigured)
    builder.Services.AddKeyedSingleton<AIAgent>(A2AAgentName, (sp, _) => sp.GetRequiredService<AIAgent>());

// State stores. In production swap for Redis / Cosmos / Postgres.
builder.Services.AddSingleton<ConversationStore>();
builder.Services.AddSingleton<PendingApprovalsStore>();
builder.Services.AddSingleton<ApprovalHistoryStore>();

// Agent-to-Agent hosting. This exposes the same assistant over the A2A
// HTTP+JSON binding so other compliant agents can call it as a remote AIAgent.
if (openAiConfigured)
    builder.AddA2AServer(A2AAgentName);

// CORS — open for local development. Tighten in production.
builder.Services.AddCors(opt =>
{
    opt.AddDefaultPolicy(p => p
        .AllowAnyOrigin()
        .AllowAnyMethod()
        .AllowAnyHeader()
        .WithExposedHeaders("Content-Type"));
});

// Per-user rate limit (per X-User-Id header). The limit guards the
// expensive /messages endpoint specifically.
var rateLimit = builder.Configuration.GetValue("Assistant:RateLimitPerMinute", 30);
builder.Services.AddRateLimiter(opt =>
{
    opt.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    opt.AddPolicy("per-user", ctx =>
    {
        var key = ctx.Request.Headers.TryGetValue("X-User-Id", out var v) && !string.IsNullOrWhiteSpace(v)
            ? v.ToString()
            : "anonymous";
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = rateLimit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    });
});

// ----- OpenTelemetry -----
//
// Wire up traces for ASP.NET Core, HttpClient, and the agent. In production
// switch the console exporter for OTLP.
var otlpEndpoint = builder.Configuration["Telemetry:OtlpEndpoint"];
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(serviceName: "ProductionAssistant", serviceVersion: "1.0.0"))
    .WithTracing(t =>
    {
        t.AddAspNetCoreInstrumentation()
         .AddHttpClientInstrumentation()
         .AddSource(DevOpsAssistantFactory.OtelSourceName)
         .AddSource("Microsoft.Extensions.AI")
         .AddSource("Experimental.Microsoft.Agents.AI");

        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
            t.AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint));
        else
            t.AddConsoleExporter();
    });

var app = builder.Build();

// ----- Pipeline -----
app.UseCors();
app.UseRateLimiter();
app.UseDefaultFiles();   // serves wwwroot/index.html at "/"
app.UseStaticFiles();

app.MapChatEndpoints();

// AG-UI endpoint: same DevOpsAssistant exposed under the AG-UI protocol
// (HTTP POST + SSE, with auto-translation of MEAI events to AG-UI events).
// Consumed by Scenario 26 in AgentDemo and by any CopilotKit / AG-UI client.
if (openAiConfigured)
{
    var aguiAgent = app.Services.GetRequiredService<AIAgent>();
    app.MapAGUI("/agui/devops-assistant", aguiAgent);
}

if (openAiConfigured)
{
    app.MapA2AHttpJson(A2AAgentName, "/a2a/devops-assistant");
    app.MapWellKnownAgentCard(new AgentCard
    {
        Name = "DevOpsAssistant",
        Description = "Internal DevOps assistant with runbook grounding, safe tools, approvals, and streaming responses.",
        Version = "1.0.0",
        DefaultInputModes = ["text"],
        DefaultOutputModes = ["text"],
        SupportedInterfaces =
    [
        new AgentInterface
        {
            Url = (builder.Configuration["Assistant:PublicBaseUrl"] ?? "http://localhost:5000") + "/a2a/devops-assistant",
            ProtocolBinding = ProtocolBindingNames.HttpJson,
            ProtocolVersion = "1.0",
        },
    ],
    });
}

app.Run();

// Make Program type accessible for tests / configuration binding.
public partial class Program;
