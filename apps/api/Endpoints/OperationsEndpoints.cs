using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Jobs, workers, audit, change records, exports en operationsplatform.</summary>
internal static class OperationsEndpoints
{
    public static void MapOperationsEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/jobs",
            (
                int? pageSize,
                M1PlatformService service,
                CancellationToken cancellationToken) =>
                service.ListJobsAsync(pageSize ?? 50, cancellationToken));

        publicApi.MapGet(
            "/jobs/{id:guid}",
            (
                Guid id,
                M1PlatformService service,
                CancellationToken cancellationToken) =>
                service.GetJobAsync(id, cancellationToken));

        publicApi.MapGet(
            "/workers",
            (M1PlatformService service, CancellationToken cancellationToken) =>
                service.ListWorkersAsync(cancellationToken));

        publicApi.MapGet(
            "/audit/events",
            (
                string? filter,
                string? eventType,
                string? classification,
                DateTimeOffset? from,
                DateTimeOffset? to,
                int? pageSize,
                M9OperationsService service,
                CancellationToken cancellationToken) =>
                service.ListAuditEventsAsync(
                    ParseCorrelationFilter(filter),
                    eventType,
                    classification,
                    from,
                    to,
                    pageSize ?? 50,
                    cancellationToken));

        publicApi.MapGet(
            "/change-records",
            (
                string? filter,
                string? actionCode,
                DateTimeOffset? from,
                DateTimeOffset? to,
                int? pageSize,
                M9OperationsService service,
                CancellationToken cancellationToken) =>
                service.ListChangeRecordsAsync(
                    ParseCorrelationFilter(filter),
                    actionCode,
                    from,
                    to,
                    pageSize ?? 50,
                    cancellationToken));

        publicApi.MapGet(
            "/audit/integrity",
            (M9OperationsService service, CancellationToken cancellationToken) =>
                service.GetAuditIntegrityAsync(cancellationToken));

        publicApi.MapGet(
            "/operations/overview",
            (M9OperationsService service, CancellationToken cancellationToken) =>
                service.GetOverviewAsync(cancellationToken));

        publicApi.MapGet(
            "/operations/jobs",
            (
                string? status,
                string? sourceType,
                int? pageSize,
                M9OperationsService service,
                CancellationToken cancellationToken) =>
                service.ListOperationsAsync(status, sourceType, pageSize ?? 100, cancellationToken));

        publicApi.MapGet(
            "/operations/sync-runs",
            (
                int? pageSize,
                M9OperationsService service,
                CancellationToken cancellationToken) =>
                service.ListSyncRunsAsync(pageSize ?? 50, cancellationToken));

        publicApi.MapGet(
            "/operations/workflow-runs",
            (
                int? pageSize,
                M9OperationsService service,
                CancellationToken cancellationToken) =>
                service.ListWorkflowRunsAsync(pageSize ?? 50, cancellationToken));

        publicApi.MapGet(
            "/operations/platform",
            (OperationsPlatformService service, CancellationToken cancellationToken) =>
                service.GetSnapshotAsync(cancellationToken));

        publicApi.MapPost(
                "/operations/maintenance-windows",
                async (
                    MaintenanceWindowCreateDto request,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                {
                    var window = await service.CreateMaintenanceWindowAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created($"/api/v1/operations/maintenance-windows/{window.Id:D}", window);
                })
            .RequireRateLimiting("write");

        publicApi.MapPut(
                "/operations/maintenance-windows/{id:guid}/state",
                (
                    Guid id,
                    MaintenanceWindowStateDto request,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                    service.SetMaintenanceWindowStateAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/operations/schedules",
                async (
                    ScheduleCreateDto request,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                {
                    var schedule = await service.CreateScheduleAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created($"/api/v1/operations/schedules/{schedule.Id:D}", schedule);
                })
            .RequireRateLimiting("write");

        publicApi.MapPut(
                "/operations/schedules/{id:guid}/state",
                (
                    Guid id,
                    ScheduleStateDto request,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                    service.SetScheduleStateAsync(
                        id,
                        request.State,
                        request.Reason,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/operations/schedules/{id:guid}/trigger",
                (
                    Guid id,
                    OperationReasonDto request,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                    service.TriggerScheduleNowAsync(
                        id,
                        request.Reason,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/operations/approvals/{id:guid}/decision",
                (
                    Guid id,
                    ApprovalDecisionDto request,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                    service.DecideApprovalAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPut(
                "/operations/tasks/{id:guid}",
                (
                    Guid id,
                    OperationalTaskPatchDto request,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                    service.PatchTaskAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/operations/notifications",
                async (
                    NotificationCreateDto request,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                {
                    var notification = await service.CreateNotificationAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created($"/api/v1/operations/notifications/{notification.Id:D}", notification);
                })
            .RequireRateLimiting("write");

        publicApi.MapPut(
                "/operations/notifications/{id:guid}",
                (
                    Guid id,
                    NotificationPatchDto request,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                    service.PatchNotificationAsync(id, request, cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/operations/saved-views",
                async (
                    SavedViewCreateDto request,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                {
                    var view = await service.CreateSavedViewAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created($"/api/v1/operations/saved-views/{view.Id:D}", view);
                })
            .RequireRateLimiting("write");

        publicApi.MapDelete(
                "/operations/saved-views/{id:guid}",
                async (
                    Guid id,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                {
                    await service.DeleteSavedViewAsync(id, httpContext.GetCorrelationId(), cancellationToken);
                    return Results.NoContent();
                })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/operations/lifecycle-policies",
                async (
                    LifecyclePolicyCreateDto request,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                {
                    var policy = await service.CreateLifecyclePolicyAsync(
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Created($"/api/v1/operations/lifecycle-policies/{policy.Id:D}", policy);
                })
            .RequireRateLimiting("write");

        publicApi.MapPut(
                "/operations/lifecycle-policies/{id:guid}/state",
                (
                    Guid id,
                    LifecyclePolicyStateDto request,
                    HttpContext httpContext,
                    OperationsPlatformService service,
                    CancellationToken cancellationToken) =>
                    service.SetLifecyclePolicyStateAsync(
                        id,
                        request,
                        httpContext.GetCorrelationId(),
                        cancellationToken))
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/operations/correlations/{correlationId}",
            (
                string correlationId,
                M9OperationsService service,
                CancellationToken cancellationToken) =>
                service.GetCorrelationTraceAsync(correlationId, cancellationToken))
            .RequireRateLimiting("search");

        publicApi.MapPost(
            "/exports",
            async (
                ExportRequestDto request,
                HttpContext httpContext,
                M9OperationsService service,
                CancellationToken cancellationToken) =>
            {
                var record = await service.CreateExportAsync(
                    request,
                    httpContext.Request.Headers["Idempotency-Key"].ToString(),
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted($"/api/v1/exports/{record.Id:D}", record);
            })
            .RequireRateLimiting("write");

        publicApi.MapPost(
            "/operations/support-bundles",
            async (
                SupportBundleRequestDto request,
                HttpContext httpContext,
                M9OperationsService service,
                CancellationToken cancellationToken) =>
            {
                var record = await service.CreateSupportBundleAsync(
                    request,
                    httpContext.Request.Headers["Idempotency-Key"].ToString(),
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                return Results.Accepted($"/api/v1/exports/{record.Id:D}", record);
            })
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/exports/{id:guid}",
            (
                Guid id,
                M9OperationsService service,
                CancellationToken cancellationToken) =>
                service.GetExportAsync(id, cancellationToken));

        publicApi.MapPost(
            "/exports/{id:guid}/download-token",
            async (
                Guid id,
                HttpContext httpContext,
                M9OperationsService service,
                CancellationToken cancellationToken) =>
            {
                var grant = await service.CreateDownloadTokenAsync(
                    id,
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                httpContext.Response.Headers["Cache-Control"] = "no-store";
                httpContext.Response.Headers["Pragma"] = "no-cache";
                return grant;
            })
            .RequireRateLimiting("write");

        publicApi.MapPost(
            "/exports/{id:guid}/download",
            async (
                Guid id,
                HttpContext httpContext,
                M9OperationsService service,
                CancellationToken cancellationToken) =>
            {
                var file = await service.DownloadAsync(
                    id,
                    httpContext.Request.Headers["X-Export-Download-Grant"].ToString(),
                    httpContext.GetCorrelationId(),
                    cancellationToken);
                httpContext.Response.Headers["X-Content-SHA256"] = file.Sha256;
                httpContext.Response.Headers["Cache-Control"] = "no-store";
                return Results.File(file.Content, file.ContentType, file.FileName);
            })
            .RequireRateLimiting("write");

        publicApi.MapGet(
            "/operations/events",
            async (
                HttpContext httpContext,
                M1PlatformService service,
                CancellationToken cancellationToken) =>
            {
                httpContext.Response.ContentType = "text/event-stream";
                for (var index = 0; index < 20 && !cancellationToken.IsCancellationRequested; index++)
                {
                    var jobs = await service.ListJobsAsync(20, cancellationToken);
                    await httpContext.Response.WriteAsync(
                        $"event: snapshot\ndata: {JsonSerializer.Serialize(jobs)}\n\n",
                        cancellationToken);
                    await httpContext.Response.Body.FlushAsync(cancellationToken);
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                }
            });
    }

    /// <summary>Leest het ondersteunde `correlationId:`-filter uit een queryparameter.</summary>
    private static string? ParseCorrelationFilter(string? filter)
    {
        const string prefix = "correlationId:";
        return filter is not null && filter.StartsWith(prefix, StringComparison.Ordinal)
            ? filter[prefix.Length..]
            : null;
    }
}
