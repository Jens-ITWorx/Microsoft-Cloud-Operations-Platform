using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class InventoryRunDurabilityAcceptanceTests
{
    private static readonly DateTimeOffset Baseline = new(2026, 8, 15, 2, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ExistingIdentityRefreshEndpoint_TransitionsQueuedRunToTerminal()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        using var session = await client.GetAsync("/api/v1/session");
        session.EnsureSuccessStatusCode();
        var csrf = session.Headers.GetValues("X-CSRF-Token").Single();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/security/governance/sync")
        {
            Content = JsonContent.Create(new { sections = new[] { "roles" } })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var batch = await response.Content.ReadFromJsonAsync<IdentityGovernanceSyncBatchDto>(JsonOptions);
        var runId = Assert.Single(batch!.Runs).Id;

        InventorySyncRun? terminal = null;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            using var scope = factory.Services.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            terminal = await database.InventorySyncRuns.AsNoTracking().SingleAsync(item => item.Id == runId);
            if (terminal.Status is not ("queued" or "running" or "cancelRequested"))
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(terminal);
        Assert.Equal("succeeded", terminal.Status);
        Assert.True(terminal.Attempt >= 1);
        Assert.NotNull(terminal.LeaseId);
        Assert.NotNull(terminal.LeaseExpiresAt);
        Assert.NotNull(terminal.CompletedAt);
    }

    [Fact]
    public async Task ActiveLease_IsNotReclaimed_ButStaleLeaseIsPeriodicallyReconciled()
    {
        await using var fixture = await InventoryFixture.CreateAsync();
        var runId = await fixture.AddRunAsync(fixture.TenantA, "scope-a", Baseline);
        var claim = await fixture.ClaimAsync("worker-a", Baseline);
        Assert.NotNull(claim);
        Assert.Equal(runId, claim!.Id);

        await fixture.HeartbeatAsync(claim, Baseline.AddSeconds(30));
        Assert.Equal(0, await fixture.ReconcileAsync(Baseline.AddSeconds(60)));
        Assert.Equal("running", (await fixture.ReadRunAsync(runId)).Status);

        var staleAt = claim.LeaseExpiresAt!.Value.AddMilliseconds(1);
        Assert.Equal(1, await fixture.ReconcileAsync(staleAt));
        var recovered = await fixture.ReadRunAsync(runId);
        Assert.Equal("queued", recovered.Status);
        Assert.NotNull(recovered.NextAttemptAt);
        Assert.Contains("inventory.leaseExpired", recovered.ErrorsJson, StringComparison.Ordinal);
        Assert.Null(await fixture.ClaimAsync("worker-b", staleAt));

        var reclaimed = await fixture.ClaimAsync("worker-b", recovered.NextAttemptAt!.Value.AddMilliseconds(1));
        Assert.NotNull(reclaimed);
        Assert.NotEqual(claim.LeaseId, reclaimed!.LeaseId);
        Assert.Equal(2, reclaimed.Attempt);
    }

    [Fact]
    public async Task CrashAfterUpsert_ReplaysIdempotently_AndOldLeaseCannotOverwriteCompletion()
    {
        await using var fixture = await InventoryFixture.CreateAsync();
        var runId = await fixture.AddRunAsync(fixture.TenantA, "scope-a", Baseline);
        var first = await fixture.ClaimAsync("worker-a", Baseline);
        Assert.NotNull(first);
        var item = InventoryObject("durable-object");

        await fixture.UpsertPageAsync(first!, [item], Baseline.AddSeconds(1));
        var expiredAt = first.LeaseExpiresAt!.Value.AddMilliseconds(1);
        Assert.Equal(1, await fixture.ReconcileAsync(expiredAt));
        var queued = await fixture.ReadRunAsync(runId);
        var second = await fixture.ClaimAsync("worker-b", queued.NextAttemptAt!.Value.AddMilliseconds(1));
        Assert.NotNull(second);

        var oldCompletion = await Assert.ThrowsAsync<McopProblemException>(() => fixture.FinalizeAsync(
            first,
            "failed",
            new InventoryScopeHealthUpdate("unavailable", "critical", "late-old-worker"),
            queued.NextAttemptAt.Value.AddSeconds(1)));
        Assert.Equal("inventory.leaseInvalid", oldCompletion.Code);

        await fixture.UpsertPageAsync(second!, [item], queued.NextAttemptAt.Value.AddSeconds(2));
        Assert.True(await fixture.FinalizeAsync(
            second,
            "succeeded",
            new InventoryScopeHealthUpdate("connected", "healthy", "scope-a recovered"),
            queued.NextAttemptAt.Value.AddSeconds(3)));
        Assert.False(await fixture.FinalizeAsync(
            second,
            "succeeded",
            new InventoryScopeHealthUpdate("connected", "healthy", "scope-a recovered"),
            queued.NextAttemptAt.Value.AddSeconds(3)));

        var persistedObject = Assert.Single(await fixture.ReadObjectsAsync());
        Assert.Equal(1, persistedObject.InventoryVersion);
        Assert.Equal(second.Id, persistedObject.LastSyncRunId);
        Assert.Equal("succeeded", (await fixture.ReadRunAsync(runId)).Status);
    }

    [Fact]
    public async Task DelayedOrBusyTenant_DoesNotBlockAnotherTenantOrProvider()
    {
        await using var fixture = await InventoryFixture.CreateAsync();
        var tenantB = await fixture.AddTenantAsync("tenant-b", "connected");
        var delayed = await fixture.AddRunAsync(
            fixture.TenantA,
            "scope-delayed",
            Baseline,
            Baseline.AddMinutes(5));
        var busy = await fixture.AddRunAsync(fixture.TenantA, "scope-busy", Baseline.AddMilliseconds(1));
        var independent = await fixture.AddRunAsync(tenantB, "scope-independent", Baseline.AddMilliseconds(2));

        var first = await fixture.ClaimAsync("worker-a", Baseline.AddSeconds(1));
        Assert.NotNull(first);
        Assert.Equal(busy, first!.Id);
        var second = await fixture.ClaimAsync("worker-b", Baseline.AddSeconds(1));
        Assert.NotNull(second);
        Assert.Equal(independent, second!.Id);
        Assert.NotEqual(delayed, second.Id);
        Assert.Null(await fixture.ClaimAsync("worker-c", Baseline.AddSeconds(1)));
    }

    [Fact]
    public async Task RetryBackoff_IsPersistedBounded_Idempotent_AndDoesNotCauseHeadOfLineBlocking()
    {
        await using var fixture = await InventoryFixture.CreateAsync();
        var retryRunId = await fixture.AddRunAsync(fixture.TenantA, "scope-retry", Baseline);
        var claim = await fixture.ClaimAsync("worker-a", Baseline.AddSeconds(1));
        Assert.NotNull(claim);
        Assert.Equal(retryRunId, claim!.Id);
        var independentRunId = await fixture.AddRunAsync(
            fixture.TenantA,
            "scope-independent",
            Baseline.AddMilliseconds(1));
        var retryAt = InventoryRunDurabilityPolicy.NextAttemptAt(
            claim.Id,
            claim.Attempt,
            Baseline.AddSeconds(2),
            retryAfterSeconds: 10);

        Assert.True(await fixture.RequeueAsync(claim, retryAt, Baseline.AddSeconds(2)));
        Assert.False(await fixture.RequeueAsync(claim, retryAt, Baseline.AddSeconds(2)));
        Assert.InRange(
            retryAt - Baseline.AddSeconds(2),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(11));
        Assert.Equal(retryAt, (await fixture.ReadRunAsync(retryRunId)).NextAttemptAt);

        var independent = await fixture.ClaimAsync("worker-b", Baseline.AddSeconds(3));
        Assert.NotNull(independent);
        Assert.Equal(independentRunId, independent!.Id);
        Assert.NotEqual(retryRunId, independent.Id);
    }

    [Fact]
    public async Task TwoWorkers_RacingSameTenantProvider_ProduceOneActiveLease()
    {
        await using var fixture = await InventoryFixture.CreateAsync();
        await fixture.AddRunAsync(fixture.TenantA, "scope-a", Baseline);
        await fixture.AddRunAsync(fixture.TenantA, "scope-b", Baseline.AddMilliseconds(1));

        var claims = await Task.WhenAll(
            fixture.ClaimAsync("worker-a", Baseline.AddSeconds(1)),
            fixture.ClaimAsync("worker-b", Baseline.AddSeconds(1)));

        Assert.Single(claims, item => item is not null);
        Assert.Equal(1, await fixture.CountActiveRunsAsync(fixture.TenantA, McopConstants.GraphProviderCode));
    }

    [Fact]
    public async Task ScopeHealthAggregate_IsOrderIndependent_AndSuccessCannotEraseOtherScopeFailure()
    {
        var failure = new InventoryScopeHealthUpdate("unavailable", "critical", "scope-a outage");
        var success = new InventoryScopeHealthUpdate("connected", "healthy", "scope-b healthy");
        await using var failureFirst = await InventoryFixture.CreateAsync();
        await failureFirst.CompleteScopeAsync("scope-a", "failed", failure, Baseline.AddSeconds(1));
        await failureFirst.CompleteScopeAsync("scope-b", "succeeded", success, Baseline.AddSeconds(2));
        await failureFirst.UpdateProviderDiagnosticAsync("connected", Baseline.AddSeconds(3));
        var firstAggregate = await failureFirst.ReadProviderAggregateAsync();

        await using var successFirst = await InventoryFixture.CreateAsync();
        await successFirst.CompleteScopeAsync("scope-b", "succeeded", success, Baseline.AddSeconds(1));
        await successFirst.CompleteScopeAsync("scope-a", "failed", failure, Baseline.AddSeconds(2));
        var secondAggregate = await successFirst.ReadProviderAggregateAsync();

        Assert.Equal("degraded", firstAggregate.Status);
        Assert.Equal(firstAggregate.Status, secondAggregate.Status);
        Assert.Equal(firstAggregate.Scopes, secondAggregate.Scopes);
        Assert.Equal(
            ["scope-a: unavailable", "scope-b: connected"],
            firstAggregate.Scopes);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("notConfigured")]
    public async Task InactiveProviderStatus_IsNotOverwrittenByInventoryScopeFailure(string inactiveStatus)
    {
        await using var fixture = await InventoryFixture.CreateAsync(inactiveStatus);
        await fixture.CompleteScopeAsync(
            "scope-a",
            "failed",
            new InventoryScopeHealthUpdate("unavailable", "critical", "inactive scope failure"),
            Baseline.AddSeconds(1));
        await fixture.UpdateProviderDiagnosticAsync("connected", Baseline.AddSeconds(2));

        Assert.Equal(inactiveStatus, (await fixture.ReadProviderAggregateAsync()).Status);
    }

    private static ProviderInventoryObject InventoryObject(string externalId) => new(
        externalId,
        "identity.user",
        "Durable user",
        $"{externalId}@example.invalid",
        "active",
        "cloud",
        "low",
        "healthy",
        true,
        false,
        new Dictionary<string, object?>(),
        1);

    private sealed class InventoryFixture : IAsyncDisposable
    {
        private readonly SqliteConnection keeper;
        private readonly DbContextOptions<McopDbContext> options;
        private readonly IConfiguration configuration = new ConfigurationBuilder().Build();
        private readonly Dictionary<Guid, Guid> actorIds = [];

        private InventoryFixture(SqliteConnection keeper, DbContextOptions<McopDbContext> options)
        {
            this.keeper = keeper;
            this.options = options;
        }

        public Guid TenantA { get; private set; }

        public static async Task<InventoryFixture> CreateAsync(string providerStatus = "connected")
        {
            var name = $"inventory-durability-{Guid.NewGuid():N}";
            var connectionString = $"Data Source={name};Mode=Memory;Cache=Shared;Pooling=False;Default Timeout=30";
            var keeper = new SqliteConnection(connectionString);
            await keeper.OpenAsync();
            var options = new DbContextOptionsBuilder<McopDbContext>()
                .UseSqlite(connectionString)
                .Options;
            var fixture = new InventoryFixture(keeper, options);
            await using var database = fixture.CreateContext();
            await database.Database.EnsureCreatedAsync();
            fixture.TenantA = await fixture.AddTenantAsync("tenant-a", providerStatus);
            return fixture;
        }

        public async Task<Guid> AddTenantAsync(string code, string providerStatus)
        {
            var tenantId = Guid.NewGuid();
            var actorId = Guid.NewGuid();
            await using var database = CreateContext();
            database.Tenants.Add(new Tenant
            {
                Id = tenantId,
                ExternalTenantId = $"{code}-{tenantId:N}",
                DisplayName = code,
                PrimaryDomain = $"{code}.example.invalid",
                Environment = "test",
                Mode = "read-only",
                Cloud = "public",
                CreatedAt = Baseline,
                ConcurrencyVersion = 1
            });
            database.PlatformUsers.Add(new PlatformUser
            {
                Id = actorId,
                TenantId = tenantId,
                DirectoryExternalId = $"actor-{actorId:N}",
                DisplayName = $"{code} actor",
                Email = $"{code}@example.invalid",
                RolesJson = "[]"
            });
            database.ProviderConnections.Add(new ProviderConnection
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                ProviderCode = McopConstants.GraphProviderCode,
                AuthMode = "delegated",
                Status = providerStatus,
                ConfigurationJson = "{}",
                HealthJson = "{}",
                ModuleOrApiVersionsJson = "{}",
                RowVersion = 1,
                CreatedAt = Baseline,
                UpdatedAt = Baseline
            });
            await database.SaveChangesAsync();
            actorIds[tenantId] = actorId;
            return tenantId;
        }

        public async Task<Guid> AddRunAsync(
            Guid tenantId,
            string scope,
            DateTimeOffset startedAt,
            DateTimeOffset? nextAttemptAt = null)
        {
            var run = new InventorySyncRun
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                ProviderCode = McopConstants.GraphProviderCode,
                Scope = scope,
                Mode = "full",
                Status = "queued",
                RequestedBy = actorIds[tenantId],
                StartedAt = startedAt,
                CountsJson = "{}",
                ErrorsJson = "[]",
                CorrelationId = $"inventory-durability-{Guid.NewGuid():N}",
                NextAttemptAt = nextAttemptAt
            };
            await using var database = CreateContext();
            database.InventorySyncRuns.Add(run);
            await database.SaveChangesAsync();
            return run.Id;
        }

        public async Task<InventorySyncRun?> ClaimAsync(string owner, DateTimeOffset now)
        {
            await using var database = CreateContext();
            return await Store(database).ClaimNextSyncRunAsync(owner, now, CancellationToken.None);
        }

        public async Task HeartbeatAsync(InventorySyncRun run, DateTimeOffset now)
        {
            await using var database = CreateContext();
            await Store(database).HeartbeatSyncRunLeaseAsync(run, now, CancellationToken.None);
        }

        public async Task<int> ReconcileAsync(DateTimeOffset now)
        {
            await using var database = CreateContext();
            return await Store(database).ReconcileExpiredSyncRunsAsync(now, CancellationToken.None);
        }

        public async Task UpsertPageAsync(
            InventorySyncRun run,
            IReadOnlyList<ProviderInventoryObject> items,
            DateTimeOffset now)
        {
            await using var database = CreateContext();
            await Store(database).UpsertInventoryPageAsync(run, items, now, CancellationToken.None);
        }

        public async Task<bool> FinalizeAsync(
            InventorySyncRun run,
            string status,
            InventoryScopeHealthUpdate scopeHealth,
            DateTimeOffset now)
        {
            await using var database = CreateContext();
            return await Store(database).FinalizeSyncRunAsync(
                run,
                status,
                new Dictionary<string, int>(),
                [],
                now,
                scopeHealth,
                Audit(run, status, now),
                CancellationToken.None);
        }

        public async Task<bool> RequeueAsync(
            InventorySyncRun run,
            DateTimeOffset nextAttemptAt,
            DateTimeOffset now)
        {
            await using var database = CreateContext();
            return await Store(database).RequeueSyncRunAsync(
                run,
                new Dictionary<string, int>(),
                [new NormalizedProviderError(
                    "provider",
                    "TooManyRequests",
                    "Provider vraagt om later opnieuw te proberen.",
                    true,
                    10,
                    run.ProviderCode,
                    null)],
                now,
                nextAttemptAt,
                new InventoryScopeHealthUpdate("degraded", "attention", "Retry ingepland."),
                CancellationToken.None);
        }

        public async Task CompleteScopeAsync(
            string scope,
            string status,
            InventoryScopeHealthUpdate scopeHealth,
            DateTimeOffset now)
        {
            var runId = await AddRunAsync(TenantA, scope, now.AddMilliseconds(-10));
            var claim = await ClaimAsync($"worker-{scope}", now);
            Assert.NotNull(claim);
            Assert.Equal(runId, claim!.Id);
            Assert.True(await FinalizeAsync(claim, status, scopeHealth, now.AddMilliseconds(1)));
        }

        public async Task UpdateProviderDiagnosticAsync(string status, DateTimeOffset now)
        {
            await using var database = CreateContext();
            var connection = await database.ProviderConnections.AsNoTracking()
                .SingleAsync(item => item.TenantId == TenantA && item.ProviderCode == McopConstants.GraphProviderCode);
            await Store(database).UpdateProviderConnectionAsync(
                TenantA,
                connection.Id,
                new ProviderConnectionUpdate(
                    connection.AuthMode,
                    status,
                    connection.ConfigurationJson,
                    JsonSerializer.Serialize(new { diagnostics = new[] { $"provider diagnostic {status}" } }, JsonOptions),
                    connection.ModuleOrApiVersionsJson,
                    now,
                    status == "connected" ? now : connection.LastSuccessAt,
                    now),
                null,
                CancellationToken.None);
        }

        public async Task<InventorySyncRun> ReadRunAsync(Guid runId)
        {
            await using var database = CreateContext();
            return await database.InventorySyncRuns.AsNoTracking().SingleAsync(item => item.Id == runId);
        }

        public async Task<IReadOnlyList<ManagedObject>> ReadObjectsAsync()
        {
            await using var database = CreateContext();
            return await database.ManagedObjects.AsNoTracking().OrderBy(item => item.Id).ToListAsync();
        }

        public async Task<int> CountActiveRunsAsync(Guid tenantId, string providerCode)
        {
            await using var database = CreateContext();
            return await database.InventorySyncRuns.CountAsync(item =>
                item.TenantId == tenantId
                && item.ProviderCode == providerCode
                && (item.Status == "running" || item.Status == "cancelRequested"));
        }

        public async Task<(string Status, string[] Scopes)> ReadProviderAggregateAsync()
        {
            await using var database = CreateContext();
            var connection = await database.ProviderConnections.AsNoTracking()
                .SingleAsync(item => item.TenantId == TenantA && item.ProviderCode == McopConstants.GraphProviderCode);
            var scopes = await database.ProviderInventoryScopeHealth.AsNoTracking()
                .Where(item => item.TenantId == TenantA && item.ProviderCode == McopConstants.GraphProviderCode)
                .OrderBy(item => item.Scope)
                .Select(item => $"{item.Scope}: {item.ConnectivityStatus}")
                .ToArrayAsync();
            return (connection.Status, scopes);
        }

        public ValueTask DisposeAsync() => keeper.DisposeAsync();

        private McopDbContext CreateContext() => new(options);

        private EfMcopStore Store(McopDbContext database) => new(
            database,
            new TestActorContextAccessor(actorIds.Values.FirstOrDefault()),
            configuration);

        private static AuditEvent Audit(InventorySyncRun run, string status, DateTimeOffset now) => new()
        {
            Id = Guid.NewGuid(),
            TenantId = run.TenantId,
            ActorId = run.RequestedBy,
            OccurredAt = now,
            EventType = "InventoryDurabilityTestCompleted",
            TargetType = "inventory.syncRun",
            TargetId = run.Id.ToString("D"),
            CorrelationId = run.CorrelationId,
            Classification = "internal",
            Summary = $"Inventory durability fixture {status}.",
            PayloadJson = "{}",
            PayloadHash = new string('a', 64)
        };
    }

    private sealed class TestActorContextAccessor(Guid actorId) : IActorContextAccessor
    {
        public ActorContext Current { get; } = new(
            actorId,
            $"actor-{actorId:N}",
            "Inventory durability actor",
            "inventory-durability@example.invalid",
            []);
    }
}
