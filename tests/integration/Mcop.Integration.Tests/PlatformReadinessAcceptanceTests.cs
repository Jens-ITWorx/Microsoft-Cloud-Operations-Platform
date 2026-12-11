using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Mcop.Integration.Tests;

public sealed class PlatformReadinessAcceptanceTests
{
    [Fact]
    public void HostedLoopRegistry_IsThreadSafe_AndDetectsExpiredHeartbeats()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var registry = new HostedLoopLivenessRegistry(clock);

        Parallel.For(
            0,
            6000,
            index => registry.Heartbeat(
                PlatformHostedLoops.Required[index % PlatformHostedLoops.Required.Count]));

        Assert.All(
            registry.Snapshot(clock.UtcNow, TimeSpan.FromSeconds(5)),
            heartbeat => Assert.True(heartbeat.Healthy));

        clock.UtcNow = clock.UtcNow.AddSeconds(6);
        Assert.All(
            registry.Snapshot(clock.UtcNow, TimeSpan.FromSeconds(5)),
            heartbeat => Assert.False(heartbeat.Healthy));
    }

    [Fact]
    public async Task DatabaseFailure_MakesReadyUnavailable_WhileLiveRemainsProcessOnly()
    {
        using var factory = new ReadinessFactory(
            services =>
            {
                services.RemoveAll<IPlatformReadinessDependencyProbe>();
                services.AddSingleton<IPlatformReadinessDependencyProbe>(new FixedDependencyProbe(
                    new PlatformFastProbeResult("unavailable", "unknown", false),
                    HealthyDeepProbe()));
            });
        using var client = factory.CreateClient();

        using var live = await client.GetAsync("/health/live");
        using var ready = await client.GetAsync("/health/ready");
        var body = await ready.Content.ReadFromJsonAsync<ReadinessResponse>();

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.NotNull(body);
        Assert.Equal("unready", body.Status);
        Assert.Equal("unavailable", body.Database);
        Assert.Contains("database", body.UnhealthyComponents);
    }

    [Fact]
    public async Task StaleHostedLoop_MakesPlatformUnready()
    {
        using var factory = new ReadinessFactory(
            services =>
            {
                services.RemoveAll<IHostedLoopLivenessRegistry>();
                services.AddSingleton<IHostedLoopLivenessRegistry>(new StaleLoopRegistry(
                    PlatformHostedLoops.Workflow));
            },
            configurationOverrides: new Dictionary<string, string?>
            {
                ["MCOP_READINESS_DEEP_PROBE_INTERVAL_SECONDS"] = "0"
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready");
        var body = await response.Content.ReadFromJsonAsync<ReadinessResponse>();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotNull(body);
        Assert.Equal("stale", body.HostedLoops);
        Assert.Contains(
            $"hosted-loop:{PlatformHostedLoops.Workflow}",
            body.UnhealthyComponents);
    }

    [Fact]
    public async Task StaleExternalWorkerHeartbeat_MakesPlatformUnready()
    {
        const string workerId = "readiness-worker";
        const string imageDigest = "sha256:readiness-worker";
        using var factory = new McopWebApplicationFactory(
            "healthy",
            configurationOverrides: new Dictionary<string, string?>
            {
                ["MCOP_READINESS_REQUIRE_EXTERNAL_WORKER"] = "true",
                ["MCOP_READINESS_WORKER_STALE_SECONDS"] = "5",
                ["MCOP_READINESS_DEEP_PROBE_INTERVAL_SECONDS"] = "0",
                ["MCOP_WORKER_ID"] = workerId,
                ["MCOP_WORKER_IMAGE_DIGEST"] = imageDigest
            });
        using var client = factory.CreateClient();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            database.WorkerInstances.Add(new WorkerInstance
            {
                WorkerId = workerId,
                InstanceId = Guid.NewGuid(),
                Status = "healthy",
                ImageDigest = imageDigest,
                CatalogHash = new string('a', 64),
                ModuleLockHash = new string('b', 64),
                OperationsJson = JsonSerializer.Serialize(
                    new[]
                    {
                        new SupportedOperationDto(
                            McopConstants.MockDisableUserOperationCode,
                            McopConstants.MockDisableUserOperationVersion,
                            "mock")
                    },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                FreeSlots = 1,
                LastHeartbeatAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            });
            await database.SaveChangesAsync();
        }

        using var response = await client.GetAsync("/health/ready");
        var body = await response.Content.ReadFromJsonAsync<ReadinessResponse>();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotNull(body);
        Assert.Equal("connected", body.Database);
        Assert.Equal("stale", body.ExternalWorker);
        Assert.Contains("external-worker", body.UnhealthyComponents);
    }

    [Fact]
    public async Task ProviderFailure_RemainsFunctionallyDegraded_WhilePlatformIsReady()
    {
        using var factory = new McopWebApplicationFactory(
            "provider-unavailable",
            configurationOverrides: new Dictionary<string, string?>
            {
                ["MCOP_READINESS_DEEP_PROBE_INTERVAL_SECONDS"] = "0"
            });
        using var client = factory.CreateClient();

        var (response, body) = await WaitForStatusAsync(client, HttpStatusCode.OK);
        using (response)
        {
            Assert.Equal("ready", body.Status);
            Assert.Equal("connected", body.Database);
            // SQLite maakt het schema met EnsureCreated en meldt "schema-current";
            // PostgreSQL draait migraties en meldt "current". Beide zijn gezond.
            Assert.Contains(body.Migrations, new[] { "current", "schema-current" });
            Assert.Equal("ready", body.Keyring);
            Assert.Equal("ready", body.AuditWrite);
            Assert.Equal("healthy", body.HostedLoops);
            Assert.Equal("functional-degradation-only", body.ProviderHealth);
            Assert.Empty(body.UnhealthyComponents);
        }
    }

    private static PlatformDeepProbeResult HealthyDeepProbe() =>
        new(
            "current",
            "ready",
            "ready",
            true,
            DateTimeOffset.UtcNow);

    private static async Task<(HttpResponseMessage Response, ReadinessResponse Body)> WaitForStatusAsync(
        HttpClient client,
        HttpStatusCode expected)
    {
        HttpResponseMessage? lastResponse = null;
        ReadinessResponse? lastBody = null;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            lastResponse?.Dispose();
            lastResponse = await client.GetAsync("/health/ready");
            lastBody = await lastResponse.Content.ReadFromJsonAsync<ReadinessResponse>();
            if (lastResponse.StatusCode == expected && lastBody is not null)
            {
                return (lastResponse, lastBody);
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"Readiness bleef {lastResponse?.StatusCode}; status={lastBody?.Status}.");
    }

    private sealed class ReadinessFactory : McopWebApplicationFactory
    {
        private readonly Action<IServiceCollection> configureServices;

        public ReadinessFactory(
            Action<IServiceCollection> configureServices,
            IReadOnlyDictionary<string, string?>? configurationOverrides = null)
            : base("healthy", configurationOverrides: configurationOverrides)
        {
            this.configureServices = configureServices;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(configureServices);
        }
    }

    private sealed class FixedDependencyProbe(
        PlatformFastProbeResult fast,
        PlatformDeepProbeResult deep) : IPlatformReadinessDependencyProbe
    {
        public Task<PlatformFastProbeResult> CheckFastAsync(
            DateTimeOffset now,
            CancellationToken cancellationToken) =>
            Task.FromResult(fast);

        public Task<PlatformDeepProbeResult> CheckDeepAsync(
            DateTimeOffset now,
            CancellationToken cancellationToken) =>
            Task.FromResult(deep with { CheckedAt = now });
    }

    private sealed class StaleLoopRegistry(string staleLoop) : IHostedLoopLivenessRegistry
    {
        public void Heartbeat(string loopName)
        {
        }

        public IReadOnlyList<HostedLoopLiveness> Snapshot(
            DateTimeOffset now,
            TimeSpan staleAfter) =>
            PlatformHostedLoops.Required
                .Select(name => new HostedLoopLiveness(
                    name,
                    name == staleLoop ? now - staleAfter - TimeSpan.FromSeconds(1) : now,
                    name != staleLoop))
                .ToArray();
    }

    private sealed record ReadinessResponse(
        string Status,
        string Database,
        string Migrations,
        string Keyring,
        string AuditWrite,
        string HostedLoops,
        string ExternalWorker,
        string ProviderHealth,
        DateTimeOffset CheckedAt,
        IReadOnlyList<string> UnhealthyComponents);

    private sealed class MutableClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
    }
}
