using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Authentication;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Setup, aanmelding, sessie, platformmetadata en tenantcontext.</summary>
internal static class PlatformEndpoints
{
    public static void MapPlatformEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapPut(
                "/setup/tenant",
                (
                    TenantProfileInputDto request,
                    HttpContext httpContext,
                    PlatformSetupService service,
                    IActorContextAccessor actor,
                    CancellationToken cancellationToken) =>
                    service.ConfigureTenantAsync(
                        request,
                        actor.Current,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/setup/complete",
                async (
                    HttpContext httpContext,
                    PlatformSetupService service,
                    IActorContextAccessor actor,
                    CancellationToken cancellationToken) =>
                {
                    var operation = await service.CompleteAsync(
                        actor.Current,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Accepted(operation.StatusUrl, operation);
                })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/auth/logout",
                async (
                    HttpContext httpContext,
                    PlatformSetupService setup,
                    CancellationToken cancellationToken) =>
                {
                    var sessionId = PlatformSignInService.ReadSessionId(httpContext.User);
                    if (sessionId is not null)
                    {
                        await setup.RevokeSessionAsync(sessionId.Value, cancellationToken);
                    }

                    await httpContext.SignOutAsync(PlatformAuthenticationDefaults.CookieScheme);
                    return Results.NoContent();
            })
            .RequireRateLimiting("authentication")
            .AllowDemoSafeMutation("Beëindigt uitsluitend de eigen platformsessie.");

        publicApi.MapGet(
            "/session",
            async (
                HttpContext httpContext,
                M1PlatformService service,
                CsrfTokenService csrf,
                CancellationToken cancellationToken) =>
            {
                var session = await service.GetSessionAsync(cancellationToken);
                httpContext.Response.Headers["X-CSRF-Token"] = csrf.GetToken(session.Actor.Id);
                return Results.Ok(session);
            });

        publicApi.MapGet(
            "/platform/build-information",
            async (
                McopDbContext database,
                IConfiguration configuration,
                CancellationToken cancellationToken) =>
            {
                var assembly = Assembly.GetExecutingAssembly();
                var informationalVersion = assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                    .InformationalVersion ?? "unknown";
                var productVersion = informationalVersion.Split('+', 2)[0];
                var commitSha = configuration["MCOP_BUILD_COMMIT"]?.Trim();
                var buildTimeText = configuration["MCOP_BUILD_TIME"]?.Trim();
                var builtAt = DateTimeOffset.TryParse(buildTimeText, out var parsedBuildTime)
                    ? parsedBuildTime
                    : (DateTimeOffset?)null;
                var migration = (await database.Database.GetAppliedMigrationsAsync(cancellationToken))
                    .LastOrDefault();
                return new BuildInformationDto(
                    productVersion,
                    informationalVersion,
                    string.IsNullOrWhiteSpace(commitSha) ? "development" : commitSha,
                    builtAt,
                    configuration["MCOP_BUILD_CONFIGURATION"] ?? "Development",
                    RuntimeInformation.FrameworkDescription,
                    migration ?? "unversioned",
                    "2.1.0");
            });

        publicApi.MapGet(
            "/settings/sync",
            (
                PlatformSetupService service,
                IActorContextAccessor actor,
                CancellationToken cancellationToken) =>
                service.GetSyncSettingsAsync(actor.Current, cancellationToken));

        publicApi.MapPut(
                "/settings/sync",
                (
                    SyncSettingsUpdateDto request,
                    HttpContext httpContext,
                    PlatformSetupService service,
                    IActorContextAccessor actor,
                    CancellationToken cancellationToken) =>
                    service.UpdateSyncSettingsAsync(
                        request,
                        actor.Current,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write")
            .DenyDemoMutation("Wijzigt synchronisatie-instellingen van een gedeelde installatie.");

        publicApi.MapGet(
            "/settings/general",
            (
                PlatformSetupService service,
                IActorContextAccessor actor,
                CancellationToken cancellationToken) =>
                service.GetGeneralSettingsAsync(actor.Current, cancellationToken));

        publicApi.MapPut(
                "/settings/general",
                (
                    GeneralSettingsUpdateDto request,
                    HttpContext httpContext,
                    PlatformSetupService service,
                    IActorContextAccessor actor,
                    CancellationToken cancellationToken) =>
                    service.UpdateGeneralSettingsAsync(
                        request,
                        actor.Current,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write")
            .DenyDemoMutation("Wijzigt platformbrede instellingen van een gedeelde installatie.");

        publicApi.MapGet(
            "/context",
            (M1PlatformService service, CancellationToken cancellationToken) =>
                service.GetContextAsync(cancellationToken));

        publicApi.MapPut(
            "/context/mode",
            (
                OperatingModeRequest request,
                HttpContext httpContext,
                M1PlatformService service,
                CancellationToken cancellationToken) =>
            {
                // Een gesimuleerde demo-sessie blijft strikt alleen-lezen: elevatie naar
                // planning of wijzigen is niet toegestaan.
                var isDemoSession = string.Equals(
                    httpContext.User.FindFirst("mcop_authentication_method")?.Value,
                    "demo",
                    StringComparison.OrdinalIgnoreCase);
                if (isDemoSession
                    && !string.Equals(request.Mode, "read-only", StringComparison.OrdinalIgnoreCase))
                {
                    throw new McopProblemException(
                        403,
                        "demo.readOnly",
                        "Demo is alleen-lezen",
                        "De gesimuleerde demo-omgeving blijft alleen-lezen. Meld u met een echt account aan om acties uit te voeren.");
                }

                if (isDemoSession)
                {
                    // read-only -> read-only is a true no-op for public demo traffic:
                    // no tenant row update, capability rewrite or permanent audit event.
                    return service.GetContextAsync(cancellationToken);
                }

                return service.SetModeAsync(request, httpContext.GetCorrelationId(), cancellationToken);
            })
            .RequireRateLimiting("write")
            .AllowDemoSafeMutation("Behoudt de demo expliciet in read-onlymodus; de endpoint valideert de gevraagde modus.");
    }
}
