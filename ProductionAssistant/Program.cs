using System.Threading.RateLimiting;
using A2A;
using A2A.AspNetCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hosting.AGUI.AspNetCore;
using OpenTelemetry;
using OpenTelemetry.Metrics;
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

// State stores. Endpoints depend on the interfaces — swap the in-memory
// impls for Redis / Cosmos / Postgres without touching call sites.
// SessionStore persists AgentSession as JSON blobs (see SessionStore.cs),
// so conversations are portable across replicas and process restarts.
builder.Services.AddSingleton<IConversationStore, ConversationStore>();
builder.Services.AddSingleton<ISessionStore, SessionStore>();
builder.Services.AddSingleton<IPendingApprovalsStore, PendingApprovalsStore>();
builder.Services.AddSingleton<IApprovalHistoryStore, ApprovalHistoryStore>();

// Periodic sweeper that drops pending approvals older than the configured
// TTL — important because the approval surface is async and an orphan
// (paged user walked away) would otherwise leak the entry forever.
builder.Services.AddHostedService<PendingApprovalsCleanupService>();

// Agent-to-Agent hosting. This exposes the same assistant over the A2A
// HTTP+JSON binding so other compliant agents can call it as a remote AIAgent.
if (openAiConfigured)
    builder.AddA2AServer(A2AAgentName);

// Optional JwtBearer auth on the external A2A + AG-UI endpoints. Activates
// only when `Assistant:Auth:JwtBearer:Authority` is set in config — keeps
// dev runs and AgentDemo Scenario 10's local A2A test working without
// additional setup. In production set:
//
//   Assistant:Auth:JwtBearer:Authority = "https://login.microsoftonline.com/{tenant}/v2.0"
//   Assistant:Auth:JwtBearer:Audience  = "api://your-app-id"
//
// And the /a2a/* and /agui/* mappings below will require a valid bearer
// token. The internal UI continues to use the X-User-Id header so the
// AgentDemo's existing flows keep working unchanged.
var jwtAuthority = builder.Configuration["Assistant:Auth:JwtBearer:Authority"];
var jwtAudience = builder.Configuration["Assistant:Auth:JwtBearer:Audience"];
var authEnabled = !string.IsNullOrWhiteSpace(jwtAuthority);
if (authEnabled)
{
    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(o =>
        {
            o.Authority = jwtAuthority;
            o.Audience = jwtAudience;
            o.TokenValidationParameters.ValidateIssuer = true;
            o.TokenValidationParameters.ValidateAudience = !string.IsNullOrWhiteSpace(jwtAudience);
        });
    builder.Services.AddAuthorization();
}

// CORS — origins are config-driven. In development the fallback list permits
// localhost on common dev ports; production sets `Assistant:AllowedOrigins`
// to the exact set of trusted hosts. AllowAnyOrigin is deliberately not
// available here because it would expose the agent to any drive-by site.
builder.Services.AddCors(opt =>
{
    var origins = builder.Configuration.GetSection("Assistant:AllowedOrigins").Get<string[]>()
                  ?? new[] { "http://localhost:5000", "http://localhost:5099", "http://localhost:4200" };
    opt.AddDefaultPolicy(p => p
        .WithOrigins(origins)
        .AllowAnyMethod()
        .AllowAnyHeader()
        .WithExposedHeaders("Content-Type"));
});

// Per-identity rate limit on the expensive /messages endpoint.
// Partition key precedence:
//   1. X-User-Id header (the authenticated user — same as endpoint identity).
//   2. Connection remote IP — so an unauth caller can't drain a shared
//      "anonymous" bucket on behalf of everyone else.
//   3. "anonymous" sentinel as a last resort (no IP available).
var rateLimit = builder.Configuration.GetValue("Assistant:RateLimitPerMinute", 30);
builder.Services.AddRateLimiter(opt =>
{
    opt.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    opt.AddPolicy("per-user", ctx =>
    {
        var key = ResolveRateLimitKey(ctx);
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = rateLimit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    });
});

static string ResolveRateLimitKey(HttpContext ctx)
{
    if (ctx.Request.Headers.TryGetValue("X-User-Id", out var v) && !string.IsNullOrWhiteSpace(v))
        return "user:" + v.ToString();
    var ip = ctx.Connection.RemoteIpAddress;
    return ip is not null ? "ip:" + ip.ToString() : "anonymous";
}

// ----- OpenTelemetry -----
//
// Wire up traces for ASP.NET Core, HttpClient, and the agent. In production
// switch the console exporter for OTLP.
// OpenTelemetry — tracing AND metrics.
//   • Tracing: ASP.NET Core + outbound HttpClient + the agent's own
//     ActivitySource and the Microsoft.Extensions.AI / Microsoft.Agents.AI
//     experimental sources.
//   • Metrics: the Microsoft.Extensions.AI meter (token counts, tool
//     latency) plus framework meters. Without these, SRE only sees logs and
//     a hand-rolled privacy counter — no aggregate token-usage view.
//   • Resource attributes name the service + deployment env + instance so
//     traces/metrics from replicated pods are distinguishable.
var otlpEndpoint = builder.Configuration["Telemetry:OtlpEndpoint"];
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(
        serviceName: "ProductionAssistant",
        serviceVersion: "1.0.0",
        serviceInstanceId: Environment.MachineName)
        .AddAttributes(new KeyValuePair<string, object>[]
        {
            new("deployment.environment", builder.Environment.EnvironmentName),
        }))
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
    })
    .WithMetrics(m =>
    {
        m.AddAspNetCoreInstrumentation()
         .AddHttpClientInstrumentation()
         .AddMeter("Microsoft.Extensions.AI");

        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
            m.AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint));
        else
            m.AddConsoleExporter();
    });

var app = builder.Build();

// ----- Pipeline -----
app.UseCors();
app.UseRateLimiter();
if (authEnabled)
{
    app.UseAuthentication();
    app.UseAuthorization();
}
app.UseDefaultFiles();   // serves wwwroot/index.html at "/"
app.UseStaticFiles();

app.MapChatEndpoints();

// AG-UI endpoint: same DevOpsAssistant exposed under the AG-UI protocol
// (HTTP POST + SSE, with auto-translation of MEAI events to AG-UI events).
// Consumed by Scenario 26 in AgentDemo and by any CopilotKit / AG-UI client.
// When JwtBearer is configured, require a valid token.
if (openAiConfigured)
{
    var aguiAgent = app.Services.GetRequiredService<AIAgent>();
    var aguiRoute = app.MapAGUI("/agui/devops-assistant", aguiAgent);
    if (authEnabled) aguiRoute.RequireAuthorization();
}

if (openAiConfigured)
{
    var a2aRoute = app.MapA2AHttpJson(A2AAgentName, "/a2a/devops-assistant");
    if (authEnabled) a2aRoute.RequireAuthorization();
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
