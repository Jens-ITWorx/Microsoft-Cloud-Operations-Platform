using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Tenantportfolio, profielen, grants en vergelijking.</summary>
internal static class TenancyEndpoints
{
    public static void MapTenancyEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/tenancy",
            (
                TenancyHybridService service,
                CancellationToken cancellationToken) =>
                service.GetOverviewAsync(cancellationToken));

        publicApi.MapPut(
                "/tenancy/profile",
                (
                    TenantProfileUpdateDto request,
                    HttpContext httpContext,
                    TenancyHybridService service,
                    CancellationToken cancellationToken) =>
                    service.UpdateProfileAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write")
            .DenyDemoMutation("Wijzigt geaudite tenantmetadata en is daarom nooit beschikbaar in een gastdemo.");

        publicApi.MapPost(
                "/tenancy/switch",
                (
                    TenantSwitchRequestDto request,
                    HttpContext httpContext,
                    TenancyHybridService service,
                    CancellationToken cancellationToken) =>
                    service.SwitchAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write")
            .AllowDemoSafeMutation("Wijzigt uitsluitend de actieve sessiecontext binnen vooraf geautoriseerde fictieve demotenants.");

        publicApi.MapPost(
                "/tenancy/comparison",
                (
                    TenantComparisonRequestDto request,
                    TenancyHybridService service,
                    CancellationToken cancellationToken) =>
                    service.CompareAsync(request, cancellationToken))
            .RequireRateLimiting("search")
            .AllowDemoSafeMutation("Berekent uitsluitend een niet-persistente vergelijking van fictieve demo-aggregaten.");
    }
}
