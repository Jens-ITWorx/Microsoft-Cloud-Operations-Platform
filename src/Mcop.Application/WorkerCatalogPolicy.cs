using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public static class WorkerCatalogPolicy
{
    private static readonly HashSet<(string Code, int Version, string Provider)> AllowedOperations =
    [
        (
            McopConstants.MockDisableUserOperationCode,
            McopConstants.MockDisableUserOperationVersion,
            "mock")
    ];

    public static bool IsAllowed(IReadOnlyList<SupportedOperationDto> operations) =>
        operations.Count > 0
        && operations.All(operation =>
            AllowedOperations.Contains((operation.Code, operation.Version, operation.Provider)));
}
