using Mcop.Domain;

namespace Mcop.Application;

public sealed record ExchangeCommandRequest(
    string OperationCode,
    string TenantId,
    string UserPrincipalName,
    string AccessToken,
    IReadOnlyDictionary<string, object?> Parameters);

public sealed record ExchangeCommandResult(
    string Status,
    IReadOnlyList<ProviderInventoryObject> Items,
    IReadOnlyList<ProviderInventoryRelationship> Relationships,
    string? NextContinuation,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> ProviderRequestIds,
    NormalizedProviderError? Error);

public interface IExchangeCommandExecutor
{
    Task<ExchangeCommandResult> ExecuteAsync(
        ExchangeCommandRequest request,
        CancellationToken cancellationToken);
}
