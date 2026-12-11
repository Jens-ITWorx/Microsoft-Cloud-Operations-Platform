using Mcop.Application;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Mcop.ProviderContract.Tests;

public sealed class HybridAdProviderContractTests
{
    [Fact]
    public async Task MockCollector_IsReadOnlyAllowlistedAndTenantBound()
    {
        await using var fixture = await HybridFixture.CreateAsync("mock");
        var primary = await fixture.Adapter.GetInventoryPageAsync(
            fixture.Context(McopConstants.MockTenantId),
            new ProviderInventoryRequest(
                "full",
                McopConstants.HybridDirectoryInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);
        var customer = await fixture.Adapter.GetInventoryPageAsync(
            fixture.Context(McopConstants.MockCustomerTenantId),
            new ProviderInventoryRequest(
                "full",
                McopConstants.HybridDirectoryInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(primary.Error);
        Assert.Null(customer.Error);
        Assert.True(primary.Completed);
        Assert.True(customer.Completed);
        Assert.All(primary.Items, item =>
        {
            Assert.StartsWith("hybrid.", item.ObjectType, StringComparison.Ordinal);
            Assert.Equal("hybridOnPremises", item.SourceOfAuthority);
            Assert.Equal("hybrid-worker", item.CollectionMethod);
            Assert.False(item.Properties.ContainsKey("password"));
            Assert.False(item.Properties.ContainsKey("token"));
        });
        Assert.DoesNotContain(primary.Items, item => item.DisplayName == "FAB-LT-001");
        Assert.Contains(customer.Items, item => item.DisplayName == "FAB-LT-001");
        Assert.Contains(customer.Items, item =>
            item.ExternalId == "mock-user-001"
            && item.DisplayName == "Mila Jansen");

        var diagnostic = await fixture.Adapter.DiagnoseAsync(
            fixture.Context(McopConstants.MockCustomerTenantId),
            CancellationToken.None);
        Assert.Equal("connected", diagnostic.Status);
        Assert.False(diagnostic.ObservedState.LiveWritesEnabled);
        Assert.Contains(diagnostic.Diagnostics, item =>
            item.Contains("read-only", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task UnknownScopeAndLiveCentralFallback_AreFailClosed()
    {
        await using var mockFixture = await HybridFixture.CreateAsync("mock");
        var invalid = await mockFixture.Adapter.GetInventoryPageAsync(
            mockFixture.Context(McopConstants.MockTenantId),
            new ProviderInventoryRequest("full", "domain-admin", null, null, 1),
            CancellationToken.None);
        Assert.Equal("hybrid.scopeUnsupported", invalid.Error?.Code);
        Assert.False(invalid.Error?.Retryable);

        await using var liveFixture = await HybridFixture.CreateAsync("live");
        var live = await liveFixture.Adapter.GetInventoryPageAsync(
            liveFixture.Context(McopConstants.MockTenantId),
            new ProviderInventoryRequest(
                "full",
                McopConstants.HybridDirectoryInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);
        Assert.Equal("hybrid.workerRequired", live.Error?.Code);
        Assert.Empty(live.Items);
    }

    private sealed class HybridFixture(
        SqliteConnection connection,
        McopDbContext database,
        HybridAdProviderAdapter adapter) : IAsyncDisposable
    {
        public HybridAdProviderAdapter Adapter { get; } = adapter;

        public static async Task<HybridFixture> CreateAsync(string profile)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<McopDbContext>()
                .UseSqlite(connection)
                .Options;
            var database = new McopDbContext(options);
            await database.Database.EnsureCreatedAsync();
            await MockTenantSeeder.SeedAsync(database, "healthy", CancellationToken.None);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["MCOP_PROFILE"] = profile
                })
                .Build();
            return new HybridFixture(
                connection,
                database,
                new HybridAdProviderAdapter(database, configuration));
        }

        public ProviderAdapterContext Context(Guid tenantId)
        {
            var tenant = database.Tenants.Single(item => item.Id == tenantId);
            var connection = database.ProviderConnections.Single(item =>
                item.TenantId == tenantId
                && item.ProviderCode == McopConstants.HybridAdProviderCode);
            return new ProviderAdapterContext(
                tenantId,
                McopConstants.MockActorId,
                tenant.ExternalTenantId,
                connection,
                null);
        }

        public async ValueTask DisposeAsync()
        {
            await database.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
