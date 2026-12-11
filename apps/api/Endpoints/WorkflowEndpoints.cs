using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Workflowdefinities, previews, runs en rapportage.</summary>
internal static class WorkflowEndpoints
{
    public static void MapWorkflowEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/workflow-definitions",
            (
                M7WorkflowService service,
                CancellationToken cancellationToken) =>
                service.ListDefinitionsAsync(cancellationToken));

        publicApi.MapPost(
            "/workflows/{code}/preview",
            (
                string code,
                WorkflowPreviewRequestDto request,
                HttpContext httpContext,
                M7WorkflowService service,
                CancellationToken cancellationToken) =>
                service.PreviewAsync(
                    code,
                    request,
                    httpContext.GetCorrelationId(),
                    cancellationToken))
            .RequireRateLimiting("write")
            .AllowDemoSafeMutation("Maakt uitsluitend een veilige, niet-uitvoerbare workflowpreview.");

        publicApi.MapPost(
            "/workflow-runs",
            async (
                WorkflowRunCreateDto request,
                HttpContext httpContext,
                M7WorkflowService service,
                CancellationToken cancellationToken) =>
            {
                var key = httpContext.Request.Headers["Idempotency-Key"].ToString();
                var result = await service.StartAsync(request, key, cancellationToken);
                return Results.Accepted($"/api/v1/workflow-runs/{result.Id:D}", result);
            })
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/workflow-runs/{id:guid}",
            (
                Guid id,
                M7WorkflowService service,
                CancellationToken cancellationToken) =>
                service.GetAsync(id, cancellationToken));

        publicApi.MapPost(
            "/workflow-runs/{id:guid}/resume",
            async (
                Guid id,
                WorkflowResumeRequestDto request,
                HttpContext httpContext,
                M7WorkflowService service,
                CancellationToken cancellationToken) =>
            {
                var result = await service.ResumeAsync(
                    id,
                    request,
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted($"/api/v1/workflow-runs/{result.Id:D}", result);
            })
            .RequireRateLimiting("write");

        publicApi.MapPost(
            "/workflow-runs/{id:guid}/cancel",
            async (
                Guid id,
                HttpContext httpContext,
                M7WorkflowService service,
                CancellationToken cancellationToken) =>
            {
                var result = await service.CancelAsync(
                    id,
                    httpContext.Request.Headers["X-Reason"].ToString(),
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted($"/api/v1/workflow-runs/{result.Id:D}", result);
            })
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/workflow-runs/{id:guid}/report",
            (
                Guid id,
                M7WorkflowService service,
                CancellationToken cancellationToken) =>
                service.GetReportAsync(id, cancellationToken));
    }
}
