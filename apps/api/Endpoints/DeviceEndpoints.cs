using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Intune-apparaten en apparaatinventaris.</summary>
internal static class DeviceEndpoints
{
    public static void MapDeviceEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/devices",
            (DeviceService service, CancellationToken cancellationToken) =>
                service.GetSnapshotAsync(cancellationToken));

        publicApi.MapPost(
                "/devices/sync",
                (
                    DeviceSyncRequestDto request,
                    HttpContext httpContext,
                    DeviceService service,
                    CancellationToken cancellationToken) =>
                    service.StartSyncAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");
    }
}
