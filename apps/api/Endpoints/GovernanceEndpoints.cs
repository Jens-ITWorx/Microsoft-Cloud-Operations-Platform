using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Findings, healthscans en beschermde objecten.</summary>
internal static class GovernanceEndpoints
{
    public static void MapGovernanceEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/findings",
            (
                string? severity,
                string? status,
                string? filter,
                int? pageSize,
                M8GovernanceService service,
                CancellationToken cancellationToken) =>
                service.ListAsync(severity, status, filter, pageSize ?? 100, cancellationToken));

        publicApi.MapGet(
            "/findings/{id:guid}",
            (
                Guid id,
                M8GovernanceService service,
                CancellationToken cancellationToken) =>
                service.GetAsync(id, cancellationToken));

        publicApi.MapPatch(
            "/findings/{id:guid}",
            (
                Guid id,
                FindingPatchDto request,
                HttpContext httpContext,
                M8GovernanceService service,
                CancellationToken cancellationToken) =>
                service.PatchAsync(
                    id,
                    request,
                    httpContext.Request.Headers["X-Reason"].ToString(),
                    httpContext.GetCorrelationId(),
                    cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
            "/health-scans",
            async (
                HealthScanRequestDto request,
                HttpContext httpContext,
                M8GovernanceService service,
                CancellationToken cancellationToken) =>
            {
                var run = await service.StartHealthScanAsync(
                    request,
                    httpContext.Request.Headers["Idempotency-Key"].ToString(),
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted($"/api/v1/workflow-runs/{run.Id:D}", run);
            })
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/protected-objects",
            (
                M8GovernanceService service,
                CancellationToken cancellationToken) =>
                service.ListProtectedObjectsAsync(cancellationToken));

        publicApi.MapPost(
            "/protected-objects",
            async (
                ProtectedObjectCreateDto request,
                HttpContext httpContext,
                M8GovernanceService service,
                CancellationToken cancellationToken) =>
            {
                var created = await service.CreateProtectedObjectAsync(
                    request,
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Created($"/api/v1/protected-objects/{created.Id:D}", created);
            })
            .RequireRateLimiting("write");

        publicApi.MapDelete(
            "/protected-objects/{id:guid}",
            async (
                Guid id,
                HttpContext httpContext,
                M8GovernanceService service,
                CancellationToken cancellationToken) =>
            {
                await service.DeleteProtectedObjectAsync(
                    id,
                    httpContext.Request.Headers["X-Reason"].ToString(),
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.NoContent();
            })
            .RequireRateLimiting("write");
    }
}
