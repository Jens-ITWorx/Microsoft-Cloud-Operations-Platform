using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class ActionDispatchService(
    IMcopStore coreStore,
    IIdentityStore identityStore,
    IActorContextAccessor actorAccessor,
    M3IdentityService identityService,
    M4LicensingService licensingService,
    M5ExchangeService exchangeService,
    M6AzureService azureService)
{
    public async Task<IReadOnlyList<ActionDefinitionSummaryDto>> ListAsync(
        CancellationToken cancellationToken) =>
        (await identityService.ListActionDefinitionsAsync(cancellationToken))
            .Concat(await licensingService.ListActionDefinitionsAsync(cancellationToken))
            .Concat(await exchangeService.ListActionDefinitionsAsync(cancellationToken))
            .Concat(await azureService.ListActionDefinitionsAsync(cancellationToken))
            .ToArray();

    public Task<ActionPreviewDto> PreviewAsync(
        ActionPreviewRequest request,
        string correlationId,
        CancellationToken cancellationToken) =>
        IsLicensing(request.ActionCode)
            ? licensingService.PreviewAsync(request, correlationId, cancellationToken)
            : IsExchange(request.ActionCode)
                ? exchangeService.PreviewAsync(request, correlationId, cancellationToken)
                : IsAzure(request.ActionCode)
                    ? azureService.PreviewAsync(request, correlationId, cancellationToken)
                    : identityService.PreviewAsync(request, correlationId, cancellationToken);

    public async Task<ActionRunDto> ExecuteAsync(
        ActionRunCreate request,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var session = await coreStore.GetSessionAsync(
            actorAccessor.Current.PlatformUserId,
            cancellationToken);
        var preview = await identityStore.GetActionPreviewAsync(
            session.Tenant.Id,
            request.PreviewId,
            cancellationToken);
        return preview is not null && IsLicensing(preview.ActionCode)
            ? await licensingService.ExecuteAsync(request, idempotencyKey, cancellationToken)
            : preview is not null && IsExchange(preview.ActionCode)
                ? await exchangeService.ExecuteAsync(request, idempotencyKey, cancellationToken)
                : preview is not null && IsAzure(preview.ActionCode)
                    ? await azureService.ExecuteAsync(request, idempotencyKey, cancellationToken)
                : await identityService.ExecuteAsync(request, idempotencyKey, cancellationToken);
    }

    private static bool IsLicensing(string actionCode) =>
        actionCode is McopConstants.AssignLicenseActionCode or McopConstants.RemoveLicenseActionCode;

    private static bool IsExchange(string actionCode) =>
        actionCode.StartsWith("ACT-MBX-", StringComparison.Ordinal);

    private static bool IsAzure(string actionCode) =>
        actionCode.StartsWith("ACT-AZVM-", StringComparison.Ordinal);
}
