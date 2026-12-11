using System.Security.Cryptography;
using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed record ProviderDefinition(
    string Code,
    string DisplayName,
    string Version,
    bool SupportsInteractiveConnect,
    bool SupportsInventory,
    bool Experimental);

public sealed record ProviderObservedState(
    string Scenario,
    IReadOnlyList<string> GrantedPermissions,
    IReadOnlyList<string> DirectoryRoles,
    IReadOnlyList<string> Licenses,
    bool LiveWritesEnabled);

public sealed record ProviderDiagnosticResult(
    string Status,
    string Version,
    ProviderObservedState ObservedState,
    IReadOnlyList<string> Diagnostics,
    DateTimeOffset CheckedAt);

public sealed record ProviderAdapterContext(
    Guid TenantId,
    Guid ActorId,
    string ExternalTenantId,
    ProviderConnection Connection,
    ProviderSessionRecord? Session);

public sealed record ProviderInventoryRequest(
    string Mode,
    string Scope,
    string? Cursor,
    string? Continuation,
    int Attempt);

public sealed record ProviderInventoryObject(
    string ExternalId,
    string ObjectType,
    string DisplayName,
    string? CanonicalName,
    string Status,
    string SourceOfAuthority,
    string? Risk,
    string? Health,
    bool AccountEnabled,
    bool IsPrivileged,
    IReadOnlyDictionary<string, object?> Properties,
    long ProviderVersion,
    bool Removed = false,
    string CollectionMethod = "inventory",
    IReadOnlyDictionary<string, string>? Coverage = null,
    IReadOnlyList<ProviderInventoryRelationship>? Relationships = null);

public sealed record ProviderInventoryRelationship(
    string SourceExternalId,
    string SourceObjectType,
    string TargetExternalId,
    string TargetObjectType,
    string RelationshipType,
    string ProjectionType,
    string Coverage,
    string? CoverageReason,
    IReadOnlyDictionary<string, object?> Properties);

public sealed record ProviderInventoryPage(
    IReadOnlyList<ProviderInventoryObject> Items,
    string? NextContinuation,
    string? DeltaCursor,
    NormalizedProviderError? Error,
    bool CursorInvalid,
    bool Completed);

public sealed record NormalizedProviderError(
    string Category,
    string Code,
    string SafeMessage,
    bool Retryable,
    int? RetryAfterSeconds,
    string? ProviderCode,
    string? TechnicalReference);

public interface IProviderAdapter
{
    ProviderDefinition Definition { get; }

    Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken);

    Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken);
}

public sealed record ProviderIdentityActionRequest(
    string ActionCode,
    string TargetExternalId,
    string TargetObjectType,
    IReadOnlyDictionary<string, object?> Parameters,
    long ExpectedProviderVersion,
    string IdempotencyKey);

public sealed record ProviderIdentityActionResult(
    string Status,
    ProviderInventoryObject Target,
    IReadOnlyList<ProviderInventoryRelationship> Relationships,
    IReadOnlyList<string> ProviderRequestIds,
    string ValidationState,
    string ValidationExplanation,
    ProviderLicenseSnapshot? Licensing = null);

public sealed record ProviderIdentityActionValidationRequest(
    ProviderIdentityActionRequest Action,
    DateTimeOffset AcceptedAt,
    DateTimeOffset DeadlineAt,
    DateTimeOffset ObservedAt,
    int Attempt);

public sealed record ProviderIdentityActionValidationResult(
    string State,
    string Code,
    string Explanation,
    ProviderInventoryObject? Target = null,
    IReadOnlyList<ProviderInventoryRelationship>? Relationships = null,
    ProviderLicenseSnapshot? Licensing = null,
    int? RetryAfterSeconds = null);

