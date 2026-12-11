namespace Mcop.Domain;

public sealed class PlatformSetupState
{
    public Guid Id { get; set; }
    public required string State { get; set; }
    public required string Profile { get; set; }
    public required string AuthenticationMode { get; set; }
    public required string ConfigurationJson { get; set; }
    public Guid? TenantId { get; set; }
    public Guid? BootstrapActorId { get; set; }
    public Guid? InitialSyncRunId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public long RowVersion { get; set; }
}

public sealed class LocalPlatformCredential
{
    public Guid Id { get; set; }
    public Guid ActorId { get; set; }
    public required string NormalizedEmail { get; set; }
    public required string PasswordHash { get; set; }
    public int FailedAttempts { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public bool RecoveryOnly { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}

public sealed class PlatformSessionRecord
{
    public Guid Id { get; set; }
    public Guid ActorId { get; set; }
    public Guid TenantId { get; set; }
    public required string AuthenticationMethod { get; set; }
    public required string SessionHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset IdleExpiresAt { get; set; }
    public DateTimeOffset AbsoluteExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public long TenantContextVersion { get; set; }
    public DateTimeOffset? TenantSwitchedAt { get; set; }
}

public sealed class Tenant
{
    public Guid Id { get; set; }
    public required string ExternalTenantId { get; set; }
    public required string DisplayName { get; set; }
    public required string PrimaryDomain { get; set; }
    public required string Environment { get; set; }
    public required string Mode { get; set; }
    public required string Cloud { get; set; }
    public string Status { get; set; } = "active";
    public string EncryptionContextId { get; set; } = "tenant-default";
    public string DataResidency { get; set; } = "tenant-cloud";
    public DateTimeOffset CreatedAt { get; set; }
    public long ConcurrencyVersion { get; set; }
}

public sealed class TenantAccessGrant
{
    public Guid Id { get; set; }
    public Guid ActorId { get; set; }
    public Guid TenantId { get; set; }
    public required string Status { get; set; }
    public required string DelegationModel { get; set; }
    public required string DomainScopesJson { get; set; }
    public required string ActionScopesJson { get; set; }
    public required string ResourceScopesJson { get; set; }
    public string? RelationshipReference { get; set; }
    public DateTimeOffset? CustomerApprovedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class DelegatedAdminRelationship
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Model { get; set; }
    public required string ExternalRelationshipId { get; set; }
    public required string ManagingTenantReference { get; set; }
    public required string Status { get; set; }
    public required string RoleScopesJson { get; set; }
    public required string ResourceScopesJson { get; set; }
    public DateTimeOffset? CustomerApprovedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset LastVerifiedAt { get; set; }
}

public sealed class WorkerZone
{
    public required string Code { get; set; }
    public required string DisplayName { get; set; }
    public required string ZoneType { get; set; }
    public required string Status { get; set; }
    public required string NetworkBoundary { get; set; }
    public required string TrustPolicyJson { get; set; }
}

public sealed class WorkerTenantAssignment
{
    public Guid Id { get; set; }
    public required string WorkerId { get; set; }
    public Guid TenantId { get; set; }
    public required string ZoneCode { get; set; }
    public required string ProviderCode { get; set; }
    public required string OperationsJson { get; set; }
    public bool Active { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class HybridDirectoryProfile
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string WorkerZoneCode { get; set; }
    public required string ForestName { get; set; }
    public required string DomainName { get; set; }
    public required string ConnectorType { get; set; }
    public required string Status { get; set; }
    public required string DiagnosticsJson { get; set; }
    public DateTimeOffset? LastSuccessfulSyncAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class PlatformUser
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string DisplayName { get; set; }
    public required string Email { get; set; }
    public required string DirectoryExternalId { get; set; }
    public required string RolesJson { get; set; }
}

public sealed class CapabilityEvidence
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? ProviderConnectionId { get; set; }
    public Guid ActorId { get; set; }
    public required string Code { get; set; }
    public required string Provider { get; set; }
    public required string Availability { get; set; }
    public string? ReasonCode { get; set; }
    public string? Explanation { get; set; }
    public required string RequiredConditionsJson { get; set; }
    public required string ObservedConditionsJson { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
    public DateTimeOffset? ValidUntil { get; set; }
}

public sealed class ProviderConnection
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string ProviderCode { get; set; }
    public required string AuthMode { get; set; }
    public required string Status { get; set; }
    public required string ConfigurationJson { get; set; }
    public required string HealthJson { get; set; }
    public required string ModuleOrApiVersionsJson { get; set; }
    public DateTimeOffset? LastHealthAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ProviderAuthFlow
{
    public Guid Id { get; set; }
    public Guid ProviderConnectionId { get; set; }
    public Guid ActorId { get; set; }
    public required string FlowType { get; set; }
    public required string StateHash { get; set; }
    public byte[]? EncryptedTransientState { get; set; }
    public string? KeyId { get; set; }
    public required string Status { get; set; }
    public string? RedirectPath { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class ProviderSessionRecord
{
    public Guid Id { get; set; }
    public Guid ProviderConnectionId { get; set; }
    public Guid? ActorId { get; set; }
    public string? AccountSubject { get; set; }
    public required string ResourceAudience { get; set; }
    public required string GrantedScopesJson { get; set; }
    public required string ObservedRolesJson { get; set; }
    public byte[]? EncryptedTokenCache { get; set; }
    public string? CredentialReference { get; set; }
    public string? KeyId { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class InventorySyncRun
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string ProviderCode { get; set; }
    public required string Scope { get; set; }
    public required string Mode { get; set; }
    public required string Status { get; set; }
    public Guid? RequestedBy { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public required string CountsJson { get; set; }
    public required string ErrorsJson { get; set; }
    public required string CorrelationId { get; set; }
    public int Attempt { get; set; }
    public Guid? RetryOfRunId { get; set; }
    public DateTimeOffset? CancellationRequestedAt { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public Guid? LeaseId { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseAcquiredAt { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
}

public sealed class ProviderInventoryScopeHealth
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ProviderConnectionId { get; set; }
    public required string ProviderCode { get; set; }
    public required string Scope { get; set; }
    public required string ConnectivityStatus { get; set; }
    public required string HealthStatus { get; set; }
    public required string DiagnosticsJson { get; set; }
    public Guid LastRunId { get; set; }
    public DateTimeOffset LastCheckedAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public DateTimeOffset? LastFailureAt { get; set; }
    public long RowVersion { get; set; }
}

public sealed class DeltaCursor
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string ProviderCode { get; set; }
    public required string Scope { get; set; }
    public required byte[] EncryptedCursor { get; set; }
    public required string KeyId { get; set; }
    public string? ProviderVersion { get; set; }
    public DateTimeOffset ObtainedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset? InvalidatedAt { get; set; }
}

public sealed class ManagedObject
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string ProviderCode { get; set; }
    public required string ExternalId { get; set; }
    public required string ObjectType { get; set; }
    public required string DisplayName { get; set; }
    public string? CanonicalName { get; set; }
    public string SearchDocument { get; private set; } = string.Empty;
    public required string Status { get; set; }
    public required string SourceOfAuthority { get; set; }
    public string? Risk { get; set; }
    public string? Health { get; set; }
    public bool AccountEnabled { get; set; }
    public bool IsPrivileged { get; set; }
    public required string PropertiesJson { get; set; }
    public long ProviderVersion { get; set; }
    public long InventoryVersion { get; set; }
    public Guid? LastSyncRunId { get; set; }
    public string CollectionMethod { get; set; } = "inventory";
    public string CoverageJson { get; set; } = "{}";
    public DateTimeOffset CollectedAt { get; set; }
    public DateTimeOffset FreshUntil { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class ManagedRelationship
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string ProviderCode { get; set; }
    public Guid SourceObjectId { get; set; }
    public Guid TargetObjectId { get; set; }
    public required string RelationshipType { get; set; }
    public required string ProjectionType { get; set; }
    public required string Coverage { get; set; }
    public string? CoverageReason { get; set; }
    public required string PropertiesJson { get; set; }
    public Guid? LastSyncRunId { get; set; }
    public DateTimeOffset CollectedAt { get; set; }
    public DateTimeOffset FreshUntil { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class MockProviderUser
{
    public Guid ObjectId { get; set; }
    public Guid TenantId { get; set; }
    public required string ExternalId { get; set; }
    public bool AccountEnabled { get; set; }
    public string? UsageLocation { get; set; }
    public string? Department { get; set; }
    public string? JobTitle { get; set; }
    public string? OfficeLocation { get; set; }
    public Guid? ManagerObjectId { get; set; }
    public required string SourceOfAuthority { get; set; }
    public long Version { get; set; }
    public DateTimeOffset LastChangedAt { get; set; }
}

public sealed class MockProviderGroup
{
    public Guid ObjectId { get; set; }
    public Guid TenantId { get; set; }
    public required string ExternalId { get; set; }
    public required string GroupKind { get; set; }
    public required string MembershipType { get; set; }
    public required string SourceOfAuthority { get; set; }
    public bool MailEnabled { get; set; }
    public bool SecurityEnabled { get; set; }
    public bool ReadOnly { get; set; }
    public long Version { get; set; }
    public DateTimeOffset LastChangedAt { get; set; }
}

public sealed class MockProviderMembership
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid GroupObjectId { get; set; }
    public Guid MemberObjectId { get; set; }
    public bool Direct { get; set; }
    public long Version { get; set; }
    public DateTimeOffset LastChangedAt { get; set; }
}

public sealed class LicenseSkuInventory
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string ProviderCode { get; set; }
    public required string ExternalSkuId { get; set; }
    public required string SkuPartNumber { get; set; }
    public required string CapabilityStatus { get; set; }
    public required string AppliesTo { get; set; }
    public int EnabledUnits { get; set; }
    public int WarningUnits { get; set; }
    public int SuspendedUnits { get; set; }
    public int LockedOutUnits { get; set; }
    public int ConsumedUnits { get; set; }
    public required string ServicePlansJson { get; set; }
    public long ProviderVersion { get; set; }
    public long InventoryVersion { get; set; }
    public Guid? LastSyncRunId { get; set; }
    public DateTimeOffset CollectedAt { get; set; }
    public DateTimeOffset FreshUntil { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class UserLicenseAssignment
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string ProviderCode { get; set; }
    public Guid UserObjectId { get; set; }
    public required string ExternalSkuId { get; set; }
    public bool IsDirect { get; set; }
    public Guid? AssignedByGroupObjectId { get; set; }
    public string? AssignedByGroupExternalId { get; set; }
    public required string DisabledPlanIdsJson { get; set; }
    public required string AssignmentState { get; set; }
    public string? AssignmentError { get; set; }
    public required string ServicePlanStatusesJson { get; set; }
    public long ProviderVersion { get; set; }
    public long InventoryVersion { get; set; }
    public Guid? LastSyncRunId { get; set; }
    public DateTimeOffset CollectedAt { get; set; }
    public DateTimeOffset FreshUntil { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class MockProviderLicenseSku
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string ExternalSkuId { get; set; }
    public required string SkuPartNumber { get; set; }
    public required string CapabilityStatus { get; set; }
    public required string AppliesTo { get; set; }
    public int EnabledUnits { get; set; }
    public int WarningUnits { get; set; }
    public int SuspendedUnits { get; set; }
    public int LockedOutUnits { get; set; }
    public required string ServicePlansJson { get; set; }
    public long Version { get; set; }
    public DateTimeOffset LastChangedAt { get; set; }
}

public sealed class MockProviderLicenseAssignment
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid UserObjectId { get; set; }
    public required string ExternalSkuId { get; set; }
    public bool IsDirect { get; set; }
    public Guid? AssignedByGroupObjectId { get; set; }
    public required string DisabledPlanIdsJson { get; set; }
    public required string AssignmentState { get; set; }
    public string? AssignmentError { get; set; }
    public required string ServicePlanStatusesJson { get; set; }
    public long Version { get; set; }
    public DateTimeOffset LastChangedAt { get; set; }
}

public sealed class MockProviderMailbox
{
    public Guid ObjectId { get; set; }
    public Guid TenantId { get; set; }
    public required string ExternalId { get; set; }
    public required string StateJson { get; set; }
    public required string DelegationsJson { get; set; }
    public long Version { get; set; }
    public DateTimeOffset LastChangedAt { get; set; }
}

public sealed class MockProviderAzureResource
{
    public Guid ObjectId { get; set; }
    public Guid TenantId { get; set; }
    public required string ExternalId { get; set; }
    public required string ObjectType { get; set; }
    public required string StateJson { get; set; }
    public long Version { get; set; }
    public DateTimeOffset LastChangedAt { get; set; }
}

public sealed class BulkLicenseRun
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public required string Status { get; set; }
    public required string SourceName { get; set; }
    public required string SourceHash { get; set; }
    public required string MappingJson { get; set; }
    public required string OptionsJson { get; set; }
    public string? PreviewFingerprint { get; set; }
    public required string CountsJson { get; set; }
    public int NextRowNumber { get; set; }
    public int CanarySize { get; set; }
    public int ChunkSize { get; set; }
    public int StopFailureThreshold { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ExecutionRequestedAt { get; set; }
    public DateTimeOffset? CancellationRequestedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public required string CorrelationId { get; set; }
}

public sealed class BulkLicenseRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid BulkRunId { get; set; }
    public int RowNumber { get; set; }
    public required string InputJson { get; set; }
    public required string Operation { get; set; }
    public string? ExternalSkuId { get; set; }
    public required string DisabledPlanIdsJson { get; set; }
    public Guid? TargetObjectId { get; set; }
    public bool Included { get; set; }
    public required string CurrentStateJson { get; set; }
    public required string ProposedStateJson { get; set; }
    public required string ImpactJson { get; set; }
    public required string WarningsJson { get; set; }
    public required string BlockersJson { get; set; }
    public required string Fingerprint { get; set; }
    public required string Status { get; set; }
    public Guid? ActionPreviewId { get; set; }
    public Guid? ActionRunId { get; set; }
    public string? ResultCode { get; set; }
    public string? ResultMessage { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ProtectedObject
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ObjectId { get; set; }
    public required string ProtectionLevel { get; set; }
    public required string Reason { get; set; }
    public required string BlockedActionsJson { get; set; }
    public bool Immutable { get; set; }
}

public sealed class ActionPreview
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public Guid TargetId { get; set; }
    public required string ActionCode { get; set; }
    public int ActionVersion { get; set; }
    public required string ParametersJson { get; set; }
    public required string TargetSnapshotJson { get; set; }
    public required string CurrentStateJson { get; set; }
    public required string ProposedStateJson { get; set; }
    public required string ImpactJson { get; set; }
    public required string GuardrailsJson { get; set; }
    public required string Risk { get; set; }
    public required string Reversibility { get; set; }
    public required string ConfirmationJson { get; set; }
    public required string Fingerprint { get; set; }
    public required string Status { get; set; }
    public long ProviderVersion { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class ActionConfirmation
{
    public Guid Id { get; set; }
    public Guid PreviewId { get; set; }
    public Guid ActorId { get; set; }
    public required string Level { get; set; }
    public required string EvidenceJson { get; set; }
    public DateTimeOffset ConfirmedAt { get; set; }
}

public sealed class ActionRun
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid PreviewId { get; set; }
    public Guid ActorId { get; set; }
    public Guid TargetId { get; set; }
    public required string ActionCode { get; set; }
    public int ActionVersion { get; set; }
    public required string Status { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string IntentHash { get; set; }
    public required string CorrelationId { get; set; }
    public required string TargetResultsJson { get; set; }
    public required string ValidationJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class Job
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActionRunId { get; set; }
    public required string JobType { get; set; }
    public required string Status { get; set; }
    public required string Provider { get; set; }
    public required string OperationCode { get; set; }
    public int OperationVersion { get; set; }
    public required string ParametersJson { get; set; }
    public required string IdempotencyKey { get; set; }
    public int Attempts { get; set; }
    public required string ProgressJson { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? LeaseId { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public DateTimeOffset? ProviderAcceptedAt { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? ValidationDeadlineAt { get; set; }
    public int ValidationAttempts { get; set; }
    public string? ExecutionGrantHash { get; set; }
    public string? WorkerId { get; set; }
}

public sealed class JobEvent
{
    public Guid Id { get; set; }
    public Guid JobId { get; set; }
    public int Sequence { get; set; }
    public required string Kind { get; set; }
    public required string PayloadJson { get; set; }
    public required string PayloadHash { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

public sealed class AuditEvent
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public long Sequence { get; set; }
    public Guid? ActorId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public required string EventType { get; set; }
    public string? TargetType { get; set; }
    public string? TargetId { get; set; }
    public required string CorrelationId { get; set; }
    public required string Classification { get; set; }
    public required string Summary { get; set; }
    public required string PayloadJson { get; set; }
    public required string PayloadHash { get; set; }
}

public sealed class ChangeRecord
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public Guid ActionRunId { get; set; }
    public Guid TargetObjectId { get; set; }
    public required string ActionCode { get; set; }
    public required string Risk { get; set; }
    public required string BeforeStateJson { get; set; }
    public required string ProposedStateJson { get; set; }
    public required string AfterStateJson { get; set; }
    public required string ExecutionResult { get; set; }
    public required string ValidationResult { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class WorkerInstance
{
    public required string WorkerId { get; set; }
    public Guid InstanceId { get; set; }
    public required string Status { get; set; }
    public required string ImageDigest { get; set; }
    public required string CatalogHash { get; set; }
    public required string ModuleLockHash { get; set; }
    public required string OperationsJson { get; set; }
    public int FreeSlots { get; set; }
    public DateTimeOffset LastHeartbeatAt { get; set; }
}

public sealed class WorkerNonce
{
    public required string Nonce { get; set; }
    public required string WorkerId { get; set; }
    public DateTimeOffset UsedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
