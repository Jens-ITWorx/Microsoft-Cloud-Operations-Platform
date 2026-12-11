using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Mailboxen en Collaborationinventaris.</summary>
internal static class CollaborationEndpoints
{
    public static void MapCollaborationEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/mailboxes",
            (
                string? q,
                string? mailboxType,
                bool? externalForwarding,
                string? cursor,
                int? pageSize,
                M5ExchangeService service,
                CancellationToken cancellationToken) =>
                service.ListMailboxesAsync(
                    q,
                    mailboxType,
                    externalForwarding,
                    cursor,
                    pageSize ?? 50,
                    cancellationToken))
            .RequireRateLimiting("search");

        publicApi.MapGet(
            "/mailboxes/{id:guid}",
            (
                Guid id,
                M5ExchangeService service,
                CancellationToken cancellationToken) =>
                service.GetMailboxAsync(id, cancellationToken));

        publicApi.MapGet(
            "/collaboration",
            (CollaborationService service, CancellationToken cancellationToken) =>
                service.GetSnapshotAsync(cancellationToken));

        publicApi.MapPost(
                "/collaboration/sync",
                (
                    CollaborationSyncRequestDto request,
                    HttpContext httpContext,
                    CollaborationService service,
                    CancellationToken cancellationToken) =>
                    service.StartSyncAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");
    }
}
