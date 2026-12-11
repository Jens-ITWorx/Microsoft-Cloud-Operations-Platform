using System.Text.Json;

namespace Mcop.Contracts;

public sealed record PageInfoDto(string? NextCursor, int Count);

public sealed record FreshnessDto(
    string State,
    DateTimeOffset? CollectedAt,
    DateTimeOffset? FreshUntil,
    string Source);

public sealed record TenantContextDto(
    Guid TenantId,
    string ExternalTenantId,
    string DisplayName,
    string PrimaryDomain,
    string Environment,
    string Mode,
    string? ActiveSubscriptionId,
    string Cloud);

public sealed record ActorDto(Guid Id, string DisplayName, string Email);

public sealed record CapabilityDto(
    string Code,
    string Provider,
    string Availability,
    string? ReasonCode,
    string? Explanation,
    IReadOnlyList<string> RequiredConditions,
    DateTimeOffset CheckedAt,
    DateTimeOffset? ValidUntil);

public sealed record ProviderHealthDto(
    string Provider,
    string Status,
    string AuthMode,
    DateTimeOffset CheckedAt,
    DateTimeOffset? LastSyncAt,
    string Version,
    IReadOnlyDictionary<string, int> CapabilitySummary,
    IReadOnlyList<string> Diagnostics);

public sealed record TenantAccessDto(
    Guid TenantId,
    string DisplayName,
    string PrimaryDomain,
    string Environment,
    string Mode,
    string Cloud,
    string Status,
    string DelegationModel,
    IReadOnlyList<string> DomainScopes,
    IReadOnlyList<string> ActionScopes,
    IReadOnlyList<string> ResourceScopes,
    DateTimeOffset? ExpiresAt,
    bool Active,
    long ProfileVersion);

/// <summary>
/// Platformbrede instellingen. Dit is een projectie op de bestaande
/// setupconfiguratie, niet een tweede opslag: dezelfde waarden blijven de enige
/// bron van waarheid.
/// </summary>
public sealed record GeneralSettingsDto(
    string DefaultMode,
    string Locale,
    string Timezone,
    int ExportRetentionMinutes,
    int AuditRetentionDays);

/// <summary>
/// Wijziging van de platformbrede instellingen. <c>Reason</c> is verplicht omdat
/// <c>DefaultMode</c> een securityrelevante waarde is en de wijziging geaudit wordt.
/// </summary>
public sealed record GeneralSettingsUpdateDto(
    string DefaultMode,
    string Locale,
    string Timezone,
    int ExportRetentionMinutes,
    int AuditRetentionDays,
    string Reason);

/// <summary>
/// Synchronisatie-instellingen. <c>Schedules</c> is een alleen-lezen projectie van
/// de operationele schedules: die worden via /operations/schedules beheerd, zodat
/// er geen tweede plek ontstaat waar dezelfde planning kan afwijken.
/// </summary>
public sealed record SyncSettingsDto(
    IReadOnlyList<SyncScheduleSummaryDto> Schedules,
    int FreshnessMinutes);

public sealed record SyncScheduleSummaryDto(
    Guid Id,
    string Name,
    string Status,
    bool Enabled,
    DateTimeOffset? NextRunAt);

public sealed record SyncSettingsUpdateDto(int FreshnessMinutes, string Reason);

public sealed record TenantProfileUpdateDto(
    string DisplayName,
    string Environment,
    long ExpectedVersion,
    string Reason);

public sealed record DelegatedAdminRelationshipDto(
    Guid TenantId,
    string Model,
    string Status,
    IReadOnlyList<string> RoleScopes,
    IReadOnlyList<string> ResourceScopes,
    DateTimeOffset? CustomerApprovedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset LastVerifiedAt);

public sealed record SovereignCloudEndpointDto(
    string Cloud,
    string AuthorityHost,
    string GraphEndpoint,
    string AzureResourceManagerEndpoint,
    bool Current,
    bool CrossCloudTokenReuseAllowed);

public sealed record WorkerTenantAssignmentDto(
    string WorkerId,
    Guid TenantId,
    string ZoneCode,
    string ZoneDisplayName,
    string ZoneType,
    string ZoneStatus,
    string NetworkBoundary,
    string ProviderCode,
    IReadOnlyList<string> Operations,
    bool Active);

public sealed record HybridDirectoryObjectDto(
    Guid Id,
    string ExternalId,
    string ObjectType,
    string DisplayName,
    string? CanonicalName,
    string SourceOfAuthority,
    string Status,
    DateTimeOffset? CollectedAt,
    DateTimeOffset? FreshUntil);

public sealed record HybridDirectoryProfileDto(
    Guid TenantId,
    string WorkerZoneCode,
    string ForestName,
    string DomainName,
    string ConnectorType,
    string Status,
    DateTimeOffset? LastSuccessfulSyncAt,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<HybridDirectoryObjectDto> Objects);

public sealed record TenancyOverviewDto(
    Guid ActiveTenantId,
    long TenantContextVersion,
    IReadOnlyList<TenantAccessDto> Tenants,
    IReadOnlyList<DelegatedAdminRelationshipDto> DelegatedRelationships,
    IReadOnlyList<SovereignCloudEndpointDto> SovereignClouds,
    IReadOnlyList<WorkerTenantAssignmentDto> WorkerAssignments,
    HybridDirectoryProfileDto? HybridDirectory,
    IReadOnlyList<string> SecurityBoundary);

public sealed record TenantSwitchRequestDto(Guid TenantId);

public sealed record TenantSwitchResultDto(
    Guid PreviousTenantId,
    Guid ActiveTenantId,
    long TenantContextVersion,
    DateTimeOffset SwitchedAt);

public sealed record TenantComparisonRequestDto(IReadOnlyList<Guid> TenantIds);

public sealed record TenantComparisonRowDto(
    Guid TenantId,
    string DisplayName,
    string Cloud,
    string Mode,
    string DelegationModel,
    int ManagedObjectCount,
    int FindingCount,
    int OpenJobCount,
    int DegradedProviderCount,
    DateTimeOffset? FreshestInventoryAt);

public sealed record TenantComparisonDto(
    IReadOnlyList<TenantComparisonRowDto> Tenants,
    DateTimeOffset GeneratedAt,
    string Scope,
    IReadOnlyList<string> Limitations);

public sealed record ProviderConnectRequest(
    string? AuthMode,
    IReadOnlyList<string>? RequestedCapabilityGroups,
    string? ReturnUrl);

