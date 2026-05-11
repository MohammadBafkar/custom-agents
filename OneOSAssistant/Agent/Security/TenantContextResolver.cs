namespace OneOSAssistant.Agent.Security;

// Single source of truth for "who is calling, in which tenant, with which role".
//
// Dev impl: reads the X-User-Id / X-Tenant-Id / X-User-Role headers. The
// Angular shell sets them based on the signed-in user; deterministic for
// demos and tests.
//
// Production replacement on Azure germanywestcentral:
//   • Replace this resolver with one that reads claims from the Entra ID
//     JWT carried in Authorization: Bearer <token>. Wire JwtBearer in
//     Program.cs and require [Authorize] on every endpoint group.
//   • UserId  ←  "oid" (object id) claim
//   • TenantId ←  "tid" (tenant id) claim, OR a custom claim that maps to
//                 your application's tenant key (German rental subsidiary).
//   • Role    ←  "roles" claim or appRole assignment in the Entra ID app.
//
// Endpoints inject ITenantContextResolver instead of reading headers directly,
// so the switch from header-based to JWT-based auth is one file change.
public interface ITenantContextResolver
{
    TenantContext Resolve(HttpContext ctx);
}

public sealed record TenantContext(string UserId, string TenantId, string Role);

public sealed class HeaderTenantContextResolver(IConfiguration config) : ITenantContextResolver
{
    public TenantContext Resolve(HttpContext ctx)
    {
        var userId = Header(ctx, "X-User-Id") ?? "maria.ops";
        var tenantId = Header(ctx, "X-Tenant-Id") ?? config["Assistant:DefaultTenant"] ?? "demo-rental-de";
        var role = Header(ctx, "X-User-Role") ?? "operations";
        return new TenantContext(userId, tenantId, role);
    }

    private static string? Header(HttpContext ctx, string name) =>
        ctx.Request.Headers.TryGetValue(name, out var v) && v.Count > 0 && !string.IsNullOrWhiteSpace(v[0])
            ? v[0]
            : null;
}
