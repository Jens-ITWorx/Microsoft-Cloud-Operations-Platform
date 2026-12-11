using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mcop.Infrastructure;

public static class PlatformHostedLoops
{
    public const string Inventory = "inventory-run";
    public const string IdentityAction = "identity-action";
    public const string Workflow = "workflow-run";
    public const string OperationalExport = "operational-export";
    public const string OperationsPlatform = "operations-platform";
    public const string SetupCompletion = "setup-completion";

    public static readonly IReadOnlyList<string> Required =
    [
        Inventory,
        IdentityAction,
        Workflow,
        OperationalExport,
        OperationsPlatform,
        SetupCompletion
    ];
}

public sealed record HostedLoopLiveness(
    string Name,
    DateTimeOffset? LastHeartbeatAt,
    bool Healthy);

public interface IHostedLoopLivenessRegistry
{
    void Heartbeat(string loopName);

    IReadOnlyList<HostedLoopLiveness> Snapshot(
        DateTimeOffset now,
        TimeSpan staleAfter);
}

public sealed class HostedLoopLivenessRegistry(IClock clock) : IHostedLoopLivenessRegistry
{
    private sealed class LoopState
    {
        public long LastHeartbeatUtcTicks;
    }

    private readonly ConcurrentDictionary<string, LoopState> loops = new(
        PlatformHostedLoops.Required.ToDictionary(
            name => name,
            _ => new LoopState(),
            StringComparer.Ordinal));

    public void Heartbeat(string loopName)
    {
        if (!loops.TryGetValue(loopName, out var state))
        {
            throw new InvalidOperationException($"Unknown hosted loop '{loopName}'.");
        }

        Interlocked.Exchange(ref state.LastHeartbeatUtcTicks, clock.UtcNow.UtcDateTime.Ticks);
    }

    public IReadOnlyList<HostedLoopLiveness> Snapshot(
        DateTimeOffset now,
        TimeSpan staleAfter) =>
        PlatformHostedLoops.Required
            .Select(name =>
            {
                var ticks = Interlocked.Read(ref loops[name].LastHeartbeatUtcTicks);
                var heartbeat = ticks == 0
                    ? (DateTimeOffset?)null
                    : new DateTimeOffset(ticks, TimeSpan.Zero);
                return new HostedLoopLiveness(
                    name,
                    heartbeat,
                    heartbeat is not null
                    && heartbeat <= now
                    && now - heartbeat <= staleAfter);
            })
            .ToArray();
}

public sealed record PlatformFastProbeResult(
    string Database,
    string ExternalWorker,
    bool Healthy);

public sealed record PlatformDeepProbeResult(
    string Migrations,
    string Keyring,
    string AuditWrite,
    bool Healthy,
    DateTimeOffset CheckedAt)
{
    public static PlatformDeepProbeResult Unknown(DateTimeOffset now) =>
        new("unknown", "unknown", "unknown", false, now);
}

public interface IPlatformReadinessDependencyProbe
{
    Task<PlatformFastProbeResult> CheckFastAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task<PlatformDeepProbeResult> CheckDeepAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken);
}

public sealed record PlatformReadinessSnapshot(
    bool Ready,
    DateTimeOffset CheckedAt,
    string Database,
    string Migrations,
    string Keyring,
    string AuditWrite,
    string HostedLoops,
    string ExternalWorker,
    IReadOnlyList<string> UnhealthyComponents);

public sealed class PlatformReadinessOptions
{
    public required TimeSpan HostedLoopStaleAfter { get; init; }

    public required TimeSpan ExternalWorkerStaleAfter { get; init; }

    public required TimeSpan DeepProbeInterval { get; init; }

    public required bool RequireExternalWorker { get; init; }

    public required bool RequirePersistentKeyring { get; init; }

    public required string ExpectedWorkerId { get; init; }

    public string? ExpectedWorkerImageDigest { get; init; }

    public string? DataProtectionKeysPath { get; init; }

    public static PlatformReadinessOptions FromConfiguration(
        IConfiguration configuration,
        IHostEnvironment environment) =>
        new()
        {
            HostedLoopStaleAfter = ReadSeconds(
                configuration,
                "MCOP_READINESS_HOSTED_LOOP_STALE_SECONDS",
                180,
                5,
                1800),
            ExternalWorkerStaleAfter = ReadSeconds(
                configuration,
                "MCOP_READINESS_WORKER_STALE_SECONDS",
                60,
                5,
                600),
            DeepProbeInterval = ReadSeconds(
                configuration,
                "MCOP_READINESS_DEEP_PROBE_INTERVAL_SECONDS",
                300,
                0,
                3600),
            RequireExternalWorker = ReadBoolean(
                configuration,
                "MCOP_READINESS_REQUIRE_EXTERNAL_WORKER",
                defaultValue: true),
            RequirePersistentKeyring = ReadBoolean(
                configuration,
                "MCOP_READINESS_REQUIRE_PERSISTENT_KEYRING",
                defaultValue: !environment.IsDevelopment() && environment.EnvironmentName != "Testing"),
            ExpectedWorkerId = configuration["MCOP_WORKER_ID"]?.Trim() is { Length: > 0 } workerId
                ? workerId
                : "worker-01",
            ExpectedWorkerImageDigest = configuration["MCOP_WORKER_IMAGE_DIGEST"]?.Trim() is { Length: > 0 } digest
                ? digest
                : null,
            DataProtectionKeysPath = configuration["MCOP_DATA_PROTECTION_KEYS_PATH"]?.Trim() is { Length: > 0 } path
                ? Path.GetFullPath(path)
                : null
        };

