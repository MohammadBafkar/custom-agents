using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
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
builder.Services.AddSingleton<ITenantContextResolver, HeaderTenantContextResolver>();
builder.Services.AddSingleton<OneOSToolBodies>();
builder.Services.AddSingleton<OneOSAgentRegistry>();
builder.Services.AddSingleton<OneOSIntentClassifier>();
builder.Services.AddSingleton<OneOSOrchestrator>();
builder.Services.AddSingleton<IConversationStore, OneOSConversationStore>();
builder.Services.AddSingleton<IApprovalStore, OneOSApprovalStore>();
builder.Services.AddSingleton<ISessionStore, OneOSSessionStore>();

builder.Services
    .AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource(OneOSTelemetry.SourceName)
        .AddAspNetCoreInstrumentation()
        // Console exporter so a reader sees spans in the dev terminal.
        // Production deployments swap this for OTLP → Azure Monitor / Grafana.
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

// Auth wiring (sketch for production). In dev we trust X-User-* headers via
// HeaderTenantContextResolver. For Azure germanywestcentral with Entra ID,
// add Microsoft.AspNetCore.Authentication.JwtBearer and:
//
//   builder.Services
//       .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
//       .AddJwtBearer(o =>
//       {
//           o.Authority = builder.Configuration["Assistant:Entra:Authority"];
//           o.Audience  = builder.Configuration["Assistant:Entra:Audience"];
//           o.TokenValidationParameters.ValidateIssuer = true;
//       });
//   builder.Services.AddAuthorization();
//   // Then replace HeaderTenantContextResolver with one that reads claims.
//   app.UseAuthentication();
//   app.UseAuthorization();

var rateLimit = builder.Configuration.GetValue("Assistant:RateLimitPerMinute", 60);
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

var app = builder.Build();

app.UseCors();
app.UseRateLimiter();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapOneOSEndpoints();

app.Run();

public partial class Program;