public sealed class ProviderIdentityActionException(
    string code,
    string safeMessage,
    bool retryable = false,
    int? retryAfterSeconds = null) : Exception(safeMessage)
{
    public string Code { get; } = code;
    public string SafeMessage { get; } = safeMessage;
    public bool Retryable { get; } = retryable;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

public interface IIdentityProviderAdapter : IProviderAdapter
{
    Task<ProviderInventoryObject?> RefreshObjectAsync(
        ProviderAdapterContext context,
        string externalId,
        string objectType,
        CancellationToken cancellationToken);

    Task<ProviderIdentityActionResult> ExecuteIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken);

    Task<ProviderIdentityActionValidationResult> ValidateIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionValidationRequest request,
        CancellationToken cancellationToken) =>
        ProviderIdentityActionValidation.ReadbackAsync(
            this,
            context,
            request,
            cancellationToken);
}

public interface IProviderRegistry
{
    IReadOnlyList<ProviderDefinition> Definitions { get; }
    IProviderAdapter GetRequired(string providerCode);
}

public sealed record ProviderAuthorizationStart(
    string State,
    string FlowType,
    string AuthorizationUrl,
    byte[]? EncryptedTransientState,
    string? KeyId,
    DateTimeOffset ExpiresAt);

public sealed record ProviderAuthorizationCompletion(
    string AccountSubject,
    string? AccountUsername,
    string TenantId,
    IReadOnlyList<string> GrantedScopes,
    IReadOnlyList<string> ObservedRoles,
    bool LiveWritesEnabled,
    DateTimeOffset ExpiresAt,
    byte[]? EncryptedTokenCache,
    string? KeyId,
    IReadOnlyList<string> Diagnostics);

public sealed class ProviderAuthenticationException(
    string code,
    string safeMessage,
    string connectionStatus = "unavailable") : Exception(safeMessage)
{
    public string Code { get; } = code;
    public string SafeMessage { get; } = safeMessage;
    public string ConnectionStatus { get; } = connectionStatus;
}

public interface IGraphAuthorizationClient
{
    Task<ProviderAuthorizationStart> StartAsync(
        Tenant tenant,
        ActorContext actor,
        ProviderConnection connection,
        IReadOnlyList<string> requestedCapabilityGroups,
        string returnUrl,
        CancellationToken cancellationToken);

    Task<ProviderAuthorizationCompletion> CompleteAsync(
        Tenant tenant,
        ActorContext actor,
        ProviderConnection connection,
        ProviderAuthFlow flow,
        string authorizationCode,
        CancellationToken cancellationToken);
}

public interface IGraphTokenProvider
{
    Task<string> AcquireAccessTokenAsync(
        ProviderAdapterContext context,
        IReadOnlyList<string> scopes,
        CancellationToken cancellationToken);
}

public interface IExchangeAuthorizationClient
{
    Task<ProviderAuthorizationStart> StartAsync(
        Tenant tenant,
        ActorContext actor,
        ProviderConnection connection,
        IReadOnlyList<string> requestedCapabilityGroups,
        string returnUrl,
        CancellationToken cancellationToken);

    Task<ProviderAuthorizationCompletion> CompleteAsync(
        Tenant tenant,
        ActorContext actor,
        ProviderConnection connection,
        ProviderAuthFlow flow,
        string authorizationCode,
        CancellationToken cancellationToken);
}

public interface IExchangeTokenProvider
{
    Task<string> AcquireAccessTokenAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken);
}

public interface IExchangeProviderAdapter : IIdentityProviderAdapter;

public interface IAzureAuthorizationClient
{
    Task<ProviderAuthorizationStart> StartAsync(
        Tenant tenant,
        ActorContext actor,
        ProviderConnection connection,
        IReadOnlyList<string> requestedCapabilityGroups,
        string returnUrl,
        CancellationToken cancellationToken);

    Task<ProviderAuthorizationCompletion> CompleteAsync(
        Tenant tenant,
        ActorContext actor,
        ProviderConnection connection,
        ProviderAuthFlow flow,
        string authorizationCode,
        CancellationToken cancellationToken);
}

public interface IAzureTokenProvider
{
    Task<string> AcquireAccessTokenAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken);
}

public interface IAzureProviderAdapter : IIdentityProviderAdapter;

