using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Api.Endpoints;

/// <summary>Actiedefinities, previews en uitvoeringsruns.</summary>
internal static class ActionEndpoints
{
    public static void MapActionEndpoints(this RouteGroupBuilder publicApi)
    {
        publicApi.MapGet(
            "/action-definitions",
            (ActionDispatchService service, CancellationToken cancellationToken) =>
                service.ListAsync(cancellationToken));

        publicApi.MapPost(
            "/actions/preview",
            (
                ActionPreviewRequest request,
                HttpContext httpContext,
                ActionDispatchService service,
                CancellationToken cancellationToken) =>
                service.PreviewAsync(
                    request,
                    httpContext.GetCorrelationId(),
                    cancellationToken))
            .RequireRateLimiting("write")
            .AllowDemoSafeMutation("Maakt uitsluitend een veilige, niet-uitvoerbare actiepreview.");

        publicApi.MapPost(
            "/action-runs",
            async (
                ActionRunCreate request,
                HttpContext httpContext,
                ActionDispatchService service,
                CancellationToken cancellationToken) =>
            {
                var key = httpContext.Request.Headers["Idempotency-Key"].ToString();
                var result = await service.ExecuteAsync(request, key, cancellationToken);
                return Results.Accepted($"/api/v1/action-runs/{result.Id:D}", result);
            })
            .RequireRateLimiting("write");

        publicApi.MapPost(
                "/action-runs/{id:guid}/cancel",
                async (
                    Guid id,
                    HttpContext httpContext,
                    M1PlatformService service,
                    CancellationToken cancellationToken) =>
                {
                    var operation = await service.CancelActionRunAsync(
                        id,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Accepted(operation.StatusUrl, operation);
                })
            .RequireRateLimiting("write")
            .DenyDemoMutation("Annulering wijzigt de uitvoeringsstatus van een gedeelde actierun.");

        publicApi.MapPost(
                "/action-runs/{id:guid}/retry-validation",
                async (
                    Guid id,
                    HttpContext httpContext,
                    M1PlatformService service,
                    CancellationToken cancellationToken) =>
                {
                    var operation = await service.RetryActionRunValidationAsync(
                        id,
                        httpContext.GetCorrelationId(),
                        cancellationToken);
                    return Results.Accepted(operation.StatusUrl, operation);
                })
            .RequireRateLimiting("write")
            .DenyDemoMutation("Heropent een uitvoeringsvenster op een gedeelde actierun.");

        publicApi.MapGet(
            "/action-runs/{id:guid}",
            (
                Guid id,
                M1PlatformService service,
                CancellationToken cancellationToken) =>
                service.GetActionRunAsync(id, cancellationToken));
    }
}
