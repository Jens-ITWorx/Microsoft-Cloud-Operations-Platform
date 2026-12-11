using System.Security.Claims;
using System.Text.Json;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Mcop.Api;

public static class PlatformAuthenticationDefaults
{
    public const string SmartScheme = "MCOP-SmartSession";
    public const string CookieScheme = "MCOP-PlatformCookie";
    public const string OidcScheme = "MCOP-EntraOIDC";
    public const string SessionIdClaim = "mcop_session_id";
}

public sealed class PlatformSignInService(
    PlatformSetupService setup,
    IConfiguration configuration)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ClaimsPrincipal> CreateLocalPrincipalAsync(
        PlatformUser user,
        string authenticationMethod,
        CancellationToken cancellationToken)
    {
        var session = await setup.CreateSessionAsync(
            user,
            authenticationMethod,
            cancellationToken);
        return CreatePrincipal(user, session.Id, authenticationMethod);
    }

    public async Task CompleteOidcLoginAsync(
        TokenValidatedContext context,
        CancellationToken cancellationToken)
    {
        var source = context.Principal
            ?? throw new InvalidOperationException("OIDC principal ontbreekt.");
        var tenantClaim = RequiredClaim(source, "tid");
        var objectClaim = RequiredClaim(source, "oid");
        var email = source.FindFirstValue("preferred_username")
            ?? source.FindFirstValue(ClaimTypes.Email)
            ?? source.FindFirstValue("email")
            ?? throw new InvalidOperationException("OIDC e-mailclaim ontbreekt.");
        var expectedTenant = configuration["MCOP_PLATFORM_OIDC_TENANT_ID"]?.Trim();
        if (string.IsNullOrWhiteSpace(expectedTenant)
            || !string.Equals(expectedTenant, tenantClaim, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("OIDC-token hoort niet bij de geconfigureerde platformtenant.");
        }

        var user = await setup.ResolveOidcUserAsync(
            tenantClaim,
            objectClaim,
            email,
            cancellationToken);
        var session = await setup.CreateSessionAsync(user, "entra-oidc", cancellationToken);
        context.Principal = CreatePrincipal(user, session.Id, "entra-oidc");
    }

    public static Guid? ReadSessionId(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(PlatformAuthenticationDefaults.SessionIdClaim), out var value)
            ? value
            : null;

    private static ClaimsPrincipal CreatePrincipal(
        PlatformUser user,
        Guid sessionId,
        string authenticationMethod)
    {
        var roles = JsonSerializer.Deserialize<string[]>(user.RolesJson, JsonOptions) ?? [];
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
            new(ClaimTypes.Name, user.DisplayName),
            new(ClaimTypes.Email, user.Email),
            new("mcop_directory_external_id", user.DirectoryExternalId),
            new(PlatformAuthenticationDefaults.SessionIdClaim, sessionId.ToString("D")),
            new("mcop_authentication_method", authenticationMethod)
        };
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        return new ClaimsPrincipal(
            new ClaimsIdentity(
                claims,
                PlatformAuthenticationDefaults.CookieScheme,
                ClaimTypes.Name,
                ClaimTypes.Role));
    }

    private static string RequiredClaim(ClaimsPrincipal principal, string type) =>
        principal.FindFirstValue(type)
        ?? throw new InvalidOperationException($"OIDC claim '{type}' ontbreekt.");
}

public sealed class PlatformCookieEvents(PlatformSetupService setup) : CookieAuthenticationEvents
{
    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var actorIdText = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var sessionId = context.Principal is null
            ? null
            : PlatformSignInService.ReadSessionId(context.Principal);
        var claimedRoles = context.Principal?
            .FindAll(ClaimTypes.Role)
            .Select(claim => claim.Value)
            .ToArray()
            ?? [];
        if (!Guid.TryParse(actorIdText, out var actorId)
            || sessionId is null
            || !await setup.ValidateSessionAsync(
                sessionId.Value,
                actorId,
                claimedRoles,
                context.HttpContext.RequestAborted))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(
                PlatformAuthenticationDefaults.CookieScheme);
        }
    }

    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}

public sealed class OidcFailureEvents(ILogger<OidcFailureEvents> logger)
{
    public Task HandleRemoteFailureAsync(RemoteFailureContext context)
    {
        logger.LogWarning(
            "Platform OIDC login failed with correlation {CorrelationId}",
            context.HttpContext.GetCorrelationId());
        context.HandleResponse();
        context.Response.Redirect("/login?auth=failed");
        return Task.CompletedTask;
    }
}
