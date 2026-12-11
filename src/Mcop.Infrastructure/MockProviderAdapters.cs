using System.Globalization;
using Mcop.Application;
using Mcop.Domain;

namespace Mcop.Infrastructure;

public sealed class MockFoundationProviderAdapter : IProviderAdapter
{
    public ProviderDefinition Definition { get; } = new(
        McopConstants.MockProviderCode,
        "Mock",
        "m2.mock.v1",
        false,
        true,
        false);

    public Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var observed = CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson);
        return Task.FromResult(new ProviderDiagnosticResult(
            "connected",
            Definition.Version,
            observed,
            ["Deterministische mockprovider reageert en gebruikt uitsluitend fictieve data."],
            DateTimeOffset.UtcNow));
    }

    public Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken) =>
        MockProviderScenarioEngine.GetPageAsync(
            McopConstants.MockProviderCode,
            "healthy",
            request,
            cancellationToken);
}

public sealed class MockMicrosoftGraphProviderAdapter(McopDbContext database) : ILicensingProviderAdapter
{
    public ProviderDefinition Definition { get; } = new(
        McopConstants.GraphProviderCode,
        "Microsoft Graph",
        "v1.0-mock",
        true,
        true,
        false);

    public Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var observed = CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson);
        var (status, diagnostics) = observed.Scenario switch
        {
            "missing-permission" => (
                "connected",
                new[] { "Graphlogin is geldig, maar User.Read.All ontbreekt." }),
            "expired-token" => (
                "reauthenticationRequired",
                new[] { "De delegated mocktokencache is verlopen; reconnect is vereist." }),
            "wrong-tenant" => (
                "unavailable",
                new[] { "De Graphorganisatie komt niet overeen met de actieve tenant." }),
            "throttling" => (
                "degraded",
                new[] { "Graph simuleert 429; Retry-After en begrensde retry zijn actief." }),
            "provider-unavailable" => (
                "unavailable",
                new[] { "Graph simuleert een providerstoring; cached reads blijven afzonderlijk beschikbaar." }),
            "partial-sync" => (
                "connected",
                new[] { "Graph is verbonden; de inventorycollector simuleert een page failure." }),
            "invalid-delta-state" => (
                "connected",
                new[] { "Graph is verbonden; de volgende delta simuleert syncStateNotFound." }),
            _ => (
                "connected",
                new[] { "Mock Graph tenant-, permission- en versiecontrole is geslaagd." })
        };
        return Task.FromResult(new ProviderDiagnosticResult(
            status,
            Definition.Version,
            observed with { LiveWritesEnabled = status == "connected" },
            diagnostics,
            DateTimeOffset.UtcNow));
    }

    public Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        var observed = CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson);
        return MockIdentityScenarioEngine.GetPageAsync(
            database,
            context.TenantId,
            observed.Scenario,
            request,
            cancellationToken);
    }

    public Task<ProviderInventoryObject?> RefreshObjectAsync(
        ProviderAdapterContext context,
        string externalId,
        string objectType,
        CancellationToken cancellationToken) =>
        MockIdentityScenarioEngine.RefreshObjectAsync(
            database,
            context.TenantId,
            CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson).Scenario,
            externalId,
            objectType,
            cancellationToken);

    public Task<ProviderIdentityActionResult> ExecuteIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken) =>
        request.ActionCode is McopConstants.AssignLicenseActionCode or McopConstants.RemoveLicenseActionCode
            ? MockLicensingScenarioEngine.ExecuteAsync(
                database,
                context.TenantId,
                CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson).Scenario,
                request,
                cancellationToken)
            : MockIdentityScenarioEngine.ExecuteAsync(
                database,
                context.TenantId,
                CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson).Scenario,
                request,
                cancellationToken);

    public Task<ProviderLicenseInventoryPage> GetLicenseInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken) =>
        MockLicensingScenarioEngine.GetPageAsync(
            database,
            context.TenantId,
            CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson).Scenario,
            request,
            cancellationToken);

    public Task<ProviderLicenseSnapshot> RefreshLicensingAsync(
        ProviderAdapterContext context,
        string userExternalId,
        CancellationToken cancellationToken) =>
        MockLicensingScenarioEngine.RefreshAsync(
            database,
            context.TenantId,
            CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson).Scenario,
            userExternalId,
            cancellationToken);
}

