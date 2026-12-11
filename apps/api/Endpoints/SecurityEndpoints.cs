using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Security Operations, incidenten, bewijs en containment.</summary>
internal static class SecurityEndpoints
{
    public static void MapSecurityEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/security/governance",
            (IdentityGovernanceService service, CancellationToken cancellationToken) =>
                service.GetSnapshotAsync(cancellationToken));

        publicApi.MapPost(
                "/security/governance/sync",
                (
                    IdentityGovernanceSyncRequestDto request,
                    HttpContext httpContext,
                    IdentityGovernanceService service,
                    CancellationToken cancellationToken) =>
                    service.StartSyncAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/security/operations",
            (
                HttpContext httpContext,
                SecurityOperationsService service,
                CancellationToken cancellationToken) =>
                service.GetSnapshotAsync(httpContext.GetCorrelationId(), cancellationToken));

        publicApi.MapPost(
                "/security/operations/sync",
                (
                    SecurityOperationsSyncRequestDto request,
                    HttpContext httpContext,
                    SecurityOperationsService service,
                    CancellationToken cancellationToken) =>
                    service.StartSyncAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/security/incidents",
                async (
                    SecurityIncidentCreateDto request,
                    HttpContext httpContext,
                    SecurityOperationsService service,
                    CancellationToken cancellationToken) =>
                {
                    var incident = await service.CreateIncidentAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created($"/api/v1/security/incidents/{incident.Id:D}", incident);
                })
            .RequireRateLimiting("write");

        publicApi.MapPut(
                "/security/incidents/{id:guid}/status",
                (
                    Guid id,
                    SecurityIncidentStatusDto request,
                    HttpContext httpContext,
                    SecurityOperationsService service,
                    CancellationToken cancellationToken) =>
                    service.UpdateIncidentStatusAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/security/incidents/{id:guid}/evidence",
                async (
                    Guid id,
                    SecurityEvidenceCaptureDto request,
                    HttpContext httpContext,
                    SecurityOperationsService service,
                    CancellationToken cancellationToken) =>
                {
                    var evidence = await service.CaptureEvidenceAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created(
                        $"/api/v1/security/incidents/{id:D}/evidence/{evidence.Id:D}",
                        evidence);
                })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/security/incidents/{id:guid}/containment/preview",
                (
                    Guid id,
                    SecurityContainmentPreviewRequestDto request,
                    HttpContext httpContext,
                    SecurityOperationsService service,
                    CancellationToken cancellationToken) =>
                    service.PreviewContainmentAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write")
            .AllowDemoSafeMutation("Maakt uitsluitend een veilige containmentpreview zonder provideruitvoering.");

        publicApi.MapPost(
                "/security/containment-runs",
                async (
                    SecurityContainmentExecuteDto request,
                    HttpContext httpContext,
                    SecurityOperationsService service,
                    CancellationToken cancellationToken) =>
                {
                    var run = await service.ExecuteContainmentAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Accepted(
                        $"/api/v1/security/containment-runs/{run.Id:D}",
                        run);
                })
            .RequireRateLimiting("write");
    }
}
