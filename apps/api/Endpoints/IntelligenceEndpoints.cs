using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Intelligence-overzicht, zoekplannen en runs.</summary>
internal static class IntelligenceEndpoints
{
    public static void MapIntelligenceEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/intelligence",
            (
                IntelligenceService service,
                CancellationToken cancellationToken) =>
                service.GetOverviewAsync(cancellationToken));

        publicApi.MapPost(
                "/intelligence/search/plan",
                (
                    IntelligenceSearchPlanRequestDto request,
                    IntelligenceService service,
                    CancellationToken cancellationToken) =>
                    service.PlanSearchAsync(request, cancellationToken))
            .RequireRateLimiting("write")
            .AllowDemoSafeMutation("Berekent uitsluitend een begrensd read-only zoekplan zonder persistente run.");

        publicApi.MapPost(
                "/intelligence/search/runs",
                async (
                    IntelligenceSearchExecuteRequestDto request,
                    HttpContext httpContext,
                    IntelligenceService service,
                    CancellationToken cancellationToken) =>
                {
                    var run = await service.ExecuteSearchAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created($"/api/v1/intelligence/runs/{run.Id:D}", run);
                })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/intelligence/summaries",
                async (
                    IntelligenceSummaryRequestDto request,
                    HttpContext httpContext,
                    IntelligenceService service,
                    CancellationToken cancellationToken) =>
                {
                    var run = await service.CreateSummaryAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created($"/api/v1/intelligence/runs/{run.Id:D}", run);
                })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/intelligence/diagnostics",
                async (
                    IntelligenceDiagnosticRequestDto request,
                    HttpContext httpContext,
                    IntelligenceService service,
                    CancellationToken cancellationToken) =>
                {
                    var run = await service.RunDiagnosticAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created($"/api/v1/intelligence/runs/{run.Id:D}", run);
                })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/intelligence/reports",
                async (
                    IntelligenceReportRequestDto request,
                    HttpContext httpContext,
                    IntelligenceService service,
                    CancellationToken cancellationToken) =>
                {
                    var run = await service.CreateReportAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created($"/api/v1/intelligence/runs/{run.Id:D}", run);
                })
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/intelligence/runs/{id:guid}",
            (
                Guid id,
                IntelligenceService service,
                CancellationToken cancellationToken) =>
                service.GetRunAsync(id, cancellationToken));
    }
}
