namespace Mcop.Domain;

public sealed class OperationalExport
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid RequestedBy { get; set; }
    public required string Dataset { get; set; }
    public required string Format { get; set; }
    public required string Purpose { get; set; }
    public required string SelectionJson { get; set; }
    public required string FieldsJson { get; set; }
    public required string Classification { get; set; }
    public required string RedactionProfile { get; set; }
    public required string Status { get; set; }
    public required string CorrelationId { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string IntentHash { get; set; }
    public string? StorageName { get; set; }
    public string? ContentType { get; set; }
    public int? RowCount { get; set; }
    public long? SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class ExportDownloadGrant
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ExportId { get; set; }
    public Guid ActorId { get; set; }
    public required string TokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}