public sealed record ProviderConnectionUpdate(
    string AuthMode,
    string Status,
    string ConfigurationJson,
    string HealthJson,
    string ModuleOrApiVersionsJson,
    DateTimeOffset? LastHealthAt,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset UpdatedAt);

public sealed record InventoryScopeHealthUpdate(
    string ConnectivityStatus,
    string HealthStatus,
    string Diagnostic);

public static class InventoryRunDurabilityPolicy
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan MinimumBackoff = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaximumBackoff = TimeSpan.FromMinutes(5);
    public const int MaximumAttempts = 4;

    public static DateTimeOffset NextAttemptAt(
        Guid runId,
        int attempt,
        DateTimeOffset now,
        int? retryAfterSeconds = null)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 8);
        var exponentialMilliseconds = Math.Min(
            MinimumBackoff.TotalMilliseconds * Math.Pow(2, exponent),
            MaximumBackoff.TotalMilliseconds);
        var providerMilliseconds = retryAfterSeconds is > 0
            ? Math.Min(TimeSpan.FromSeconds(retryAfterSeconds.Value).TotalMilliseconds, MaximumBackoff.TotalMilliseconds)
            : 0;
        Span<byte> source = stackalloc byte[20];
        runId.TryWriteBytes(source);
        BitConverter.TryWriteBytes(source[16..], attempt);
        var hash = SHA256.HashData(source);
        var jitterMilliseconds = BitConverter.ToUInt16(hash, 0) % 1000;
        var delayMilliseconds = Math.Min(
            Math.Max(exponentialMilliseconds, providerMilliseconds) + jitterMilliseconds,
            MaximumBackoff.TotalMilliseconds);
        return now.AddMilliseconds(delayMilliseconds);
    }
}

public interface IProviderFoundationStore
{
    Task<IReadOnlyList<string>> GetTenantActionScopesAsync(
        Guid tenantId,
        Guid actorId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ProviderConnection>> ListProviderConnectionsAsync(
        Guid tenantId,
        CancellationToken cancellationToken);

    Task<ProviderConnection?> GetProviderConnectionAsync(
        Guid tenantId,
        string providerCode,
        CancellationToken cancellationToken);

    Task<ProviderSessionRecord?> GetProviderSessionAsync(
        Guid tenantId,
        Guid providerConnectionId,
        Guid actorId,
        CancellationToken cancellationToken);

    Task<ProviderAuthFlow?> GetProviderAuthFlowByStateHashAsync(
        Guid tenantId,
        Guid actorId,
        string stateHash,
        CancellationToken cancellationToken);

    Task StartProviderAuthFlowAsync(
        Guid tenantId,
        Guid connectionId,
        ProviderAuthFlow flow,
        ProviderConnectionUpdate connectionUpdate,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);

    Task CompleteProviderAuthFlowAsync(
        Guid tenantId,
        Guid connectionId,
        ProviderAuthFlow flow,
        ProviderSessionRecord session,
        ProviderConnectionUpdate connectionUpdate,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);

    Task FailProviderAuthFlowAsync(
        Guid tenantId,
        Guid connectionId,
        ProviderAuthFlow flow,
        ProviderConnectionUpdate connectionUpdate,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);

    Task UpdateProviderConnectionAsync(
        Guid tenantId,
        Guid connectionId,
        ProviderConnectionUpdate connectionUpdate,
        AuditEvent? auditEvent,
        CancellationToken cancellationToken);

    Task DisconnectProviderAsync(
        Guid tenantId,
        Guid connectionId,
        Guid actorId,
        ProviderConnectionUpdate connectionUpdate,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);

    Task ReplaceCapabilitiesAsync(
        Guid tenantId,
        Guid actorId,
        IReadOnlyList<CapabilityEvidence> capabilities,
        CancellationToken cancellationToken);

    Task<bool> HasManagedObjectsAsync(
        Guid tenantId,
        string providerCode,
        CancellationToken cancellationToken);

    Task<bool> HasCachedCapabilityDataAsync(
        Guid tenantId,
        string providerCode,
        string capabilityCode,
        CancellationToken cancellationToken);
}

public interface IInventoryRunStore
{
    Task<InventorySyncRun?> FindActiveSyncRunAsync(
        Guid tenantId,
        string providerCode,
        string scope,
        CancellationToken cancellationToken);

