using System.Text.Json;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class CapabilityRefreshService(
    IProviderFoundationStore store,
    IClock clock) : ICapabilityRefreshService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<CapabilityEvidence>> RefreshAsync(
        Guid tenantId,
        Guid actorId,
        IReadOnlyList<string> platformRoles,
        string mode,
        CancellationToken cancellationToken)
    {
        var connections = await store.ListProviderConnectionsAsync(tenantId, cancellationToken);
        var tenantActionScopes = await store.GetTenantActionScopesAsync(
            tenantId,
            actorId,
            cancellationToken);
        var tenantWriteAllowed = tenantActionScopes.Contains("execute", StringComparer.Ordinal);
        var now = clock.UtcNow;
        var results = new List<CapabilityEvidence>(M2CapabilityCatalog.Rules.Count);

        foreach (var rule in M2CapabilityCatalog.Rules)
        {
            var platformCapability = string.Equals(
                rule.Provider,
                "platform",
                StringComparison.Ordinal);
            var connection = platformCapability
                ? null
                : connections.SingleOrDefault(
                    item => string.Equals(item.ProviderCode, rule.Provider, StringComparison.Ordinal));
            var state = ParseObservedState(connection?.ConfigurationJson);
            var input = new CapabilityEvaluationInput(
                platformCapability ? "connected" : connection?.Status ?? "notConfigured",
                ToSet(state.GrantedPermissions),
                ToSet(state.DirectoryRoles),
                ToSet(state.Licenses),
                ToSet(platformRoles),
                mode,
                platformCapability
                    ? false
                    : await store.HasCachedCapabilityDataAsync(
                        tenantId,
                        rule.Provider,
                        rule.Code,
                        cancellationToken),
                platformCapability || state.LiveWritesEnabled,
                tenantWriteAllowed);
            var evaluated = CapabilityEvaluator.Evaluate(rule, input);
            results.Add(new CapabilityEvidence
            {
                Id = DeterministicGuid.Create($"mcop:capability:{tenantId:D}:{actorId:D}:{rule.Code}"),
                TenantId = tenantId,
                ProviderConnectionId = connection?.Id,
                ActorId = actorId,
                Code = rule.Code,
                Provider = rule.Provider,
                Availability = evaluated.Availability,
                ReasonCode = evaluated.ReasonCode,
                Explanation = evaluated.Explanation,
                RequiredConditionsJson = JsonSerializer.Serialize(evaluated.RequiredConditions, JsonOptions),
                ObservedConditionsJson = JsonSerializer.Serialize(evaluated.ObservedConditions, JsonOptions),
                CheckedAt = now,
                ValidUntil = now.AddMinutes(30)
            });
        }

        await store.ReplaceCapabilitiesAsync(tenantId, actorId, results, cancellationToken);
        return results;
    }

    public static ProviderObservedState ParseObservedState(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return EmptyObservedState();
        }

        try
        {
            return JsonSerializer.Deserialize<ProviderObservedState>(json, JsonOptions)
                ?? EmptyObservedState();
        }
        catch (JsonException)
        {
            return EmptyObservedState();
        }
    }

    private static ProviderObservedState EmptyObservedState() =>
        new("unconfigured", [], [], [], false);

    private static IReadOnlySet<string> ToSet(IEnumerable<string> values) =>
        new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
}
