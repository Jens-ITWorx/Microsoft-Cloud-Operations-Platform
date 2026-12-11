using System.Text.Json;
using Mcop.Domain;

namespace Mcop.Integration.Tests;

internal static class TenantGrantTestData
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static TenantAccessGrant Create(
        Guid actorId,
        IReadOnlyList<string> domains,
        IReadOnlyList<string> actions,
        Guid? tenantId = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            ActorId = actorId,
            TenantId = tenantId ?? McopConstants.MockTenantId,
            Status = "active",
            DelegationModel = "integrationTest",
            DomainScopesJson = JsonSerializer.Serialize(domains, JsonOptions),
            ActionScopesJson = JsonSerializer.Serialize(actions, JsonOptions),
            ResourceScopesJson = JsonSerializer.Serialize(new[] { "tenant" }, JsonOptions),
            RelationshipReference = "integration-test-grant",
            CustomerApprovedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
}
