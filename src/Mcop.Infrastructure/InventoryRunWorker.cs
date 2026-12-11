using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mcop.Infrastructure;

public sealed class InventoryRunWorker(
    IServiceScopeFactory scopeFactory,
    IClock clock,
    IHostedLoopLivenessRegistry liveness,
    ILogger<InventoryRunWorker> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string leaseOwner = $"inventory:{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
    private readonly IdleBackoff backoff = new(
        TimeSpan.FromMilliseconds(200),
        HostedLoopPolicy.MaximumIdleDelay);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        liveness.Heartbeat(PlatformHostedLoops.Inventory);
        var nextReconcileAt = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            liveness.Heartbeat(PlatformHostedLoops.Inventory);
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<IInventoryRunStore>();
                var now = clock.UtcNow;
                if (now >= nextReconcileAt)
                {
                    await store.ReconcileExpiredSyncRunsAsync(now, stoppingToken);
                    nextReconcileAt = now.Add(InventoryRunDurabilityPolicy.ReconcileInterval);
                }

                var run = await store.ClaimNextSyncRunAsync(leaseOwner, now, stoppingToken);
                if (run is null)
                {
                    await Task.Delay(backoff.Next(), stoppingToken);
                    continue;
                }

                backoff.Reset();
                await ProcessAsync(scope.ServiceProvider, run, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Inventory worker loop failed without exposing provider payloads.");
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }

    private async Task ProcessAsync(
        IServiceProvider services,
        InventorySyncRun run,
        CancellationToken cancellationToken)
    {
        var coreStore = services.GetRequiredService<IMcopStore>();
        var providerStore = services.GetRequiredService<IProviderFoundationStore>();
        var inventoryStore = services.GetRequiredService<IInventoryRunStore>();
        var registry = services.GetRequiredService<IProviderRegistry>();
        var protector = services.GetRequiredService<ISecretProtector>();
        var tenant = await coreStore.GetTenantAsync(run.TenantId, cancellationToken);
        var connection = await providerStore.GetProviderConnectionAsync(
            run.TenantId,
            run.ProviderCode,
            cancellationToken);
        if (connection is null)
        {
            await FinalizeRunAsync(
                inventoryStore,
                run,
                new Dictionary<string, int>(),
                [Error("configuration", "providerConnectionMissing", "De tenantproviderverbinding ontbreekt.", false, run.ProviderCode)],
                "failed",
                new InventoryScopeHealthUpdate(
                    "unavailable",
                    "critical",
                    "De tenantproviderverbinding ontbreekt voor deze inventoryscope."),
                cancellationToken);
            return;
        }

        var actorId = run.RequestedBy ?? McopConstants.MockActorId;
        var providerSession = await providerStore.GetProviderSessionAsync(
            run.TenantId,
            connection.Id,
            actorId,
            cancellationToken);
        var adapter = registry.GetRequired(run.ProviderCode);
        var adapterContext = new ProviderAdapterContext(
            run.TenantId,
            actorId,
            tenant.ExternalTenantId,
            connection,
            providerSession);
        var counts = Deserialize<Dictionary<string, int>>(run.CountsJson) ?? [];
        var errors = (Deserialize<NormalizedProviderError[]>(run.ErrorsJson) ?? []).ToList();
        if (run.Scope == McopConstants.LicenseInventoryScope)
        {
            await ProcessLicensingAsync(
                adapter,
                adapterContext,
                inventoryStore,
                services.GetRequiredService<ILicensingStore>(),
                run,
                counts,
                errors,
                cancellationToken);
            return;
        }

        var effectiveMode = run.Mode;
        string? cursor = null;
        if (run.Mode == "delta")
        {
            var persistedCursor = await inventoryStore.GetDeltaCursorAsync(
                run.TenantId,
                run.ProviderCode,
                run.Scope,
                cancellationToken);
            if (persistedCursor is not null && persistedCursor.InvalidatedAt is null)
            {
                try
                {
                    cursor = Encoding.UTF8.GetString(protector.Unprotect(
                        CursorPurpose(run),
                        persistedCursor.EncryptedCursor,
                        persistedCursor.KeyId));
                }
                catch (CryptographicException)
                {
                    await inventoryStore.InvalidateDeltaCursorAsync(
                        run,
                        clock.UtcNow,
                        cancellationToken);
                    errors.Add(Error(
                        "security",
                        "deltaCursorUnreadable",
                        "De deltacursor kon niet worden ontsleuteld; full fallback is gestart.",
                        false,
                        run.ProviderCode));
                    counts["fullFallbacks"] = counts.GetValueOrDefault("fullFallbacks") + 1;
                    effectiveMode = "full";
                }
            }
            else
            {
                counts["initialDelta"] = 1;
            }
        }

        string? continuation = null;
        for (var pageNumber = 1; pageNumber <= 1000; pageNumber++)
        {
            liveness.Heartbeat(PlatformHostedLoops.Inventory);
            await inventoryStore.HeartbeatSyncRunLeaseAsync(run, clock.UtcNow, cancellationToken);
            if (await inventoryStore.IsCancellationRequestedAsync(
                    run.TenantId,
                    run.Id,
                    cancellationToken))
            {
                await FinalizeRunAsync(
                    inventoryStore,
                    run,
                    counts,
                    errors,
                    "cancelled",
                    null,
                    cancellationToken);
                return;
            }

            ProviderInventoryPage page;
            try
            {
                page = await adapter.GetInventoryPageAsync(
                    adapterContext,
                    new ProviderInventoryRequest(
                        effectiveMode,
                        run.Scope,
                        cursor,
                        continuation,
                        run.Attempt),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                page = new ProviderInventoryPage(
                    [],
                    null,
                    null,
                    Error(
                        "provider",
                        "providerAdapterFailed",
                        "De provideradapter heeft een veilige, genormaliseerde fout geretourneerd.",
                        true,
                        run.ProviderCode),
                    false,
                    true);
            }

            await inventoryStore.HeartbeatSyncRunLeaseAsync(run, clock.UtcNow, cancellationToken);

            if (page.CursorInvalid)
            {
                await inventoryStore.InvalidateDeltaCursorAsync(
                    run,
                    clock.UtcNow,
                    cancellationToken);
                if (page.Error is not null)
                {
                    errors.Add(page.Error);
                }

                counts["fullFallbacks"] = counts.GetValueOrDefault("fullFallbacks") + 1;
                effectiveMode = "full";
                cursor = null;
                continuation = null;
                continue;
            }

            if (page.Items.Count > 0)
            {
                await inventoryStore.UpsertInventoryPageAsync(
                    run,
                    page.Items,
                    clock.UtcNow,
                    cancellationToken);
                await inventoryStore.HeartbeatSyncRunLeaseAsync(run, clock.UtcNow, cancellationToken);
                counts["pages"] = counts.GetValueOrDefault("pages") + 1;
                counts["discovered"] = counts.GetValueOrDefault("discovered") + page.Items.Count;
                counts["upserted"] = counts.GetValueOrDefault("upserted") + page.Items.Count;
            }

            if (page.Error is not null)
            {
                errors.Add(page.Error);
                if (page.Error.Retryable
                    && counts.GetValueOrDefault("upserted") == 0
                    && run.Attempt < InventoryRunDurabilityPolicy.MaximumAttempts)
                {
                    var now = clock.UtcNow;
                    await inventoryStore.RequeueSyncRunAsync(
                        run,
                        counts,
                        errors,
                        now,
                        InventoryRunDurabilityPolicy.NextAttemptAt(
                            run.Id,
                            run.Attempt,
                            now,
                            page.Error.RetryAfterSeconds),
                        new InventoryScopeHealthUpdate(
                            "degraded",
                            "attention",
                            $"Retrybare providerfout {page.Error.Code}; poging {run.Attempt} van {InventoryRunDurabilityPolicy.MaximumAttempts}."),
                        cancellationToken);
                    await RefreshTenantCapabilitiesAsync(run.TenantId, cancellationToken);
                    return;
                }

                var status = counts.GetValueOrDefault("upserted") > 0
                    ? "partiallySucceeded"
                    : "failed";
                await FinalizeRunAsync(
                    inventoryStore,
                    run,
                    counts,
                    errors,
                    status,
                    new InventoryScopeHealthUpdate(
                        status == "partiallySucceeded" ? "degraded" : "unavailable",
                        status == "partiallySucceeded" ? "attention" : "critical",
                        $"Inventarisrun eindigde als {status} door {page.Error.Code}."),
                    cancellationToken);
                return;
            }

            if (!string.IsNullOrWhiteSpace(page.DeltaCursor))
            {
                var plaintext = Encoding.UTF8.GetBytes(page.DeltaCursor);
                await inventoryStore.UpsertDeltaCursorAsync(
                    run,
                    new DeltaCursor
                    {
                        Id = DeterministicGuid.Create(
                            $"mcop:delta:{run.TenantId:D}:{run.ProviderCode}:{run.Scope}"),
                        TenantId = run.TenantId,
                        ProviderCode = run.ProviderCode,
                        Scope = run.Scope,
                        EncryptedCursor = protector.Protect(CursorPurpose(run), plaintext),
                        KeyId = protector.CurrentKeyId,
                        ProviderVersion = adapter.Definition.Version,
                        ObtainedAt = clock.UtcNow,
                        LastUsedAt = clock.UtcNow
                    },
                    clock.UtcNow,
                    cancellationToken);
                counts["deltaCursorUpdated"] = 1;
            }

            if (page.Completed)
            {
                await FinalizeRunAsync(
                    inventoryStore,
                    run,
                    counts,
                    errors,
                    "succeeded",
                    new InventoryScopeHealthUpdate(
                        "connected",
                        "healthy",
                        run.Attempt > 1
                            ? $"Inventarisrun slaagde na {run.Attempt} begrensde pogingen."
                            : "Inventarisrun en freshnessupdate zijn geslaagd."),
                    cancellationToken);
                return;
            }

            continuation = page.NextContinuation;
            if (string.IsNullOrWhiteSpace(continuation))
            {
                errors.Add(Error(
                    "provider",
                    "pagingStateMissing",
                    "De provider leverde geen veilige nextLink of deltaLink.",
                    false,
                    run.ProviderCode));
                var status = counts.GetValueOrDefault("upserted") > 0
                    ? "partiallySucceeded"
                    : "failed";
                await FinalizeRunAsync(
                    inventoryStore,
                    run,
                    counts,
                    errors,
                    status,
                    new InventoryScopeHealthUpdate(
                        status == "partiallySucceeded" ? "degraded" : "unavailable",
                        status == "partiallySucceeded" ? "attention" : "critical",
                        $"Inventarisrun eindigde als {status} door pagingStateMissing."),
                    cancellationToken);
                return;
            }
        }

        errors.Add(Error(
            "provider",
            "pageLimitExceeded",
            "De inventoryrun overschreed de begrensde paginalimiet.",
            false,
            run.ProviderCode));
        await FinalizeRunAsync(
            inventoryStore,
            run,
            counts,
            errors,
            "partiallySucceeded",
            new InventoryScopeHealthUpdate(
                "degraded",
                "attention",
                "Inventarisrun bereikte de begrensde paginalimiet."),
            cancellationToken);
    }

    private async Task ProcessLicensingAsync(
        IProviderAdapter adapter,
        ProviderAdapterContext adapterContext,
        IInventoryRunStore inventoryStore,
        ILicensingStore licensingStore,
        InventorySyncRun run,
        Dictionary<string, int> counts,
        List<NormalizedProviderError> errors,
        CancellationToken cancellationToken)
    {
        if (adapter is not ILicensingProviderAdapter licensingAdapter)
        {
            errors.Add(Error(
                "unsupported",
                "licenseInventoryUnsupported",
                "Deze provider ondersteunt geen licentie-inventory.",
                false,
                run.ProviderCode));
            await FinalizeRunAsync(
                inventoryStore,
                run,
                counts,
                errors,
                "failed",
                new InventoryScopeHealthUpdate(
                    "degraded",
                    "attention",
                    "De provider ondersteunt de aangevraagde licentie-inventory niet."),
                cancellationToken);
            return;
        }

        var effectiveMode = run.Mode == "delta" ? "incremental" : run.Mode;
        if (run.Mode == "delta")
        {
            counts["pollingFallbacks"] = counts.GetValueOrDefault("pollingFallbacks") + 1;
        }

        string? continuation = null;
        for (var pageNumber = 1; pageNumber <= 1000; pageNumber++)
        {
            liveness.Heartbeat(PlatformHostedLoops.Inventory);
            await inventoryStore.HeartbeatSyncRunLeaseAsync(run, clock.UtcNow, cancellationToken);
            if (await inventoryStore.IsCancellationRequestedAsync(
                    run.TenantId,
                    run.Id,
                    cancellationToken))
            {
                await FinalizeRunAsync(
                    inventoryStore,
                    run,
                    counts,
                    errors,
                    "cancelled",
                    null,
                    cancellationToken);
                return;
            }

            ProviderLicenseInventoryPage page;
            try
            {
                page = await licensingAdapter.GetLicenseInventoryPageAsync(
                    adapterContext,
                    new ProviderInventoryRequest(
                        effectiveMode,
                        McopConstants.LicenseInventoryScope,
                        null,
                        continuation,
                        run.Attempt),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                page = new ProviderLicenseInventoryPage(
                    [],
                    [],
                    null,
                    Error(
                        "provider",
                        "licenseProviderAdapterFailed",
                        "De licentieprovideradapter heeft een veilige, genormaliseerde fout geretourneerd.",
                        true,
                        run.ProviderCode),
                    true);
            }

            await inventoryStore.HeartbeatSyncRunLeaseAsync(run, clock.UtcNow, cancellationToken);

            if (page.Skus.Count > 0 || page.Assignments.Count > 0)
            {
                await licensingStore.UpsertLicenseInventoryPageAsync(
                    run,
                    page,
                    clock.UtcNow,
                    cancellationToken);
                await inventoryStore.HeartbeatSyncRunLeaseAsync(run, clock.UtcNow, cancellationToken);
                counts["pages"] = counts.GetValueOrDefault("pages") + 1;
                counts["skus"] = counts.GetValueOrDefault("skus") + page.Skus.Count;
                counts["assignments"] = counts.GetValueOrDefault("assignments") + page.Assignments.Count;
                counts["upserted"] = counts.GetValueOrDefault("upserted")
                    + page.Skus.Count
                    + page.Assignments.Count;
            }

            if (page.Error is not null)
            {
                errors.Add(page.Error);
                if (page.Error.Retryable
                    && counts.GetValueOrDefault("upserted") == 0
                    && run.Attempt < InventoryRunDurabilityPolicy.MaximumAttempts)
                {
                    var now = clock.UtcNow;
                    await inventoryStore.RequeueSyncRunAsync(
                        run,
                        counts,
                        errors,
                        now,
                        InventoryRunDurabilityPolicy.NextAttemptAt(
                            run.Id,
                            run.Attempt,
                            now,
                            page.Error.RetryAfterSeconds),
                        new InventoryScopeHealthUpdate(
                            "degraded",
                            "attention",
                            $"Retrybare licentieproviderfout {page.Error.Code}; poging {run.Attempt} van {InventoryRunDurabilityPolicy.MaximumAttempts}."),
                        cancellationToken);
                    await RefreshTenantCapabilitiesAsync(run.TenantId, cancellationToken);
                    return;
                }

                var status = counts.GetValueOrDefault("upserted") > 0
                    ? "partiallySucceeded"
                    : "failed";
                await FinalizeRunAsync(
                    inventoryStore,
                    run,
                    counts,
                    errors,
                    status,
                    new InventoryScopeHealthUpdate(
                        status == "partiallySucceeded" ? "degraded" : "unavailable",
                        status == "partiallySucceeded" ? "attention" : "critical",
                        $"Licentie-inventory eindigde als {status} door {page.Error.Code}."),
                    cancellationToken);
                return;
            }

            if (page.Completed)
            {
                await FinalizeRunAsync(
                    inventoryStore,
                    run,
                    counts,
                    errors,
                    "succeeded",
                    new InventoryScopeHealthUpdate(
                        "connected",
                        "healthy",
                        run.Mode == "delta"
                            ? "Licentie-inventory slaagde via expliciete polling; assignmentstate ondersteunt geen Graph-delta."
                            : "Licentie-inventory en freshnessupdate zijn geslaagd."),
                    cancellationToken);
                return;
            }

            continuation = page.NextContinuation;
            if (string.IsNullOrWhiteSpace(continuation))
            {
                errors.Add(Error(
                    "provider",
                    "licensePagingStateMissing",
                    "De provider leverde geen begrensde volgende licentiepagina.",
                    false,
                    run.ProviderCode));
                await FinalizeRunAsync(
                    inventoryStore,
                    run,
                    counts,
                    errors,
                    "partiallySucceeded",
                    new InventoryScopeHealthUpdate(
                        "degraded",
                        "attention",
                        "Licentie-inventory eindigde gedeeltelijk door ontbrekende pagingstate."),
                    cancellationToken);
                return;
            }
        }

        errors.Add(Error(
            "provider",
            "licensePageLimitExceeded",
            "De licentie-inventory overschreed de begrensde paginalimiet.",
            false,
            run.ProviderCode));
        await FinalizeRunAsync(
            inventoryStore,
            run,
            counts,
            errors,
            "partiallySucceeded",
            new InventoryScopeHealthUpdate(
                "degraded",
                "attention",
                "Licentie-inventory bereikte de begrensde paginalimiet."),
            cancellationToken);
    }

    private async Task FinalizeRunAsync(
        IInventoryRunStore store,
        InventorySyncRun run,
        IReadOnlyDictionary<string, int> counts,
        IReadOnlyList<NormalizedProviderError> errors,
        string status,
        InventoryScopeHealthUpdate? scopeHealth,
        CancellationToken cancellationToken)
    {
        var eventType = status switch
        {
            "succeeded" => "InventoryCompleted",
            "partiallySucceeded" => "InventoryPartiallyCompleted",
            "cancelled" => "InventoryCancelled",
            _ => "InventoryFailed"
        };
        var audit = CreateAudit(
            run,
            eventType,
            $"Inventarisrun afgerond als {status}.",
            new
            {
                runId = run.Id,
                provider = run.ProviderCode,
                run.Scope,
                run.Mode,
                status,
                counts,
                errorCodes = errors.Select(item => item.Code).ToArray()
            });
        var finalized = await store.FinalizeSyncRunAsync(
            run,
            status,
            counts,
            errors,
            clock.UtcNow,
            scopeHealth,
            audit,
            cancellationToken);
        if (finalized && scopeHealth is not null)
        {
            await RefreshTenantCapabilitiesAsync(run.TenantId, cancellationToken);
        }
    }

    private async Task RefreshTenantCapabilitiesAsync(
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var tenant = await database.Tenants.AsNoTracking().SingleAsync(
            item => item.Id == tenantId,
            cancellationToken);
        var actors = await database.PlatformUsers.AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .ToListAsync(cancellationToken);
        var refresh = scope.ServiceProvider.GetRequiredService<ICapabilityRefreshService>();
        foreach (var actor in actors)
        {
            var roles = Deserialize<string[]>(actor.RolesJson) ?? [];
            await refresh.RefreshAsync(
                tenantId,
                actor.Id,
                roles,
                tenant.Mode,
                cancellationToken);
        }
    }

    private static NormalizedProviderError Error(
        string category,
        string code,
        string message,
        bool retryable,
        string providerCode) =>
        new(category, code, message, retryable, null, providerCode, null);

    private static string CursorPurpose(InventorySyncRun run) =>
        $"delta:{run.TenantId:D}:{run.ProviderCode}:{run.Scope}";

    private static AuditEvent CreateAudit(
        InventorySyncRun run,
        string eventType,
        string summary,
        object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = run.TenantId,
            ActorId = run.RequestedBy,
            OccurredAt = DateTimeOffset.UtcNow,
            EventType = eventType,
            TargetType = "inventory.syncRun",
            TargetId = run.Id.ToString("D"),
            CorrelationId = run.CorrelationId,
            Classification = "internal",
            Summary = summary,
            PayloadJson = json,
            PayloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant()
        };
    }

    private static T? Deserialize<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
