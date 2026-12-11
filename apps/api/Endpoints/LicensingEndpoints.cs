using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Licentie-inventaris, toewijzing en bulkverwerking.</summary>
internal static class LicensingEndpoints
{
    public static void MapLicensingEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/licenses",
            (M4LicensingService service, CancellationToken cancellationToken) =>
                service.GetInventoryAsync(cancellationToken));

        publicApi.MapGet(
            "/licenses/users/{id:guid}",
            (
                Guid id,
                M4LicensingService service,
                CancellationToken cancellationToken) =>
                service.GetUserLicensingAsync(id, cancellationToken));

        publicApi.MapPost(
            "/licenses/bulk/imports",
            (
                BulkLicenseImportRequestDto request,
                HttpContext httpContext,
                BulkLicensingService service,
                CancellationToken cancellationToken) =>
                service.ImportAsync(request, httpContext.GetCorrelationId(), cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPut(
            "/licenses/bulk/{id:guid}/mapping",
            (
                Guid id,
                BulkLicenseMappingRequestDto request,
                BulkLicensingService service,
                CancellationToken cancellationToken) =>
                service.SetMappingAsync(id, request, cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
            "/licenses/bulk/{id:guid}/preview",
            (
                Guid id,
                BulkLicensePreviewRequestDto request,
                BulkLicensingService service,
                CancellationToken cancellationToken) =>
                service.PreviewAsync(id, request, cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
            "/licenses/bulk/{id:guid}/execute",
            (
                Guid id,
                BulkLicenseExecuteRequestDto request,
                BulkLicensingService service,
                CancellationToken cancellationToken) =>
                service.ExecuteAsync(id, request, cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/licenses/bulk/{id:guid}",
            (
                Guid id,
                BulkLicensingService service,
                CancellationToken cancellationToken) =>
                service.GetAsync(id, cancellationToken));

        publicApi.MapPost(
            "/licenses/bulk/{id:guid}/pause",
            (
                Guid id,
                BulkLicensingService service,
                CancellationToken cancellationToken) =>
                service.PauseAsync(id, cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
            "/licenses/bulk/{id:guid}/resume",
            (
                Guid id,
                BulkLicensingService service,
                CancellationToken cancellationToken) =>
                service.ResumeAsync(id, cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
            "/licenses/bulk/{id:guid}/cancel",
            (
                Guid id,
                BulkLicensingService service,
                CancellationToken cancellationToken) =>
                service.CancelAsync(id, cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/licenses/bulk/{id:guid}/export",
            async (
                Guid id,
                BulkLicensingService service,
                CancellationToken cancellationToken) =>
            {
                var bytes = await service.ExportAsync(id, cancellationToken);
                return Results.File(bytes, "text/csv; charset=utf-8", $"mcop-license-results-{id:N}.csv");
            });
    }
}
