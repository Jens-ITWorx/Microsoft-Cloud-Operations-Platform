using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Mcop.Infrastructure;

public sealed class HybridAdProviderAdapter(
    McopDbContext database,
    IConfiguration configuration) : IProviderAdapter
{
    public ProviderDefinition Definition { get; } = new(
        McopConstants.HybridAdProviderCode,
        "Hybrid Active Directory",
        "hybrid-contract/1.0",
        false,
        true,
        false);

    public async Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken)
    {
        var profile = await database.HybridDirectoryProfiles
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == context.TenantId,
                cancellationToken);
        if (profile is null)
        {
            return new ProviderDiagnosticResult(
                "notConfigured",
                Definition.Version,
                CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson),
                ["Configureer een expliciete read-only hybrid workerzone voor deze tenant."],
                DateTimeOffset.UtcNow);
        }

        var mock = string.Equals(
            configuration["MCOP_PROFILE"],
            "mock",
            StringComparison.OrdinalIgnoreCase);
        return new ProviderDiagnosticResult(
            mock && profile.Status == "healthy" ? "connected" : "degraded",
            Definition.Version,
            CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson) with
            {
                LiveWritesEnabled = false
            },
            mock
                ? ["Mock hybrid collector is read-only, tenantgebonden en bevat geen directorycredential."]
                : ["De hybrid contractboundary is actief; een tenantgebonden workerimplementatie is vereist."],
            DateTimeOffset.UtcNow);
    }

    public async Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(
                request.Scope,
                McopConstants.HybridDirectoryInventoryScope,
                StringComparison.Ordinal))
        {
            return Unsupported("hybrid.scopeUnsupported", "Alleen de allowlisted hybrid-directory scope is toegestaan.");
        }

        if (!string.Equals(
                configuration["MCOP_PROFILE"],
                "mock",
                StringComparison.OrdinalIgnoreCase))
        {
            return Unsupported(
                "hybrid.workerRequired",
                "Live hybrid inventory vereist een expliciet toegewezen tenantworker; er is geen centrale fallback.");
        }

        var rows = await database.ManagedObjects
            .AsNoTracking()
            .Where(item => item.TenantId == context.TenantId
                && item.ProviderCode == McopConstants.HybridAdProviderCode
                && item.DeletedAt == null)
            .OrderBy(item => item.ObjectType)
            .ThenBy(item => item.DisplayName)
            .ToListAsync(cancellationToken);
        var items = rows.Select(Map).ToArray();
        return new ProviderInventoryPage(
            items,
            null,
            $"mock-hybrid:{context.TenantId:D}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
            null,
            false,
            true);
    }

    private ProviderInventoryPage Unsupported(string code, string message) =>
        new(
            [],
            null,
            null,
            new NormalizedProviderError(
                "unsupported",
                code,
                message,
                false,
                null,
                Definition.Code,
                null),
            false,
            true);

    private static ProviderInventoryObject Map(ManagedObject item)
    {
        var properties = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            item.PropertiesJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? [];
        return new ProviderInventoryObject(
            item.ExternalId,
            item.ObjectType,
            item.DisplayName,
            item.CanonicalName,
            item.Status,
            item.SourceOfAuthority,
            item.Risk,
            item.Health,
            item.AccountEnabled,
            item.IsPrivileged,
            properties,
            item.ProviderVersion,
            false,
            "hybrid-worker",
            new Dictionary<string, string>
            {
                ["directory"] = "complete",
                ["privilegedAttributes"] = "notCollected"
            });
    }
}
