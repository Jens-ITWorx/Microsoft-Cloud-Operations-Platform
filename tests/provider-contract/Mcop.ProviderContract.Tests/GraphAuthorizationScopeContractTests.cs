using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Mcop.ProviderContract.Tests;

public sealed class GraphAuthorizationScopeContractTests
{
    [Fact]
    public async Task ControlledPilotReadGroups_RequestAllReadScopesAndNoWriteScope()
    {
        var protector = new RecordingProtector();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MCOP_PROFILE"] = "mock",
                ["MCOP_PUBLIC_ORIGIN"] = "http://localhost:3000"
            })
            .Build();
        var client = new GraphAuthorizationClient(
            configuration,
            protector,
            null!,
            null!);
        var tenant = new Tenant
        {
            Id = Guid.NewGuid(),
            ExternalTenantId = "pilot.example",
            DisplayName = "Pilot",
            PrimaryDomain = "pilot.example",
            Environment = "test",
            Mode = "read-only",
            Cloud = "public",
            CreatedAt = DateTimeOffset.UtcNow,
            ConcurrencyVersion = 1
        };
        var connection = new ProviderConnection
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            ProviderCode = McopConstants.GraphProviderCode,
            AuthMode = "delegated",
            Status = "notConfigured",
            ConfigurationJson = "{}",
            HealthJson = "{}",
            ModuleOrApiVersionsJson = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var actor = new ActorContext(
            Guid.NewGuid(),
            "pilot-operator",
            "Pilot Operator",
            "pilot-operator@example.invalid",
            [McopConstants.CloudAdministratorRole]);

        await client.StartAsync(
            tenant,
            actor,
            connection,
            [
                "identity-read",
                "identity-governance-read",
                "licensing-read",
                "collaboration-read",
                "devices-read",
                "security-operations-read"
            ],
            "/settings/providers",
            CancellationToken.None);

        using var document = JsonDocument.Parse(protector.LastPlaintext);
        var scopes = document.RootElement.GetProperty("scopes")
            .EnumerateArray()
            .Select(item => item.GetString()!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var required in new[]
                 {
                     "User.Read.All",
                     "GroupMember.Read.All",
                     "Organization.Read.All",
                     "LicenseAssignment.Read.All",
                     "Team.ReadBasic.All",
                     "Sites.Read.All",
                     "Reports.Read.All",
                     "DeviceManagementManagedDevices.Read.All",
                     "ServiceHealth.Read.All",
                     "SecurityIncident.Read.All",
                     "SecurityAlert.Read.All",
                     "eDiscovery.Read.All",
                     "RecordsManagement.Read.All"
                 })
        {
            Assert.Contains(required, scopes);
        }

        Assert.DoesNotContain(scopes, scope =>
            scope.Contains("ReadWrite", StringComparison.OrdinalIgnoreCase)
            || scope.Contains("PrivilegedOperations", StringComparison.OrdinalIgnoreCase)
            || scope is "User.Create"
                or "User.EnableDisableAccount.All"
                or "User.ReadUpdate.All"
                or "User.RevokeSessions.All");
    }

    private sealed class RecordingProtector : ISecretProtector
    {
        public string CurrentKeyId => "test-key";

        public byte[] LastPlaintext { get; private set; } = [];

        public byte[] Protect(string purpose, ReadOnlySpan<byte> plaintext)
        {
            LastPlaintext = plaintext.ToArray();
            return [1];
        }

        public byte[] Unprotect(string purpose, ReadOnlySpan<byte> protectedPayload, string keyId) =>
            throw new NotSupportedException();
    }
}
