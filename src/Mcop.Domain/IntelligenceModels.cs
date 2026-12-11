namespace Mcop.Domain;

public sealed class IntelligenceRun
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public required string Kind { get; set; }
    public required string SchemaVersion { get; set; }
    public required string EngineMode { get; set; }
    public required string Status { get; set; }
    public required string InputHash { get; set; }
    public required string IntentJson { get; set; }
    public required string OutputJson { get; set; }
    public required string GroundingJson { get; set; }
    public required string Classification { get; set; }
    public required string Uncertainty { get; set; }
    public required string ContentHash { get; set; }
    public int SourceCount { get; set; }
    public required string CorrelationId { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset RetainUntil { get; set; }
}
