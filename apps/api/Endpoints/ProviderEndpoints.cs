using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Providerverbindingen, capabilities, write readiness en inventoryruns.</summary>
internal static class ProviderEndpoints
{
    public static void MapProviderEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/providers",
            (M2PlatformService service, CancellationToken cancellationToken) =>
                service.ListProvidersAsync(cancellationToken));

        publicApi.MapGet(
            "/providers/{provider}",
            (
                string provider,
                M2PlatformService service,
                CancellationToken cancellationToken) =>
                service.GetProviderAsync(provider, cancellationToken));

        publicApi.MapPost(
            "/providers/{provider}/connect",
            async (
                string provider,
                ProviderConnectRequest request,
                HttpContext httpContext,
                M2PlatformService service,
                CancellationToken cancellationToken) =>
            {
                var flow = await service.ConnectProviderAsync(
                    provider,
                    request,
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted($"/api/v1/providers/{provider}", flow);
            })
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/providers/{provider}/callback",
            async (
                string provider,
                string state,
                string? code,
                string? error,
                HttpContext httpContext,
                M2PlatformService service,
                CancellationToken cancellationToken) =>
            {
                var returnPath = await service.CompleteProviderConnectionAsync(
                    provider,
                    state,
                    code,
                    error,
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Redirect(returnPath);
            });

        publicApi.MapPost(
            "/providers/{provider}/disconnect",
            async (
                string provider,
                HttpContext httpContext,
                M2PlatformService service,
                CancellationToken cancellationToken) =>
            {
                var reason = httpContext.Request.Headers["X-Reason"].ToString();
                var operation = await service.DisconnectProviderAsync(
                    provider,
                    reason,
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted(operation.StatusUrl, operation);
            })
            .RequireRateLimiting("write");

        publicApi.MapPost(
            "/providers/{provider}/diagnose",
            async (
                string provider,
                HttpContext httpContext,
                M2PlatformService service,
                CancellationToken cancellationToken) =>
            {
                var operation = await service.DiagnoseProviderAsync(
                    provider,
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted(operation.StatusUrl, operation);
            })
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/capabilities",
            (M2PlatformService service, CancellationToken cancellationToken) =>
                service.ListCapabilitiesAsync(cancellationToken));

        publicApi.MapPost(
            "/capabilities/refresh",
            async (
                HttpContext httpContext,
                M2PlatformService service,
                CancellationToken cancellationToken) =>
            {
                var operation = await service.RefreshCapabilitiesAsync(
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted(operation.StatusUrl, operation);
            })
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/write-readiness",
            (
                IWriteReadinessService service,
                CancellationToken cancellationToken) =>
                service.GetAsync(cancellationToken));

        publicApi.MapPost(
            "/sync-runs",
            async (
                SyncRunRequestDto request,
                HttpContext httpContext,
                M2PlatformService service,
                CancellationToken cancellationToken) =>
            {
                var operation = await service.StartSyncRunAsync(
                    request,
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted(operation.StatusUrl, operation);
            })
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/sync-runs/{id:guid}",
            (Guid id, M2PlatformService service, CancellationToken cancellationToken) =>
                service.GetSyncRunAsync(id, cancellationToken));

        publicApi.MapPost(
            "/sync-runs/{id:guid}/cancel",
            async (
                Guid id,
                HttpContext httpContext,
                M2PlatformService service,
                CancellationToken cancellationToken) =>
            {
                var operation = await service.CancelSyncRunAsync(
                    id,
                    httpContext.Request.Headers["X-Reason"].ToString(),
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted(operation.StatusUrl, operation);
            })
            .RequireRateLimiting("write");

        publicApi.MapPost(
            "/sync-runs/{id:guid}/retry",
            async (
                Guid id,
                HttpContext httpContext,
                M2PlatformService service,
                CancellationToken cancellationToken) =>
            {
                var operation = await service.RetrySyncRunAsync(
                    id,
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted(operation.StatusUrl, operation);
            })
            .RequireRateLimiting("write");
    }
}