public sealed record SetupStatusDto(
    string State,
    string? NextStep,
    string Profile,
    string AuthenticationMode,
    bool BootstrapTokenRequired,
    bool PlatformOidcConfigured,
    IReadOnlyList<string> CompletedSteps,
    IReadOnlyList<string> Warnings,
    bool CanComplete,
    Guid? InitialSyncRunId,
    bool DemoAvailable);

public sealed record BootstrapAdminRequestDto(
    string DisplayName,
    string Email,
    string Password,
    string? BootstrapToken);

public sealed record TenantProfileInputDto(
    string ExternalTenantId,
    string DisplayName,
    string PrimaryDomain,
    string Environment,
    string? Cloud,
    string? Language,
    string? TimeZone,
    string? PublicUrl,
    string? DefaultMode,
    int? RetentionDays,
    int? SyncCadenceMinutes);

public sealed record RecoveryLoginRequestDto(string Email, string Password);

public sealed record AuthFlowReferenceDto(
    Guid FlowId,
    string Status,
    string AuthorizationUrl,
    DateTimeOffset ExpiresAt);

public sealed record SessionContextDto(
    ActorDto Actor,
    TenantContextDto Context,
    IReadOnlyList<string> Roles,
    IReadOnlyList<CapabilityDto> Capabilities,
    bool Demo);

public sealed record OperatingModeRequest(string Mode, string? Reason);

public sealed record WriteReadinessCheckDto(
    string Code,
    string Status,
    string Explanation,
    string RecoveryAction);

public sealed record WriteAuthorizationDto(
    string ActionCode,
    string Provider,
    string TargetType,
    string TargetName,
    string TargetIdSuffix,
    string CapabilityCode,
    string CapabilityAvailability,
    string? ReasonCode,
    IReadOnlyList<string> RequiredConditions,
    IReadOnlyList<string> ObservedConditions,
    bool BeforeStateHashConfigured);

public sealed record WriteReadinessDto(
    string Status,
    string Profile,
    string Mode,
    bool TenantExecuteScope,
    bool ControlConfigured,
    string ControlStatus,
    bool TenantMatches,
    bool ReadOnly,
    bool WritesAuthorized,
    string WindowStatus,
    DateTimeOffset? WindowStartsAt,
    DateTimeOffset? WindowEndsAt,
    int AllowedTargetCount,
    IReadOnlyList<WriteReadinessCheckDto> Checks,
    IReadOnlyList<WriteAuthorizationDto> Authorizations);

public sealed record ManagedObjectSummaryDto(
    Guid Id,
    string ExternalId,
    string ObjectType,
    string DisplayName,
    string? CanonicalName,
    string Status,
    string SourceOfAuthority,
    string? Risk,
    string? Health,
    FreshnessDto Freshness);

public sealed record ManagedObjectDetailDto(
    Guid Id,
    string ExternalId,
    string ObjectType,
    string DisplayName,
    string? CanonicalName,
    string Status,
    string SourceOfAuthority,
    string? Risk,
    string? Health,
    FreshnessDto Freshness,
    IReadOnlyDictionary<string, object?> Properties,
    IReadOnlyList<CapabilityDto> Capabilities,
    IReadOnlyList<string> Warnings);

public sealed record ObjectCollectionDto(
    IReadOnlyList<ManagedObjectSummaryDto> Items,
    PageInfoDto Page,
    FreshnessDto Freshness,
    IReadOnlyList<CapabilityDto> Capabilities);

public sealed record IdentityListQueryDto(
    string? Query,
    string? Status,
    string? SourceOfAuthority,
    string? GroupKind,
    string? Sort,
    string? Cursor,
    int PageSize);

public sealed record RelationshipDto(
    Guid Id,
    Guid SourceObjectId,
    Guid TargetObjectId,
    string RelationshipType,
    string ProjectionType,
    string Coverage,
    string? CoverageReason,
    string TargetDisplayName,
    string TargetObjectType,
    FreshnessDto Freshness);

/// <summary>
/// Relaties van één object als zelfstandige projectie. Doelobjecten waarvoor de
/// actor geen leesrecht heeft blijven weg: een relatie mag geen naam of type
/// prijsgeven van een object dat de actor niet rechtstreeks mag opvragen.
/// </summary>
public sealed record RelationshipCollectionDto(
    IReadOnlyList<RelationshipDto> Items,
    PageInfoDto Page);

public sealed record IdentityObjectDetailDto(
    ManagedObjectDetailDto Object,
    IReadOnlyList<RelationshipDto> Relationships,
    IReadOnlyList<ActionDefinitionSummaryDto> Actions,
    IReadOnlyList<AuditEventDto> Activity,
    IReadOnlyList<ChangeRecordDto> Changes,
    IReadOnlyList<string> Notes,
    IReadOnlyDictionary<string, string> RelationCoverage);

public sealed record ActionDefinitionSummaryDto(
    string Code,
    int Version,
    string Name,
    string Risk,
    string Availability,
    string? UnavailableReason);

public sealed record ActionPreviewRequest(
    string ActionCode,
    int ActionVersion,
    IReadOnlyList<Guid> TargetIds,
    Dictionary<string, JsonElement> Parameters);

public sealed record ActionPreviewDto(
    Guid Id,
    string ActionCode,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> TargetSnapshot,
    IReadOnlyDictionary<string, object?> CurrentState,
    IReadOnlyDictionary<string, object?> ProposedState,
    IReadOnlyDictionary<string, object?> Impact,
    IReadOnlyDictionary<string, object?> Guardrails,
    string Risk,
    string Reversibility,
    IReadOnlyDictionary<string, object?> Confirmation,
    string Fingerprint,
    string BeforeStateHash,
    DateTimeOffset ExpiresAt,
    string Status);

public sealed record ActionRunCreate(
    Guid PreviewId,
    string Fingerprint,
    Dictionary<string, JsonElement> Confirmation);

public sealed record TargetResultDto(
    Guid TargetId,
    string Status,
    string Message,
    IReadOnlyList<string> ProviderRequestIds);

public sealed record ActionRunDto(
    Guid Id,
    string ActionCode,
    int ActionVersion,
    string Status,
    IReadOnlyList<TargetResultDto> TargetResults,
    IReadOnlyDictionary<string, object?> Validation,
    string CorrelationId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt);

public sealed record JobDto(
    Guid Id,
    string JobType,
    string Status,
    string? Provider,
    int Attempts,
    IReadOnlyDictionary<string, object?> Progress,
    DateTimeOffset CreatedAt,
    string CorrelationId);

