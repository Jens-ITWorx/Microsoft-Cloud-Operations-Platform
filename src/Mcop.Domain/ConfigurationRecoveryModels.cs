namespace Mcop.Domain;

public sealed class ConfigurationSnapshot
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid CapturedBy { get; set; }
    public required string ProfileCode { get; set; }
    public required string ProviderCode { get; set; }
    public required string SchemaVersion { get; set; }
    public required string SourceMode { get; set; }
    public required string Status { get; set; }
    public byte[] EncryptedPayload { get; set; } = [];
    public required string KeyId { get; set; }
    public required string ContentHash { get; set; }
    public long ContentSize { get; set; }
    public int ItemCount { get; set; }
    public required string RestoreSupport { get; set; }
    public required string ProviderState { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    public DateTimeOffset FreshUntil { get; set; }
    public DateTimeOffset RetainUntil { get; set; }
}

public sealed class ConfigurationBaseline
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid SourceSnapshotId { get; set; }
    public Guid CreatedBy { get; set; }
    public Guid? ApprovedBy { get; set; }
    public required string Name { get; set; }
    public required string ProfileCode { get; set; }
    public int Version { get; set; }
    public required string Status { get; set; }
    public required string ManifestJson { get; set; }
    public required string ManifestHash { get; set; }
    public required string ContentHash { get; set; }
    public required string CorrelationId { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset ReviewAt { get; set; }
}

public sealed class ConfigurationDrift
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid BaselineId { get; set; }
    public Guid CurrentSnapshotId { get; set; }
    public Guid EvaluatedBy { get; set; }
    public required string Status { get; set; }
    public required string Classification { get; set; }
    public required string Risk { get; set; }
    public required string RestoreSupport { get; set; }
    public required string ChangesJson { get; set; }
    public required string DiffHash { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset EvaluatedAt { get; set; }
}

public sealed class ConfigurationRecoveryPreview
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid BaselineId { get; set; }
    public Guid CurrentSnapshotId { get; set; }
    public Guid DriftId { get; set; }
    public Guid ActorId { get; set; }
    public required string TargetIdsJson { get; set; }
    public required string CanaryIdsJson { get; set; }
    public required string ProviderVersionsJson { get; set; }
    public required string DiffHash { get; set; }
    public required string Fingerprint { get; set; }
    public required string ConfirmationText { get; set; }
    public required string Status { get; set; }
    public required string CorrelationId { get; set; }
    public int CanaryPercent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class ConfigurationRecoveryRun
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid PreviewId { get; set; }
    public Guid BaselineId { get; set; }
    public Guid ActorId { get; set; }
    public Guid? ResultSnapshotId { get; set; }
    public required string Status { get; set; }
    public required string Stage { get; set; }
    public required string Scenario { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string IntentHash { get; set; }
    public required string StepsJson { get; set; }
    public byte[] CompensationPayloadEncrypted { get; set; } = [];
    public required string CompensationKeyId { get; set; }
    public string? ReportHash { get; set; }
    public string? FailureCode { get; set; }
    public string? SafeMessage { get; set; }
    public required string CorrelationId { get; set; }
    public int Attempt { get; set; }
    public Guid? RetryOfRunId { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CancellationRequestedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class RecoveryPlaybookRun
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public required string PlaybookCode { get; set; }
    public int PlaybookVersion { get; set; }
    public required string Status { get; set; }
    public required string StepsJson { get; set; }
    public int RtoMinutes { get; set; }
    public int RpoMinutes { get; set; }
    public int? ActualRecoveryMinutes { get; set; }
    public string? Result { get; set; }
    public string? ReportHash { get; set; }
    public required string CorrelationId { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CancellationRequestedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