public sealed class UnavailableProviderAdapter(
    string code,
    string displayName,
    string version,
    bool experimental) : IProviderAdapter
{
    public ProviderDefinition Definition { get; } = new(
        code,
        displayName,
        version,
        false,
        false,
        experimental);

    public Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ProviderDiagnosticResult(
            "notConfigured",
            Definition.Version,
            CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson),
            [$"{Definition.DisplayName} is als provider geregistreerd; connectie en uitvoering horen bij een latere milestone."],
            DateTimeOffset.UtcNow));
    }

    public Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken) =>
        Task.FromResult(new ProviderInventoryPage(
            [],
            null,
            null,
            new NormalizedProviderError(
                "unsupported",
                "provider.notImplemented",
                $"{Definition.DisplayName} inventory is nog niet beschikbaar.",
                false,
                null,
                Definition.Code,
                null),
            false,
            true));
}

public static class MockProviderScenarioEngine
{
    public static async Task<ProviderInventoryPage> GetPageAsync(
        string providerCode,
        string scenario,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (scenario == "slow")
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        if (scenario == "expired-token")
        {
            return Error(providerCode, "authentication", "tokenExpired", "De delegated providersessie is verlopen.", false);
        }

        if (scenario == "wrong-tenant")
        {
            return Error(providerCode, "authorization", "wrongTenant", "De provider hoort bij een andere tenant.", false);
        }

        if (scenario == "missing-permission")
        {
            return Error(providerCode, "authorization", "missingPermission", "User.Read.All ontbreekt voor user inventory.", false);
        }

        if (scenario == "provider-unavailable")
        {
            return Error(providerCode, "provider", "providerUnavailable", "De provider is tijdelijk niet beschikbaar.", true, 1);
        }

        if (scenario == "throttling" && request.Attempt < 3)
        {
            return Error(providerCode, "throttling", "TooManyRequests", "De provider vraagt om begrensd later opnieuw proberen.", true, 0);
        }

        if (scenario == "invalid-delta-state"
            && request.Mode == "delta"
            && request.Cursor is not null
            && request.Continuation is null)
        {
            return new ProviderInventoryPage(
                [],
                null,
                null,
                new NormalizedProviderError(
                    "provider",
                    "syncStateNotFound",
                    "De delta state is ongeldig; een gecontroleerde full sync is vereist.",
                    false,
                    null,
                    providerCode,
                    null),
                true,
                true);
        }

        if (scenario == "partial-sync" && request.Continuation == "mock-partial-page-2")
        {
            return Error(
                providerCode,
                "provider",
                "partialPageFailure",
                "Een vervolgpaginarequest faalde; eerder verwerkte objecten blijven geldig.",
                false);
        }

        var secondPage = request.Continuation is "mock-page-2" or "mock-partial-page-2";
        var offset = secondPage ? 3 : 0;
        var count = secondPage ? 2 : 3;
        var items = Enumerable.Range(offset, count)
            .Select(index => Item(providerCode, index))
            .ToArray();
        if (!secondPage)
        {
            return new ProviderInventoryPage(
                items,
                scenario == "partial-sync" ? "mock-partial-page-2" : "mock-page-2",
                null,
                null,
                false,
                false);
        }

        return new ProviderInventoryPage(
            items,
            null,
            $"mock-delta:{providerCode}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}",
            null,
            false,
            true);
    }

    private static ProviderInventoryObject Item(string providerCode, int index)
    {
        var number = index + 1;
        var externalId = $"{providerCode}-m2-user-{number:000}";
        return new ProviderInventoryObject(
            externalId,
            "identity.user",
            $"M2 Inventory User {number:000}",
            $"m2.inventory.{number:000}@northwind.example",
            "active",
            "cloud",
            "low",
            "healthy",
            true,
            false,
            new Dictionary<string, object?>
            {
                ["userPrincipalName"] = $"m2.inventory.{number:000}@northwind.example",
                ["department"] = "Provider Foundation",
                ["collectionScenario"] = "mock"
            },
            1);
    }

    private static ProviderInventoryPage Error(
        string providerCode,
        string category,
        string code,
        string message,
        bool retryable,
        int? retryAfter = null) =>
        new(
            [],
            null,
            null,
            new NormalizedProviderError(
                category,
                code,
                message,
                retryable,
                retryAfter,
                providerCode,
                null),
            false,
            true);
}