public sealed record JobCollectionDto(IReadOnlyList<JobDto> Items, PageInfoDto Page);

public sealed record WorkerHealthDto(
    string WorkerId,
    string Status,
    DateTimeOffset LastHeartbeatAt,
    string ImageDigest,
    string CatalogHash,
    string ModuleLockHash,
    int FreeSlots);

public sealed record AuditEventDto(
    Guid Id,
    long Sequence,
    DateTimeOffset OccurredAt,
    string EventType,
    Guid? ActorId,
    string? TargetType,
    string? TargetId,
    string CorrelationId,
    string Classification,
    string Summary,
    string PayloadHash,
    string Integrity);

public sealed record AuditEventCollectionDto(
    IReadOnlyList<AuditEventDto> Items,
    PageInfoDto Page);

public sealed record ChangeRecordDto(
    Guid Id,
    string ActionCode,
    Guid TargetObjectId,
    string Risk,
    IReadOnlyDictionary<string, object?> BeforeState,
    IReadOnlyDictionary<string, object?> ProposedState,
    IReadOnlyDictionary<string, object?> AfterState,
    string ExecutionResult,
    string ValidationResult,
    string CorrelationId,
    DateTimeOffset CreatedAt);

public sealed record ChangeRecordCollectionDto(
    IReadOnlyList<ChangeRecordDto> Items,
    PageInfoDto Page);

public sealed record AuditIntegrityDto(
    string Status,
    DateTimeOffset CheckedAt,
    int CheckedCount,
    int ValidCount,
    int InvalidCount,
    int DuplicateSequenceCount,
    long? FirstSequence,
    long? LastSequence,
    IReadOnlyList<Guid> InvalidEventIds);

public sealed record OperationalJobDto(
    Guid Id,
    string SourceType,
    string JobType,
    string Status,
    string? Provider,
    string OperationCode,
    int Attempts,
    string? WorkerId,
    DateTimeOffset? LeaseExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    string CorrelationId);

public sealed record OperationalJobCollectionDto(
    IReadOnlyList<OperationalJobDto> Items,
    PageInfoDto Page);

public sealed record SyncRunSummaryDto(
    Guid Id,
    string Provider,
    string Scope,
    string Mode,
    string Status,
    int Attempt,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string CorrelationId);

public sealed record WorkflowRunSummaryDto(
    Guid Id,
    string Code,
    int Version,
    string Status,
    string? CurrentStepId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    string CorrelationId);

public sealed record OperationsOverviewDto(
    DateTimeOffset GeneratedAt,
    IReadOnlyDictionary<string, int> JobCounts,
    DateTimeOffset? OldestQueuedAt,
    IReadOnlyList<WorkerHealthDto> Workers,
    IReadOnlyList<SyncRunSummaryDto> LatestSyncRuns,
    IReadOnlyList<WorkflowRunSummaryDto> LatestWorkflowRuns,
    AuditIntegrityDto AuditIntegrity);

public sealed record CorrelationTraceDto(
    string CorrelationId,
    IReadOnlyList<AuditEventDto> AuditEvents,
    IReadOnlyList<ChangeRecordDto> ChangeRecords,
    IReadOnlyList<OperationalJobDto> Operations);

public sealed record ExportRequestDto(
    string Format,
    string Purpose,
    IReadOnlyDictionary<string, JsonElement> Selection,
    IReadOnlyList<string>? Fields);

public sealed record SupportBundleRequestDto(string Purpose);

public sealed record ExportRecordDto(
    Guid Id,
    string Dataset,
    string Format,
    string Status,
    string Classification,
    string RedactionProfile,
    int? RowCount,
    long? SizeBytes,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string? DownloadUrl,
    string? Sha256,
    string CorrelationId,
    string? FailureCode);

public sealed record ExportDownloadTokenDto(
    Guid ExportId,
    string DownloadUrl,
    string DownloadGrant,
    DateTimeOffset ExpiresAt);

public sealed record MaintenanceWindowCreateDto(
    string Name,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    string TimeZone,
    IReadOnlyList<string> AppliesTo,
    string Reason);

public sealed record MaintenanceWindowDto(
    Guid Id,
    string Name,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    string TimeZone,
    IReadOnlyList<string> AppliesTo,
    string Reason,
    string Status,
    long RowVersion,
    DateTimeOffset CreatedAt);

public sealed record MaintenanceWindowStateDto(string State, string Reason);

public sealed record ScheduleCreateDto(
    string Name,
    string ScheduleType,
    string TargetCode,
    int TargetVersion,
    Guid? TargetId,
    Dictionary<string, JsonElement> Input,
    string TimingKind,
    DateTimeOffset? RunAt,
    int? RepeatEveryMinutes,
    string TimeZone,
    Guid? MaintenanceWindowId,
    bool RequiresApproval,
    string Reason,
    string ConfirmationText);

public sealed record ScheduleDto(
    Guid Id,
    string Name,
    string ScheduleType,
    string TargetCode,
    int TargetVersion,
    Guid? TargetId,
    IReadOnlyDictionary<string, object?> Input,
    string TimingKind,
    DateTimeOffset? RunAt,
    int? RepeatEveryMinutes,
    string TimeZone,
    Guid? MaintenanceWindowId,
    bool RequiresApproval,
    string Status,
    bool Enabled,
    DateTimeOffset? NextRunAt,
    DateTimeOffset? LastRunAt,
    long RowVersion,
    DateTimeOffset CreatedAt);

public sealed record ScheduleOccurrenceDto(
    Guid Id,
    Guid ScheduleId,
    DateTimeOffset PlannedFor,
    string Status,
    int Attempt,
    Guid? ApprovalId,
    Guid? ActionRunId,
    Guid? WorkflowRunId,
    string? FailureCode,
    string? SafeMessage,
    string CorrelationId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt);

public sealed record ScheduleStateDto(string State, string Reason);

public sealed record OperationReasonDto(string Reason);

public sealed record ApprovalDecisionDto(string Decision, string Reason);

public sealed record ApprovalRequestDto(
    Guid Id,
    Guid RequesterId,
    Guid? ApproverId,
    string TargetKind,
    Guid TargetId,
    string TargetCode,
    int TargetVersion,
    string Environment,
    string IntentHash,
    string Status,
    string Reason,
    string? DecisionReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? DecidedAt);

