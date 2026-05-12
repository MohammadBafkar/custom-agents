using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using OneOSAssistant.Agent.Intent;
using OneOSAssistant.Agent.Knowledge;
using OneOSAssistant.Agent.Modules;
using OneOSAssistant.Agent.Observability;
using OneOSAssistant.Agent.Orchestration;
using OneOSAssistant.Agent.Policy;
using OneOSAssistant.Agent.Security;
using OneOSAssistant.Agent.State;
using OneOSAssistant.Agent.Tools;
using OneOSAssistant.Endpoints;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration
    .AddJsonFile("appsettings.json", optional: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true)
    .AddEnvironmentVariables();

builder.Services.AddSingleton<OneOSModuleCatalog>();
builder.Services.AddSingleton<OneOSPolicyCatalog>();
builder.Services.AddSingleton<SupportKnowledgeCatalog>();
builder.Services.AddSingleton<PiiVault>();
builder.Services.AddSingleton<IPiiDetector, RegexPiiDetector>();
// ITenantContextResolver is registered later — its concrete impl depends on
// whether JwtBearer auth is configured (claims-based resolver when it is,
// header-based for dev / AgentDemo cross-call scenarios).
builder.Services.AddSingleton<OneOSToolBodies>();
builder.Services.AddSingleton<OneOSAgentRegistry>();
builder.Services.AddSingleton<OneOSIntentClassifier>();
builder.Services.AddSingleton<OneOSOrchestrator>();
builder.Services.AddSingleton<IConversationStore, OneOSConversationStore>();
builder.Services.AddSingleton<IApprovalStore, OneOSApprovalStore>();
builder.Services.AddSingleton<ISessionStore, OneOSSessionStore>();

// Periodic sweeper that drops pending approvals older than the configured
// TTL. Production storage backends use server-side TTL instead.
builder.Services.AddHostedService<PendingApprovalsCleanupService>();

// OpenTelemetry.
//   • Tracing: AspNetCore + outbound HttpClient + the orchestrator's own
//     ActivitySource. Once Freshdesk/module HTTP calls are wired in, they're
//     traced automatically.
//   • Metrics: emits the Microsoft.Extensions.AI meter (token usage,
//     tool latency) plus AspNetCore/HttpClient meters so SRE has signals
//     beyond logs.
//   • Resource attributes name the service + environment + instance so a
//     replicated deployment shows up correctly in the backend.
//
// Console exporter is convenient for dev. In production switch to OTLP
// (`Telemetry:OtlpEndpoint` config) → Azure Monitor / Grafana.
builder.Services
    .AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(
        serviceName: "OneOSAssistant",
        serviceVersion: "1.0.0",
        serviceInstanceId: Environment.MachineName)
        .AddAttributes(new KeyValuePair<string, object>[]
        {
            new("deployment.environment", builder.Environment.EnvironmentName),
        }))
    .WithTracing(tracing => tracing
        .AddSource(OneOSTelemetry.SourceName)
        .AddSource("Microsoft.Extensions.AI")
        .AddSource("Experimental.Microsoft.Agents.AI")
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddConsoleExporter())
    .WithMetrics(metrics => metrics
        .AddMeter("Microsoft.Extensions.AI")
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddConsoleExporter());
builder.Services.ConfigureHttpJsonOptions(opt =>
{
    opt.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    opt.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
});

// CORS. The Angular host typically runs on a different origin during
// development (ng serve → http://localhost:4200) and as a separate origin in
// production. The allowed origins are config-driven so prod can pin them
// without code changes. Authorization headers (Entra ID Bearer tokens) must
// be allowed explicitly for credentialed requests.
builder.Services.AddCors(opt =>
{
    var origins = builder.Configuration.GetSection("Assistant:AllowedOrigins").Get<string[]>()
                  ?? new[] { "http://localhost:4200", "http://localhost:5099" };
    opt.AddDefaultPolicy(p => p
        .WithOrigins(origins)
        .AllowAnyHeader()
        .AllowAnyMethod()
        .WithExposedHeaders("X-Trace-Id"));
});

// Auth. Activates ONLY when `Assistant:Auth:JwtBearer:Authority` is set —
// without that config (dev, integration tests, the AgentDemo cross-call
// scenarios), the assistant continues to trust the X-User-* headers that
// HeaderTenantContextResolver reads. Production deployments set:
//
//   Assistant:Auth:JwtBearer:Authority = "https://login.microsoftonline.com/{tenant}/v2.0"
//   Assistant:Auth:JwtBearer:Audience  = "api://your-app-id"
//
// And replace HeaderTenantContextResolver with one that reads tenant/user
// from the validated JWT claims (the resolver interface stays the same).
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
    // When auth is configured, switch to a resolver that reads tenant/user
    // from validated JWT claims. Map the specific claim names via
    // Assistant:Auth:Claims:UserId / :TenantId / :Role for non-Entra IdPs.
    builder.Services.AddSingleton<ITenantContextResolver, JwtClaimsTenantContextResolver>();
}
else
{
    // Dev / AgentDemo Scenario 10 cross-call: trust X-User-* headers.
    builder.Services.AddSingleton<ITenantContextResolver, HeaderTenantContextResolver>();
}

// Per-identity rate limit on chat/approval endpoints.
// Partition key precedence:
//   1. X-User-Id header (authenticated user — Entra ID claim in production).
//   2. Connection remote IP — so unauthenticated traffic cannot drain a
//      shared "anonymous" bucket on behalf of everyone else.
//   3. "anonymous" sentinel only when no IP is available.
var rateLimit = builder.Configuration.GetValue("Assistant:RateLimitPerMinute", 60);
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

var app = builder.Build();

app.UseCors();
app.UseRateLimiter();
if (authEnabled)
{
    app.UseAuthentication();
    app.UseAuthorization();
}
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapOneOSEndpoints();

app.Run();

public partial class Program;
