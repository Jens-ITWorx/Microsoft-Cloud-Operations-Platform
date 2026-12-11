namespace Mcop.Domain;

public sealed class SecurityIncident
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid CreatedBy { get; set; }
    public Guid? OwnerId { get; set; }
    public required string Code { get; set; }
    public required string Title { get; set; }
    public required string Severity { get; set; }
    public required string Status { get; set; }
    public required string SourceType { get; set; }
    public string? SourceExternalId { get; set; }
    public required string Summary { get; set; }
    public required string AffectedObjectsJson { get; set; }
    public required string ProviderReferencesJson { get; set; }
    public required string CorrelationId { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}

public sealed class SecurityEvidenceArtifact
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public Guid? TargetObjectId { get; set; }
    public Guid CapturedBy { get; set; }
    public required string ArtifactType { get; set; }
    public required string Source { get; set; }
    public required string Classification { get; set; }
    public required string CaptureMethod { get; set; }
    public byte[] EncryptedPayload { get; set; } = [];
    public required string KeyId { get; set; }
    public required string ContentHash { get; set; }
    public long ContentSize { get; set; }
    public required string MimeType { get; set; }
    public required string Purpose { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    public DateTimeOffset RetainUntil { get; set; }
    public bool LegalHold { get; set; }
}

public sealed class SecurityEvidenceChainEvent
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ArtifactId { get; set; }
    public Guid ActorId { get; set; }
    public int Sequence { get; set; }
    public required string EventType { get; set; }
    public required string Purpose { get; set; }
    public required string PreviousHash { get; set; }
    public required string PayloadHash { get; set; }
    public required string EventHash { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

public sealed class SecurityContainmentPreview
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public Guid ActorId { get; set; }
    public Guid TargetObjectId { get; set; }
    public Guid EvidenceArtifactId { get; set; }
    public long TargetProviderVersion { get; set; }
    public required string ActionCodesJson { get; set; }
    public required string ActionPreviewsJson { get; set; }
    public required string Fingerprint { get; set; }
    public required string ConfirmationText { get; set; }
    public required string Status { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class SecurityContainmentRun
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public Guid PreviewId { get; set; }
    public Guid ActorId { get; set; }
    public Guid TargetObjectId { get; set; }
    public Guid EvidenceArtifactId { get; set; }
    public Guid? RevokeActionRunId { get; set; }
    public Guid? DisableActionRunId { get; set; }
    public required string Status { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string IntentHash { get; set; }
    public required string CorrelationId { get; set; }
    public string? FailureCode { get; set; }
    public string? SafeMessage { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
