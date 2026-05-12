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

// Claims-reading resolver, registered when JwtBearer auth is configured
// (Program.cs gates this on `Assistant:Auth:JwtBearer:Authority` being set).
// Reads tenant/user/role from the validated JWT instead of trusting headers.
//
// Claim names are config-driven so you can map to the IdP of your choice:
//   • Entra ID:        oid / tid / roles
//   • Custom OIDC:     sub / a custom tenant claim / role mapping
//
// Override defaults via Assistant:Auth:Claims:UserId, :TenantId, :Role.
public sealed class JwtClaimsTenantContextResolver(IConfiguration config) : ITenantContextResolver
{
    private readonly string _userIdClaim = config["Assistant:Auth:Claims:UserId"] ?? "oid";
    private readonly string _tenantIdClaim = config["Assistant:Auth:Claims:TenantId"] ?? "tid";
    private readonly string _roleClaim = config["Assistant:Auth:Claims:Role"] ?? "roles";
    private readonly string _defaultTenant = config["Assistant:DefaultTenant"] ?? "demo-rental-de";

    public TenantContext Resolve(HttpContext ctx)
    {
        var principal = ctx.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            // Auth middleware should have rejected this before now, but if
            // a route is misconfigured to allow anonymous, fail closed.
            throw new InvalidOperationException(
                "JwtClaimsTenantContextResolver requires an authenticated principal. " +
                "Add .RequireAuthorization() to the route or fall back to HeaderTenantContextResolver.");
        }

        var userId = principal.FindFirst(_userIdClaim)?.Value
                     ?? principal.Identity?.Name
                     ?? throw new InvalidOperationException(
                         $"Missing '{_userIdClaim}' claim — user identity cannot be resolved.");
        var tenantId = principal.FindFirst(_tenantIdClaim)?.Value ?? _defaultTenant;
        var role = principal.FindFirst(_roleClaim)?.Value ?? "operations";
        return new TenantContext(userId, tenantId, role);
    }
}