    Task AddSyncRunAsync(
        InventorySyncRun run,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);

    Task<InventorySyncRun?> GetSyncRunAsync(
        Guid tenantId,
        Guid runId,
        CancellationToken cancellationToken);

    Task<InventorySyncRun?> GetLatestSyncRunAsync(
        Guid tenantId,
        string providerCode,
        CancellationToken cancellationToken);

    Task RequestSyncRunCancellationAsync(
        Guid tenantId,
        Guid runId,
        DateTimeOffset requestedAt,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);

    Task<InventorySyncRun?> ClaimNextSyncRunAsync(
        string leaseOwner,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task HeartbeatSyncRunLeaseAsync(
        InventorySyncRun run,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task<bool> IsCancellationRequestedAsync(
        Guid tenantId,
        Guid runId,
        CancellationToken cancellationToken);

    Task<int> ReconcileExpiredSyncRunsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task<bool> RequeueSyncRunAsync(
        InventorySyncRun run,
        IReadOnlyDictionary<string, int> counts,
        IReadOnlyList<NormalizedProviderError> errors,
        DateTimeOffset now,
        DateTimeOffset nextAttemptAt,
        InventoryScopeHealthUpdate scopeHealth,
        CancellationToken cancellationToken);

    Task<bool> FinalizeSyncRunAsync(
        InventorySyncRun run,
        string status,
        IReadOnlyDictionary<string, int> counts,
        IReadOnlyList<NormalizedProviderError> errors,
        DateTimeOffset now,
        InventoryScopeHealthUpdate? scopeHealth,
        AuditEvent auditEvent,
        CancellationToken cancellationToken);

    Task UpsertInventoryPageAsync(
        InventorySyncRun run,
        IReadOnlyList<ProviderInventoryObject> items,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task<DeltaCursor?> GetDeltaCursorAsync(
        Guid tenantId,
        string providerCode,
        string scope,
        CancellationToken cancellationToken);

    Task UpsertDeltaCursorAsync(
        InventorySyncRun run,
        DeltaCursor cursor,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task InvalidateDeltaCursorAsync(
        InventorySyncRun run,
        DateTimeOffset now,
        CancellationToken cancellationToken);
}

public interface ISecretProtector
{
    string CurrentKeyId { get; }
    byte[] Protect(string purpose, ReadOnlySpan<byte> plaintext);
    byte[] Unprotect(string purpose, ReadOnlySpan<byte> protectedPayload, string keyId);
}

public interface ICapabilityRefreshService
{
    Task<IReadOnlyList<CapabilityEvidence>> RefreshAsync(
        Guid tenantId,
        Guid actorId,
        IReadOnlyList<string> platformRoles,
        string mode,
        CancellationToken cancellationToken);
}

public sealed record LiveWriteAllowlistEntry(
    string ActionCode,
    string TargetType,
    string TargetId,
    string TargetName,
    string? ExpectedBeforeHash);

public sealed record LiveWriteControlSnapshot(
    bool EnforcementEnabled,
    bool Configured,
    string Status,
    string? TenantId,
    string TestObjectPrefix,
    bool ReadOnly,
    bool WritesAuthorized,
    DateTimeOffset? WindowStartsAt,
    DateTimeOffset? WindowEndsAt,
    IReadOnlyList<LiveWriteAllowlistEntry> Allowlist,
    IReadOnlyList<string> Diagnostics);

public interface ILiveWriteControlReader
{
    Task<LiveWriteControlSnapshot> ReadAsync(CancellationToken cancellationToken);
}

public interface IWriteReadinessService
{
    Task<WriteReadinessDto> GetAsync(CancellationToken cancellationToken);

    Task EnsurePreviewAllowedAsync(
        ActionPreviewRequest request,
        CancellationToken cancellationToken);

    Task EnsureExecutionAllowedAsync(
        ActionPreview preview,
        CancellationToken cancellationToken);
}
