using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Configuratieprofielen, baselines, drift en recovery.</summary>
internal static class ConfigurationEndpoints
{
    public static void MapConfigurationEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/configuration/recovery",
            (
                ConfigurationRecoveryService service,
                CancellationToken cancellationToken) =>
                service.GetSnapshotAsync(cancellationToken));

        publicApi.MapPost(
                "/configuration/snapshots",
                async (
                    ConfigurationSnapshotCaptureRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                {
                    var snapshot = await service.CaptureSnapshotAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created(
                        $"/api/v1/configuration/snapshots/{snapshot.Id:D}",
                        snapshot);
                })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/configuration/baselines",
                async (
                    ConfigurationBaselineCreateRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                {
                    var baseline = await service.CreateBaselineAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created(
                        $"/api/v1/configuration/baselines/{baseline.Id:D}",
                        baseline);
                })
            .RequireRateLimiting("write");

        publicApi.MapPut(
                "/configuration/baselines/{id:guid}/approval",
                (
                    Guid id,
                    ConfigurationBaselineApprovalRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                    service.ApproveBaselineAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/configuration/baselines/{id:guid}/manifest",
            (
                Guid id,
                HttpContext httpContext,
                ConfigurationRecoveryService service,
                CancellationToken cancellationToken) =>
                service.ExportManifestAsync(
                    id,
                    httpContext.GetCorrelationId(),
                    cancellationToken));

        publicApi.MapPost(
                "/configuration/baselines/import",
                async (
                    ConfigurationBaselineImportRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                {
                    var baseline = await service.ImportManifestAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created(
                        $"/api/v1/configuration/baselines/{baseline.Id:D}",
                        baseline);
                })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/configuration/drifts",
                async (
                    ConfigurationDriftEvaluateRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                {
                    var drift = await service.EvaluateDriftAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created(
                        $"/api/v1/configuration/drifts/{drift.Id:D}",
                        drift);
                })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/configuration/recovery/previews",
                async (
                    ConfigurationRecoveryPreviewRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                {
                    var preview = await service.PreviewRecoveryAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created(
                        $"/api/v1/configuration/recovery/previews/{preview.Id:D}",
                        preview);
                })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/configuration/recovery/runs",
                async (
                    ConfigurationRecoveryExecuteRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                {
                    var run = await service.ExecuteRecoveryAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Accepted(
                        $"/api/v1/configuration/recovery/runs/{run.Id:D}",
                        run);
                })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/configuration/recovery/runs/{id:guid}/resume",
                (
                    Guid id,
                    ConfigurationRecoveryTransitionRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                    service.ResumeRecoveryAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/configuration/recovery/runs/{id:guid}/cancel",
                (
                    Guid id,
                    ConfigurationRecoveryTransitionRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                    service.CancelRecoveryAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/configuration/recovery/runs/{id:guid}/retry",
                (
                    Guid id,
                    ConfigurationRecoveryTransitionRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                    service.RetryRecoveryAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/recovery/playbook-runs",
                async (
                    RecoveryPlaybookStartRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                {
                    var run = await service.StartPlaybookAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created(
                        $"/api/v1/recovery/playbook-runs/{run.Id:D}",
                        run);
                })
            .RequireRateLimiting("write");

        publicApi.MapPut(
                "/recovery/playbook-runs/{id:guid}/checkpoint",
                (
                    Guid id,
                    RecoveryPlaybookCheckpointRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                    service.CheckpointPlaybookAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/recovery/playbook-runs/{id:guid}/cancel",
                (
                    Guid id,
                    ConfigurationRecoveryTransitionRequestDto request,
                    HttpContext httpContext,
                    ConfigurationRecoveryService service,
                    CancellationToken cancellationToken) =>
                    service.CancelPlaybookAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");
    }
}
