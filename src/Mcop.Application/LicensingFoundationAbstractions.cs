using Mcop.Domain;

namespace Mcop.Application;

public sealed record ProviderLicenseServicePlan(
    string ServicePlanId,
    string ServicePlanName,
    string ProvisioningStatus,
    string AppliesTo);

public sealed record ProviderLicenseSku(
    string ExternalSkuId,
    string SkuPartNumber,
    string CapabilityStatus,
    string AppliesTo,
    int EnabledUnits,
    int WarningUnits,
    int SuspendedUnits,
    int LockedOutUnits,
    int ConsumedUnits,
    IReadOnlyList<ProviderLicenseServicePlan> ServicePlans,
    long ProviderVersion,
    bool Removed = false);

public sealed record ProviderLicenseAssignment(
    string UserExternalId,
    string ExternalSkuId,
    bool IsDirect,
    string? AssignedByGroupExternalId,
    IReadOnlyList<string> DisabledPlanIds,
    string AssignmentState,
    string? AssignmentError,
    IReadOnlyList<ProviderLicenseServicePlan> ServicePlanStatuses,
    long ProviderVersion,
    bool Removed = false);

public sealed record ProviderLicenseInventoryPage(
    IReadOnlyList<ProviderLicenseSku> Skus,
    IReadOnlyList<ProviderLicenseAssignment> Assignments,
    string? NextContinuation,
    NormalizedProviderError? Error,
    bool Completed);

public sealed record ProviderLicenseSnapshot(
    ProviderInventoryObject User,
    IReadOnlyList<ProviderLicenseSku> Skus,
    IReadOnlyList<ProviderLicenseAssignment> Assignments,
    DateTimeOffset RefreshedAt);

public interface ILicensingProviderAdapter : IIdentityProviderAdapter
{
    Task<ProviderLicenseInventoryPage> GetLicenseInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken);

    Task<ProviderLicenseSnapshot> RefreshLicensingAsync(
        ProviderAdapterContext context,
        string userExternalId,
        CancellationToken cancellationToken);
}

public sealed record LicenseInventoryData(
    IReadOnlyList<LicenseSkuInventory> Skus,
    IReadOnlyList<UserLicenseAssignment> Assignments,
    DateTimeOffset? CollectedAt,
    DateTimeOffset? FreshUntil);

public interface ILicensingStore
{
    Task<LicenseInventoryData> GetLicenseInventoryAsync(
        Guid tenantId,
        Guid? userObjectId,
        CancellationToken cancellationToken);

    Task UpsertLicenseInventoryPageAsync(
        InventorySyncRun run,
        ProviderLicenseInventoryPage page,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task UpsertLicenseSnapshotAsync(
        Guid tenantId,
        string providerCode,
        ProviderLicenseSnapshot snapshot,
        DateTimeOffset now,
        Guid? syncRunId,
        CancellationToken cancellationToken);
}

public sealed record BulkLicenseData(
    BulkLicenseRun Run,
    IReadOnlyList<BulkLicenseRow> Rows);

public sealed record BulkImportLimits(
    DateTimeOffset AppliedAt,
    DateTimeOffset RetentionCutoff,
    int MaximumActorRuns,
    int MaximumTenantRuns,
    int MaximumActorRows,
    int MaximumTenantRows);

public interface IBulkLicensingStore
{
    Task AddBulkRunAsync(
        BulkLicenseRun run,
        IReadOnlyList<BulkLicenseRow> rows,
        AuditEvent auditEvent,
        BulkImportLimits limits,
        CancellationToken cancellationToken);

    Task<BulkLicenseData?> GetBulkRunAsync(
        Guid tenantId,
        Guid runId,
        CancellationToken cancellationToken);

    Task SaveBulkRunAsync(
        BulkLicenseRun run,
        IReadOnlyList<BulkLicenseRow> rows,
        AuditEvent? auditEvent,
        CancellationToken cancellationToken);
}