    private static TimeSpan ReadSeconds(
        IConfiguration configuration,
        string key,
        int defaultValue,
        int minimum,
        int maximum)
    {
        var seconds = int.TryParse(configuration[key], out var configured)
            ? Math.Clamp(configured, minimum, maximum)
            : defaultValue;
        return TimeSpan.FromSeconds(seconds);
    }

    private static bool ReadBoolean(
        IConfiguration configuration,
        string key,
        bool defaultValue) =>
        bool.TryParse(configuration[key], out var configured)
            ? configured
            : defaultValue;
}

public sealed class PlatformReadinessDependencyProbe(
    IServiceScopeFactory scopeFactory,
    IDataProtectionProvider dataProtectionProvider,
    PlatformReadinessOptions options,
    ILogger<PlatformReadinessDependencyProbe> logger) : IPlatformReadinessDependencyProbe
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<PlatformFastProbeResult> CheckFastAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            if (!await database.Database.CanConnectAsync(cancellationToken))
            {
                return new PlatformFastProbeResult("unavailable", "unknown", false);
            }

            if (!options.RequireExternalWorker)
            {
                return new PlatformFastProbeResult("connected", "not-required", true);
            }

            var worker = await database.WorkerInstances.AsNoTracking().SingleOrDefaultAsync(
                item => item.WorkerId == options.ExpectedWorkerId,
                cancellationToken);
            var workerStatus = WorkerStatus(worker, now);
            return new PlatformFastProbeResult(
                "connected",
                workerStatus,
                workerStatus == "healthy");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                "Platform readiness database probe failed with normalized type {ExceptionType}.",
                exception.GetType().Name);
            return new PlatformFastProbeResult("unavailable", "unknown", false);
        }
    }

    public async Task<PlatformDeepProbeResult> CheckDeepAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var migrations = "unknown";
        var keyring = "unknown";
        var auditWrite = "unknown";
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            if (database.Database.IsSqlite())
            {
                migrations = "schema-current";
            }
            else
            {
                var known = database.Database.GetMigrations()
                    .ToHashSet(StringComparer.Ordinal);
                var applied = await database.Database.GetAppliedMigrationsAsync(cancellationToken);
                if (applied.Any(migration => !known.Contains(migration)))
                {
                    migrations = "incompatible";
                    return new PlatformDeepProbeResult(migrations, keyring, auditWrite, false, now);
                }

                var pending = await database.Database.GetPendingMigrationsAsync(cancellationToken);
                migrations = pending.Any() ? "pending" : "current";
                if (migrations == "pending")
                {
                    return new PlatformDeepProbeResult(migrations, keyring, auditWrite, false, now);
                }
            }

            keyring = ValidateKeyring();
            if (keyring != "ready")
            {
                return new PlatformDeepProbeResult(migrations, keyring, auditWrite, false, now);
            }

            await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
            var payload = JsonSerializer.Serialize(
                new { kind = "platform-readiness", durable = false },
                JsonOptions);
            database.AuditEvents.Add(new AuditEvent
            {
                Id = Guid.NewGuid(),
                TenantId = Guid.Empty,
                ActorId = null,
                OccurredAt = now,
                EventType = "PlatformReadinessAuditWriteProbe",
                TargetType = "platform",
                TargetId = null,
                CorrelationId = $"platform-readiness:{Guid.NewGuid():N}",
                Classification = "internal",
                Summary = "Transactionele audit-writeprobe voor platformreadiness.",
                PayloadJson = payload,
                PayloadHash = Hash(payload)
            });
            await database.SaveChangesAsync(cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
            auditWrite = "ready";
            return new PlatformDeepProbeResult(migrations, keyring, auditWrite, true, now);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                "Platform deep readiness probe failed with normalized type {ExceptionType}.",
                exception.GetType().Name);
            return new PlatformDeepProbeResult(migrations, keyring, auditWrite, false, now);
        }
    }

    private string WorkerStatus(WorkerInstance? worker, DateTimeOffset now)
    {
        if (worker is null)
        {
            return "missing";
        }

        if (!string.Equals(worker.Status, "healthy", StringComparison.Ordinal)
            || worker.LastHeartbeatAt > now
            || now - worker.LastHeartbeatAt > options.ExternalWorkerStaleAfter)
        {
            return "stale";
        }

        if (string.IsNullOrWhiteSpace(worker.ImageDigest)
            || (options.ExpectedWorkerImageDigest is not null
                && !string.Equals(
                    worker.ImageDigest,
                    options.ExpectedWorkerImageDigest,
                    StringComparison.Ordinal))
            || !IsSha256(worker.CatalogHash)
            || !IsSha256(worker.ModuleLockHash))
        {
            return "identity-invalid";
        }

        try
        {
            var operations = JsonSerializer.Deserialize<SupportedOperationDto[]>(
                worker.OperationsJson,
                JsonOptions) ?? [];
            return WorkerCatalogPolicy.IsAllowed(operations)
                ? "healthy"
                : "catalog-invalid";
        }
        catch (JsonException)
        {
            return "catalog-invalid";
        }
    }

    private string ValidateKeyring()
    {
        if (options.RequirePersistentKeyring)
        {
            if (options.DataProtectionKeysPath is null
                || !Directory.Exists(options.DataProtectionKeysPath))
            {
                return "unavailable";
            }

            var keyFile = Directory.EnumerateFiles(
                    options.DataProtectionKeysPath,
                    "key-*.xml")
                .FirstOrDefault();
            if (keyFile is null)
            {
                return "unavailable";
            }

            using (var stream = File.Open(
                       keyFile,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                _ = stream.ReadByte();
            }

            var writeProbe = Path.Combine(
                options.DataProtectionKeysPath,
                $".readiness-{Guid.NewGuid():N}.tmp");
            try
            {
                using var stream = new FileStream(
                    writeProbe,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.WriteThrough);
                stream.WriteByte(0);
            }
            finally
            {
                File.Delete(writeProbe);
            }
        }

        var protector = dataProtectionProvider.CreateProtector(
            "MCOP.PlatformReadiness.KeyringProbe.v1");
        var plaintext = $"platform-readiness:{Guid.NewGuid():N}";
        var protectedValue = protector.Protect(plaintext);
        return string.Equals(protector.Unprotect(protectedValue), plaintext, StringComparison.Ordinal)
            ? "ready"
            : "unavailable";
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

public sealed class PlatformReadinessService(
    IPlatformReadinessDependencyProbe dependencyProbe,
    IHostedLoopLivenessRegistry livenessRegistry,
    PlatformReadinessOptions options,
    IClock clock)
{
    private readonly SemaphoreSlim deepProbeGate = new(1, 1);
    private PlatformDeepProbeResult? cachedDeepProbe;

    public async Task<PlatformReadinessSnapshot> CheckAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var fast = await dependencyProbe.CheckFastAsync(now, cancellationToken);
        var loops = livenessRegistry.Snapshot(now, options.HostedLoopStaleAfter);
        var staleLoops = loops.Where(item => !item.Healthy).Select(item => item.Name).ToArray();
        var deep = fast.Database == "connected"
            ? await GetDeepProbeAsync(now, cancellationToken)
            : cachedDeepProbe ?? PlatformDeepProbeResult.Unknown(now);
        var unhealthy = new List<string>();
        if (!fast.Healthy)
        {
            unhealthy.Add(fast.Database == "connected" ? "external-worker" : "database");
        }

        if (!deep.Healthy)
        {
            if (deep.Migrations is not ("current" or "schema-current"))
            {
                unhealthy.Add("migrations");
            }

            if (deep.Keyring != "ready")
            {
                unhealthy.Add("keyring");
            }

            if (deep.AuditWrite != "ready")
            {
                unhealthy.Add("audit-write");
            }
        }

        unhealthy.AddRange(staleLoops.Select(name => $"hosted-loop:{name}"));
        return new PlatformReadinessSnapshot(
            unhealthy.Count == 0,
            now,
            fast.Database,
            deep.Migrations,
            deep.Keyring,
            deep.AuditWrite,
            staleLoops.Length == 0 ? "healthy" : "stale",
            fast.ExternalWorker,
            unhealthy);
    }

    private async Task<PlatformDeepProbeResult> GetDeepProbeAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var cached = cachedDeepProbe;
        if (IsFresh(cached, now))
        {
            return cached!;
        }

        await deepProbeGate.WaitAsync(cancellationToken);
        try
        {
            cached = cachedDeepProbe;
            if (IsFresh(cached, now))
            {
                return cached!;
            }

            var result = await dependencyProbe.CheckDeepAsync(now, cancellationToken);
            Volatile.Write(ref cachedDeepProbe, result);
            return result;
        }
        finally
        {
            deepProbeGate.Release();
        }
    }

    private bool IsFresh(PlatformDeepProbeResult? probe, DateTimeOffset now)
    {
        if (probe is null)
        {
            return false;
        }

        var interval = probe.Healthy
            ? options.DeepProbeInterval
            : TimeSpan.FromSeconds(Math.Min(options.DeepProbeInterval.TotalSeconds, 10));
        return interval > TimeSpan.Zero
            && probe.CheckedAt <= now
            && now - probe.CheckedAt < interval;
    }
}