public sealed record OperationalTaskPatchDto(string Status);

public sealed record OperationalTaskDto(
    Guid Id,
    Guid? AssigneeId,
    string SourceType,
    Guid SourceId,
    string Title,
    string Description,
    string Priority,
    string Status,
    string? ActionUrl,
    DateTimeOffset? DueAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record NotificationPatchDto(string Status);

public sealed record NotificationCreateDto(
    string TemplateCode,
    string SourceType,
    Guid SourceId,
    string Severity,
    IReadOnlyDictionary<string, string> Values);

public sealed record OperationalNotificationDto(
    Guid Id,
    string TemplateCode,
    int TemplateVersion,
    string SourceType,
    Guid SourceId,
    string Severity,
    string Title,
    string Message,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt);

public sealed record SavedViewCreateDto(
    string DomainCode,
    string Name,
    Dictionary<string, JsonElement> Filters,
    IReadOnlyList<string> Columns,
    IReadOnlyList<string> Sort,
    bool IsShared);

public sealed record SavedViewDto(
    Guid Id,
    string DomainCode,
    string Name,
    IReadOnlyDictionary<string, object?> Filters,
    IReadOnlyList<string> Columns,
    IReadOnlyList<string> Sort,
    bool IsShared,
    long RowVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record LifecyclePolicyCreateDto(
    string Name,
    string Scope,
    int InactiveDays,
    int RepeatEveryMinutes,
    DateTimeOffset? FirstRunAt);

public sealed record LifecyclePolicyStateDto(bool Enabled, string Reason);

public sealed record LifecyclePolicyDto(
    Guid Id,
    string Name,
    string Scope,
    int InactiveDays,
    int RepeatEveryMinutes,
    bool Enabled,
    DateTimeOffset NextRunAt,
    DateTimeOffset? LastRunAt,
    long RowVersion,
    DateTimeOffset CreatedAt);

public sealed record LifecycleRunDto(
    Guid Id,
    Guid LifecyclePolicyId,
    string Status,
    IReadOnlyDictionary<string, object?> Counts,
    string CorrelationId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt);

public sealed record OperationsPlatformSnapshotDto(
    IReadOnlyList<MaintenanceWindowDto> MaintenanceWindows,
    IReadOnlyList<ScheduleDto> Schedules,
    IReadOnlyList<ScheduleOccurrenceDto> Occurrences,
    IReadOnlyList<ApprovalRequestDto> Approvals,
    IReadOnlyList<OperationalTaskDto> Tasks,
    IReadOnlyList<OperationalNotificationDto> Notifications,
    IReadOnlyList<SavedViewDto> SavedViews,
    IReadOnlyList<LifecyclePolicyDto> LifecyclePolicies,
    IReadOnlyList<LifecycleRunDto> LifecycleRuns);

public sealed record OperationReferenceDto(Guid Id, string StatusUrl, string CorrelationId);

public sealed record SyncRunRequestDto(string Provider, string Mode, string? Scope);

public sealed record SyncRunDto(
    Guid Id,
    string Provider,
    string Mode,
    string Status,
    string? Scope,
    IReadOnlyDictionary<string, int> Counts,
    IReadOnlyList<NormalizedErrorDto> Errors,
    int Attempt,
    Guid? RetryOfRunId,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    FreshnessDto Freshness,
    string CorrelationId);

public sealed record LicenseServicePlanDto(
    string ServicePlanId,
    string ServicePlanName,
    string ProvisioningStatus,
    string AppliesTo);

public sealed record LicenseSkuDto(
    string SkuId,
    string SkuPartNumber,
    string CapabilityStatus,
    string AppliesTo,
    int EnabledUnits,
    int ConsumedUnits,
    int AvailableUnits,
    int WarningUnits,
    int SuspendedUnits,
    int LockedOutUnits,
    IReadOnlyList<LicenseServicePlanDto> ServicePlans,
    FreshnessDto Freshness);

public sealed record UserLicenseAssignmentDto(
    Guid UserObjectId,
    string SkuId,
    string SkuPartNumber,
    string Source,
    Guid? AssignedByGroupObjectId,
    string? AssignedByGroupExternalId,
    IReadOnlyList<string> DisabledPlanIds,
    string AssignmentState,
    string? AssignmentError,
    IReadOnlyList<LicenseServicePlanDto> ServicePlans,
    FreshnessDto Freshness);

public sealed record LicenseInventoryDto(
    IReadOnlyList<LicenseSkuDto> Skus,
    IReadOnlyList<UserLicenseAssignmentDto> Assignments,
    FreshnessDto Freshness,
    CapabilityDto? ReadCapability,
    CapabilityDto? WriteCapability,
    IReadOnlyList<string> Diagnostics);

public sealed record UserLicensingDto(
    ManagedObjectSummaryDto User,
    IReadOnlyList<UserLicenseAssignmentDto> Assignments,
    IReadOnlyList<LicenseSkuDto> AvailableSkus,
    FreshnessDto Freshness,
    IReadOnlyList<ActionDefinitionSummaryDto> Actions,
    IReadOnlyList<string> Warnings);

public sealed record MailboxSummaryDto(
    Guid Id,
    string ExternalId,
    string DisplayName,
    string MailboxType,
    string PrimarySmtpAddress,
    long? TotalItemSizeBytes,
    long? ProhibitSendQuotaBytes,
    bool ExternalForwardingEnabled,
    FreshnessDto Freshness);

public sealed record MailboxDelegationDto(
    Guid RelationshipId,
    string PermissionType,
    string ProjectionType,
    Guid TrusteeObjectId,
    string TrusteeDisplayName,
    string TrusteeObjectType,
    string TrusteeExternalId,
    FreshnessDto Freshness);

public sealed record MailboxCollectionDto(
    IReadOnlyList<MailboxSummaryDto> Items,
    PageInfoDto Page,
    FreshnessDto Freshness,
    CapabilityDto? ReadCapability,
    IReadOnlyList<string> Diagnostics);

public sealed record MailboxDetailDto(
    MailboxSummaryDto Mailbox,
    IReadOnlyList<string> Aliases,
    IReadOnlyDictionary<string, object?> Quota,
    IReadOnlyDictionary<string, object?> Archive,
    IReadOnlyDictionary<string, object?> Forwarding,
    IReadOnlyDictionary<string, object?> AutomaticReply,
    IReadOnlyList<MailboxDelegationDto> Delegations,
    IReadOnlyList<ActionDefinitionSummaryDto> Actions,
    IReadOnlyList<string> Warnings);

public sealed record AzureSubscriptionDto(
    Guid Id,
    string ExternalId,
    string SubscriptionId,
    string DisplayName,
    string State,
    string Environment,
    FreshnessDto Freshness);

public sealed record AzureResourceSummaryDto(
    Guid Id,
    string ExternalId,
    string DisplayName,
    string ObjectType,
    string ResourceType,
    string SubscriptionId,
    string SubscriptionDisplayName,
    string ResourceGroup,
    string Location,
    string Environment,
    string ProvisioningState,
    string PowerState,
    IReadOnlyDictionary<string, string> Tags,
    FreshnessDto Freshness);

public sealed record AzureResourceCollectionDto(
    IReadOnlyList<AzureResourceSummaryDto> Items,
    PageInfoDto Page,
    FreshnessDto Freshness,
    CapabilityDto? ReadCapability,
    IReadOnlyList<string> Diagnostics);

public sealed record AzureRelationshipDto(
    Guid RelationshipId,
    string RelationshipType,
    Guid TargetObjectId,
    string TargetExternalId,
    string TargetDisplayName,
    string TargetObjectType,
    string Coverage,
    string? CoverageReason);

public sealed record AzureResourceDetailDto(
    AzureResourceSummaryDto Resource,
    IReadOnlyDictionary<string, object?> Properties,
    IReadOnlyList<AzureRelationshipDto> Relationships,
    IReadOnlyList<ActionDefinitionSummaryDto> Actions,
    IReadOnlyList<string> Warnings);

public sealed record BulkLicenseImportRequestDto(string SourceName, string CsvText);

public sealed record BulkLicenseMappingRequestDto(
    IReadOnlyDictionary<string, string> Columns);

public sealed record BulkLicensePreviewRequestDto(
    int CanarySize,
    int ChunkSize,
    int StopFailureThreshold);

public sealed record BulkLicenseExecuteRequestDto(
    string Fingerprint,
    bool Confirmed,
    string? ConfirmationText);

public sealed record BulkLicenseRowDto(
    int RowNumber,
    string Operation,
    Guid? TargetObjectId,
    string? SkuId,
    bool Included,
    string Status,
    IReadOnlyDictionary<string, object?> CurrentState,
    IReadOnlyDictionary<string, object?> ProposedState,
    IReadOnlyDictionary<string, object?> Impact,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Blockers,
    Guid? ActionPreviewId,
    Guid? ActionRunId,
    string? ResultCode,
    string? ResultMessage);

public sealed record BulkLicenseRunDto(
    Guid Id,
    string Status,
    string SourceName,
    string SourceHash,
    IReadOnlyDictionary<string, string> Mapping,
    IReadOnlyDictionary<string, int> Counts,
    string? PreviewFingerprint,
    int CanarySize,
    int ChunkSize,
    int StopFailureThreshold,
    IReadOnlyList<BulkLicenseRowDto> Rows,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    string CorrelationId);

public sealed record WorkflowDefinitionSummaryDto(
    string Code,
    int Version,
    string Name,
    string Risk,
    string Availability,
    string DefinitionHash);

public sealed record WorkflowPreviewRequestDto(
    int Version,
    IReadOnlyDictionary<string, JsonElement> Input);

public sealed record WorkflowPreviewDto(
    Guid Id,
    string WorkflowCode,
    int WorkflowVersion,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> StepPlan,
    IReadOnlyDictionary<string, object?> Impact,
    IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<string, object?> Guardrails,
    string Fingerprint,
    DateTimeOffset ExpiresAt,
    string Status);

public sealed record WorkflowRunCreateDto(
    string WorkflowCode,
    int WorkflowVersion,
    IReadOnlyDictionary<string, JsonElement> Input,
    Guid? PreviewId,
    string? Fingerprint,
    IReadOnlyDictionary<string, JsonElement>? Confirmation);

public sealed record WorkflowResumeRequestDto(
    IReadOnlyDictionary<string, JsonElement>? CheckpointInput,
    string? Reason);

public sealed record WorkflowStepRunDto(
    string Id,
    string Type,
    string? ActionCode,
    string Status,
    int Attempt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string? SafeMessage,
    string? ErrorCode,
    bool Retryable);

public sealed record WorkflowRunDto(
    Guid Id,
    string WorkflowCode,
    int WorkflowVersion,
    string Status,
    string? CurrentStepId,
    IReadOnlyList<WorkflowStepRunDto> Steps,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    string? ReportUrl,
    string CorrelationId);

public sealed record WorkflowReportDto(
    Guid WorkflowRunId,
    string WorkflowCode,
    string Status,
    IReadOnlyDictionary<string, object?> Summary,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Steps,
    IReadOnlyList<string> UnresolvedItems,
    string ReportHash,
    DateTimeOffset GeneratedAt);

public sealed record FindingExceptionDto(
    Guid OwnerId,
    Guid ApproverId,
    string Reason,
    IReadOnlyList<string> CompensatingControls,
    DateTimeOffset StartsAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset ReviewAt,
    string Status);

public sealed record FindingDto(
    Guid Id,
    string RuleCode,
    int RuleVersion,
    string Severity,
    string Status,
    Guid? TargetObjectId,
    string TargetType,
    string Title,
    IReadOnlyDictionary<string, object?> Evidence,
    string? Recommendation,
    Guid? OwnerId,
    FindingExceptionDto? Exception,
    DateTimeOffset DueAt,
    DateTimeOffset FirstDetected,
    DateTimeOffset LastDetected);

public sealed record FindingCollectionDto(
    IReadOnlyList<FindingDto> Items,
    PageInfoDto Page);

public sealed record FindingPatchDto(
    Guid? AssigneeId,
    string? Status,
    string? Reason,
    Guid? ApproverId,
    DateTimeOffset? ExpiresAt,
    IReadOnlyList<string>? CompensatingControls);

public sealed record HealthScanRequestDto(
    IReadOnlyList<string>? Scope,
    bool ForceRefresh);

public sealed record ProtectedObjectDto(
    Guid Id,
    Guid ObjectId,
    string ObjectType,
    string DisplayName,
    string ProtectionLevel,
    IReadOnlyList<string> BlockedActions,
    string Reason,
    bool Immutable);

public sealed record ProtectedObjectCreateDto(
    Guid ObjectId,
    string ProtectionLevel,
    IReadOnlyList<string>? BlockedActions,
    string Reason);

public sealed record SupportedOperationDto(string Code, int Version, string Provider);

public sealed record WorkerRegistrationRequest(
    string WorkerId,
    Guid InstanceId,
    string ImageDigest,
    string CatalogHash,
    string ModuleLockHash,
    IReadOnlyList<string> ContractVersions,
    IReadOnlyList<SupportedOperationDto> Operations,
    int MaxConcurrency);

public sealed record WorkerRegistrationResultDto(
    bool Accepted,
    DateTimeOffset ServerTime,
    int HeartbeatIntervalSeconds,
    string? Reason);

public sealed record WorkerHeartbeatRequest(
    Guid InstanceId,
    int FreeSlots,
    string Status,
    string CatalogHash,
    string ModuleLockHash,
    IReadOnlyList<string> Diagnostics);

public sealed record JobClaimRequest(
    string WorkerId,
    Guid InstanceId,
    int FreeSlots,
    IReadOnlyList<SupportedOperationDto> SupportedOperations);

public sealed record TenantLeaseContext(Guid TenantId, string ExternalTenantId, string Environment);

public sealed record JobLeaseDto(
    Guid JobId,
    string LeaseId,
    DateTimeOffset LeaseExpiresAt,
    string ExecutionGrant,
    TenantLeaseContext TenantContext,
    string Provider,
    string OperationCode,
    int OperationVersion,
    IReadOnlyDictionary<string, object?> Parameters,
    int TimeoutSeconds,
    string IdempotencyKey,
    string CorrelationId);

public sealed record JobHeartbeatRequest(
    string LeaseId,
    string ExecutionGrant,
    Dictionary<string, JsonElement> Progress);

public sealed record WorkerEventRequest(
    string LeaseId,
    string ExecutionGrant,
    int Sequence,
    string Kind,
    DateTimeOffset Timestamp,
    Dictionary<string, JsonElement> Payload,
    string? PayloadHash);

public sealed record JobCompletionRequest(
    string LeaseId,
    string ExecutionGrant,
    string Status,
    Dictionary<string, JsonElement> Result,
    IReadOnlyList<string> ProviderRequestIds,
    Dictionary<string, JsonElement> ValidationHints,
    bool RedactionApplied);

public sealed record NormalizedErrorDto(
    string Category,
    string Code,
    string SafeMessage,
    bool Retryable,
    int? RetryAfterSeconds,
    string? ProviderCode,
    string? TechnicalReference);

public sealed record JobFailureRequest(
    string LeaseId,
    string ExecutionGrant,
    NormalizedErrorDto Error,
    IReadOnlyList<string> ProviderRequestIds,
    bool RedactionApplied);

public sealed record CancellationStateDto(bool Requested, DateTimeOffset? RequestedAt, string? Reason);

public sealed record IdentityGovernanceItemDto(
    Guid Id,
    string ExternalId,
    string ObjectType,
    string DisplayName,
    string Status,
    string? Risk,
    string? Health,
    bool IsPrivileged,
    IReadOnlyDictionary<string, object?> Properties,
    FreshnessDto Freshness);

public sealed record IdentityGovernanceRunDto(
    Guid Id,
    string Scope,
    string Mode,
    string Status,
    IReadOnlyDictionary<string, int> Counts,
    IReadOnlyList<NormalizedErrorDto> Errors,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string CorrelationId);

public sealed record IdentityGovernanceSectionDto(
    string Code,
    string DisplayName,
    string CapabilityCode,
    string Availability,
    string? ReasonCode,
    string Explanation,
    IReadOnlyList<string> RequiredConditions,
    IReadOnlyList<IdentityGovernanceItemDto> Items,
    IReadOnlyList<IdentityGovernanceRunDto> Runs,
    FreshnessDto Freshness);

public sealed record IdentityGovernanceSnapshotDto(
    string ProviderStatus,
    DateTimeOffset? ProviderCheckedAt,
    IReadOnlyList<string> ProviderDiagnostics,
    IReadOnlyList<IdentityGovernanceSectionDto> Sections,
    DateTimeOffset GeneratedAt);

public sealed record IdentityGovernanceSyncRequestDto(
    IReadOnlyList<string>? Sections);

public sealed record IdentityGovernanceSyncBatchDto(
    IReadOnlyList<OperationReferenceDto> Runs,
    IReadOnlyList<string> SkippedActiveScopes);

public sealed record CollaborationProviderDto(
    string Code,
    string DisplayName,
    string Status,
    DateTimeOffset? CheckedAt,
    IReadOnlyList<string> Diagnostics);

public sealed record CollaborationSectionDto(
    string Code,
    string DisplayName,
    string ProviderCode,
    string CapabilityCode,
    string Availability,
    string? ReasonCode,
    string Explanation,
    IReadOnlyList<string> RequiredConditions,
    string CoverageNote,
    int TotalItems,
    bool Truncated,
    IReadOnlyList<IdentityGovernanceItemDto> Items,
    IReadOnlyList<IdentityGovernanceRunDto> Runs,
    FreshnessDto Freshness);

public sealed record CollaborationSnapshotDto(
    IReadOnlyList<CollaborationProviderDto> Providers,
    IReadOnlyList<CollaborationSectionDto> Sections,
    DateTimeOffset GeneratedAt);

public sealed record CollaborationSyncRequestDto(
    IReadOnlyList<string>? Sections);

public sealed record CollaborationBlockedScopeDto(
    string ProviderCode,
    string Scope,
    string ReasonCode,
    string Explanation);

public sealed record CollaborationSyncBatchDto(
    IReadOnlyList<OperationReferenceDto> Runs,
    IReadOnlyList<string> SkippedActiveScopes,
    IReadOnlyList<CollaborationBlockedScopeDto> BlockedScopes);

public sealed record DeviceSnapshotDto(
    CollaborationProviderDto Provider,
    IReadOnlyList<CollaborationSectionDto> Sections,
    IReadOnlyList<ActionDefinitionSummaryDto> SafeActions,
    DateTimeOffset GeneratedAt);

public sealed record DeviceSyncRequestDto(
    IReadOnlyList<string>? Sections);

public sealed record AzureGovernanceSnapshotDto(
    CollaborationProviderDto Provider,
    IReadOnlyList<CollaborationSectionDto> Sections,
    DateTimeOffset GeneratedAt);

public sealed record AzureGovernanceSyncRequestDto(
    IReadOnlyList<string>? Sections);

public sealed record SecurityIncidentDto(
    Guid Id,
    string Code,
    string Title,
    string Severity,
    string Status,
    string SourceType,
    string? SourceExternalId,
    string Summary,
    IReadOnlyList<Guid> AffectedObjectIds,
    IReadOnlyList<string> ProviderReferences,
    Guid CreatedBy,
    Guid? OwnerId,
    long RowVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ClosedAt,
    string CorrelationId);

public sealed record SecurityEvidenceMetadataDto(
    Guid Id,
    Guid IncidentId,
    Guid? TargetObjectId,
    string ArtifactType,
    string Source,
    string Classification,
    string CaptureMethod,
    string ContentHash,
    long ContentSize,
    string MimeType,
    Guid CapturedBy,
    DateTimeOffset CapturedAt,
    DateTimeOffset RetainUntil,
    bool LegalHold,
    string ChainHeadHash,
    string Integrity,
    string CorrelationId);

public sealed record SecurityContainmentPreviewDto(
    Guid Id,
    Guid IncidentId,
    Guid TargetObjectId,
    Guid EvidenceArtifactId,
    IReadOnlyList<string> ActionCodes,
    string Fingerprint,
    string ConfirmationText,
    string Status,
    DateTimeOffset ExpiresAt,
    string CorrelationId);

public sealed record SecurityContainmentRunDto(
    Guid Id,
    Guid IncidentId,
    Guid PreviewId,
    Guid TargetObjectId,
    Guid EvidenceArtifactId,
    string Status,
    Guid? RevokeActionRunId,
    Guid? DisableActionRunId,
    string? FailureCode,
    string? SafeMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    string CorrelationId);

public sealed record SecurityOperationsSnapshotDto(
    IReadOnlyList<CollaborationProviderDto> Providers,
    IReadOnlyList<CollaborationSectionDto> Sections,
    IReadOnlyList<SecurityIncidentDto> Incidents,
    IReadOnlyList<SecurityEvidenceMetadataDto> Evidence,
    IReadOnlyList<SecurityContainmentRunDto> ContainmentRuns,
    DateTimeOffset GeneratedAt);

public sealed record SecurityOperationsSyncRequestDto(
    IReadOnlyList<string>? Sections);

public sealed record SecurityIncidentCreateDto(
    string Title,
    string Severity,
    string Summary,
    string? SourceType,
    string? SourceExternalId,
    IReadOnlyList<Guid>? AffectedObjectIds,
    IReadOnlyList<string>? ProviderReferences);

public sealed record SecurityIncidentStatusDto(
    string Status,
    string Reason,
    long RowVersion);

public sealed record SecurityEvidenceCaptureDto(
    Guid? TargetObjectId,
    string Purpose,
    DateTimeOffset? RetainUntil,
    bool LegalHold);

public sealed record SecurityContainmentPreviewRequestDto(
    Guid TargetObjectId,
    Guid EvidenceArtifactId);

public sealed record SecurityContainmentExecuteDto(
    Guid PreviewId,
    string Fingerprint,
    string ConfirmationText);

public sealed record ConfigurationProfileDto(
    string Code,
    string DisplayName,
    string ProviderCode,
    string ReadCapabilityCode,
    string CaptureAvailability,
    string? CaptureReasonCode,
    string CaptureExplanation,
    string RestoreAvailability,
    string? RestoreReasonCode,
    string RestoreExplanation,
    string RestoreSupport,
    IReadOnlyList<string> ObjectTypes,
    int CurrentItemCount,
    FreshnessDto Freshness);

public sealed record ConfigurationSnapshotMetadataDto(
    Guid Id,
    string ProfileCode,
    string ProviderCode,
    string SchemaVersion,
    string SourceMode,
    string Status,
    string ContentHash,
    long ContentSize,
    int ItemCount,
    string RestoreSupport,
    string ProviderState,
    Guid CapturedBy,
    DateTimeOffset CapturedAt,
    DateTimeOffset FreshUntil,
    DateTimeOffset RetainUntil,
    string CorrelationId);

public sealed record ConfigurationBaselineDto(
    Guid Id,
    Guid SourceSnapshotId,
    string Name,
    string ProfileCode,
    int Version,
    string Status,
    string ManifestHash,
    string ContentHash,
    Guid CreatedBy,
    Guid? ApprovedBy,
    long RowVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ApprovedAt,
    DateTimeOffset ReviewAt,
    string CorrelationId);

public sealed record ConfigurationDriftChangeDto(
    string Path,
    string ChangeType,
    string? PreviousHash,
    string? CurrentHash,
    string Impact,
    string Risk);

public sealed record ConfigurationDriftDto(
    Guid Id,
    Guid BaselineId,
    Guid CurrentSnapshotId,
    string Status,
    string Classification,
    string Risk,
    string RestoreSupport,
    IReadOnlyList<ConfigurationDriftChangeDto> Changes,
    string DiffHash,
    Guid EvaluatedBy,
    DateTimeOffset EvaluatedAt,
    string CorrelationId);

public sealed record ConfigurationRecoveryPreviewDto(
    Guid Id,
    Guid BaselineId,
    Guid CurrentSnapshotId,
    Guid DriftId,
    IReadOnlyList<string> TargetIds,
    IReadOnlyList<string> CanaryIds,
    string DiffHash,
    string Fingerprint,
    string ConfirmationText,
    string Status,
    int CanaryPercent,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string CorrelationId);

public sealed record ConfigurationRecoveryStepDto(
    string Code,
    string DisplayName,
    string Status,
    string? Result,
    string? EvidenceReference,
    string? Note,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt);

public sealed record ConfigurationRecoveryRunDto(
    Guid Id,
    Guid PreviewId,
    Guid BaselineId,
    Guid? ResultSnapshotId,
    string Status,
    string Stage,
    string Scenario,
    IReadOnlyList<ConfigurationRecoveryStepDto> Steps,
    string? ReportHash,
    string? FailureCode,
    string? SafeMessage,
    int Attempt,
    Guid? RetryOfRunId,
    long RowVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CancellationRequestedAt,
    DateTimeOffset? CompletedAt,
    string CorrelationId);

public sealed record RecoveryPlaybookDefinitionDto(
    string Code,
    int Version,
    string DisplayName,
    string Risk,
    string Purpose,
    IReadOnlyList<string> StepCodes,
    bool ExecutesProviderWrites);

public sealed record RecoveryPlaybookRunDto(
    Guid Id,
    string PlaybookCode,
    int PlaybookVersion,
    string Status,
    IReadOnlyList<ConfigurationRecoveryStepDto> Steps,
    int RtoMinutes,
    int RpoMinutes,
    int? ActualRecoveryMinutes,
    string? Result,
    string? ReportHash,
    long RowVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CancellationRequestedAt,
    DateTimeOffset? CompletedAt,
    string CorrelationId);

public sealed record ConfigurationRecoverySnapshotDto(
    IReadOnlyList<ConfigurationProfileDto> Profiles,
    IReadOnlyList<ConfigurationSnapshotMetadataDto> Snapshots,
    IReadOnlyList<ConfigurationBaselineDto> Baselines,
    IReadOnlyList<ConfigurationDriftDto> Drifts,
    IReadOnlyList<ConfigurationRecoveryRunDto> RecoveryRuns,
    IReadOnlyList<RecoveryPlaybookDefinitionDto> Playbooks,
    IReadOnlyList<RecoveryPlaybookRunDto> PlaybookRuns,
    DateTimeOffset GeneratedAt);

public sealed record ConfigurationSnapshotCaptureRequestDto(
    string ProfileCode,
    string? Scenario,
    DateTimeOffset? RetainUntil);

public sealed record ConfigurationBaselineCreateRequestDto(
    Guid SnapshotId,
    string Name,
    DateTimeOffset ReviewAt);

public sealed record ConfigurationBaselineApprovalRequestDto(
    string Reason,
    long RowVersion);

public sealed record ConfigurationBaselineManifestDto(
    string SchemaVersion,
    string ProfileCode,
    string BaselineName,
    int BaselineVersion,
    string SnapshotSchemaVersion,
    string ContentHash,
    IReadOnlyList<string> Selectors,
    IReadOnlyList<string> RequiredCapabilities,
    string Source,
    DateTimeOffset GeneratedAt);

public sealed record ConfigurationBaselineImportRequestDto(
    ConfigurationBaselineManifestDto Manifest,
    DateTimeOffset ReviewAt);

public sealed record ConfigurationDriftEvaluateRequestDto(
    Guid BaselineId,
    Guid CurrentSnapshotId);

public sealed record ConfigurationRecoveryPreviewRequestDto(
    Guid DriftId,
    int CanaryPercent);

public sealed record ConfigurationRecoveryExecuteRequestDto(
    Guid PreviewId,
    string Fingerprint,
    string ConfirmationText,
    string? Scenario,
    string IdempotencyKey);

public sealed record ConfigurationRecoveryTransitionRequestDto(
    long RowVersion,
    string Reason);

public sealed record RecoveryPlaybookStartRequestDto(
    string PlaybookCode,
    int RtoMinutes,
    int RpoMinutes);

public sealed record RecoveryPlaybookCheckpointRequestDto(
    string StepCode,
    string Result,
    string? EvidenceReference,
    string? Note,
    int? ActualRecoveryMinutes,
    long RowVersion);

public sealed record IntelligenceCapabilityDto(
    string Code,
    string Availability,
    string? ReasonCode,
    string Explanation);

public sealed record IntelligenceSearchPlanDto(
    string IntentCode,
    string SearchText,
    IReadOnlyList<string> ObjectTypes,
    IReadOnlyList<string> Statuses,
    IReadOnlyList<string> Severities,
    int MaxResults,
    string Fingerprint,
    bool RequiresReview);

public sealed record IntelligenceGroundingSourceDto(
    string Code,
    string SourceType,
    string Reference,
    string DisplayName,
    string Freshness,
    string Classification,
    DateTimeOffset? ObservedAt);

public sealed record IntelligenceFactDto(
    string Label,
    string Value,
    string? Reference,
    string? Route,
    string? Severity);

public sealed record IntelligenceSectionDto(
    string Code,
    string Title,
    string Summary,
    IReadOnlyList<IntelligenceFactDto> Facts);

public sealed record IntelligenceProposalDto(
    string Code,
    string Title,
    string Rationale,
    string Route,
    string? ActionCode,
    string? WorkflowCode,
    bool ExecutesAutomatically);

public sealed record IntelligenceRunDto(
    Guid Id,
    string Kind,
    int Version,
    string Status,
    string EngineMode,
    string InputHash,
    IntelligenceSearchPlanDto? SearchPlan,
    IReadOnlyList<IntelligenceSectionDto> Sections,
    IReadOnlyList<IntelligenceGroundingSourceDto> Sources,
    IReadOnlyList<string> EvidenceGaps,
    IReadOnlyList<IntelligenceProposalDto> Proposals,
    string Uncertainty,
    string Classification,
    string ContentHash,
    int SourceCount,
    Guid ActorId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset RetainUntil,
    string CorrelationId);

public sealed record IntelligenceDiagnosticDefinitionDto(
    string Code,
    int Version,
    string DisplayName,
    string Purpose,
    string TargetType,
    IReadOnlyList<string> CheckCodes);

public sealed record IntelligenceReportTemplateDto(
    string Code,
    int Version,
    string DisplayName,
    IReadOnlyList<string> Audiences,
    string DefaultClassification,
    IReadOnlyList<string> SourceTypes);

public sealed record IntelligenceOverviewDto(
    string EngineMode,
    string EngineStatus,
    bool ExternalModelConfigured,
    string PrivacyExplanation,
    IReadOnlyList<IntelligenceCapabilityDto> Capabilities,
    IReadOnlyList<IntelligenceDiagnosticDefinitionDto> Diagnostics,
    IReadOnlyList<IntelligenceReportTemplateDto> ReportTemplates,
    IReadOnlyList<IntelligenceRunDto> RecentRuns,
    DateTimeOffset GeneratedAt);

public sealed record IntelligenceSearchPlanRequestDto(string Query);

public sealed record IntelligenceSearchExecuteRequestDto(
    string Query,
    string PlanFingerprint,
    bool ReviewAccepted);

public sealed record IntelligenceSummaryRequestDto(
    string SourceType,
    int WindowDays);

public sealed record IntelligenceDiagnosticRequestDto(
    string ScenarioCode,
    Guid? TargetObjectId);

public sealed record IntelligenceReportRequestDto(
    string TemplateCode,
    string Audience,
    int WindowDays);

public sealed record BuildInformationDto(
    string ProductVersion,
    string InformationalVersion,
    string CommitSha,
    DateTimeOffset? BuiltAt,
    string BuildConfiguration,
    string Runtime,
    string DatabaseMigration,
    string SpecificationVersion);
