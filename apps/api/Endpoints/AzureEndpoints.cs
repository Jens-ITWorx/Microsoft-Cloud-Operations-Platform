using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Azure-subscriptions, resources en governance.</summary>
internal static class AzureEndpoints
{
    public static void MapAzureEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/azure/subscriptions",
            (
                M6AzureService service,
                CancellationToken cancellationToken) =>
                service.ListSubscriptionsAsync(cancellationToken));

        publicApi.MapGet(
            "/azure/resources",
            (
                string? q,
                string? subscriptionId,
                string? resourceGroup,
                string? resourceType,
                string? environment,
                string? cursor,
                int? pageSize,
                M6AzureService service,
                CancellationToken cancellationToken) =>
                service.ListResourcesAsync(
                    q,
                    subscriptionId,
                    resourceGroup,
                    resourceType,
                    environment,
                    cursor,
                    pageSize ?? 50,
                    cancellationToken))
            .RequireRateLimiting("search");

        publicApi.MapGet(
            "/azure/resources/{id:guid}",
            (
                Guid id,
                M6AzureService service,
                CancellationToken cancellationToken) =>
                service.GetResourceAsync(id, cancellationToken));

        publicApi.MapGet(
            "/azure/governance",
            (AzureGovernanceService service, CancellationToken cancellationToken) =>
                service.GetSnapshotAsync(cancellationToken));

        publicApi.MapPost(
                "/azure/governance/sync",
                (
                    AzureGovernanceSyncRequestDto request,
                    HttpContext httpContext,
                    AzureGovernanceService service,
                    CancellationToken cancellationToken) =>
                    service.StartSyncAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");
    }
}
