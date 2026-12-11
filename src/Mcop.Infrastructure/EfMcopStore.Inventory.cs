using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Mcop.Infrastructure;

/// <summary>Inventoryruns, leases en scope health.</summary>
public sealed partial class EfMcopStore
{
    public Task<InventorySyncRun?> FindActiveSyncRunAsync(
        Guid tenantId,
        string providerCode,
        string scope,
        CancellationToken cancellationToken) =>
        context.InventorySyncRuns.AsNoTracking().FirstOrDefaultAsync(
            item => item.TenantId == tenantId
                    && item.ProviderCode == providerCode
                    && item.Scope == scope
                    && (item.Status == "queued"
                        || item.Status == "running"
                        || item.Status == "cancelRequested"),
            cancellationToken);

    public Task AddSyncRunAsync(
        InventorySyncRun run,
        AuditEvent auditEvent,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => AddSyncRunAsyncCoreAsync(run, auditEvent, token),
            cancellationToken);

    public Task<InventorySyncRun?> GetSyncRunAsync(
        Guid tenantId,
        Guid runId,
        CancellationToken cancellationToken) =>
        context.InventorySyncRuns.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Id == runId,
            cancellationToken);

    public async Task<InventorySyncRun?> GetLatestSyncRunAsync(
        Guid tenantId,
        string providerCode,
        CancellationToken cancellationToken)
    {
        var query = context.InventorySyncRuns.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.ProviderCode == providerCode);
        if (context.Database.IsSqlite())
        {
            return (await query.ToListAsync(cancellationToken)).MaxBy(item => item.StartedAt);
        }

        return await query
            .OrderByDescending(item => item.StartedAt)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task RequestSyncRunCancellationAsync(
        Guid tenantId,
        Guid runId,
        DateTimeOffset requestedAt,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var run = await context.InventorySyncRuns.SingleAsync(
            item => item.TenantId == tenantId && item.Id == runId,
            cancellationToken);
        if (run.Status == "queued")
        {
            run.Status = "cancelled";
            run.CompletedAt = requestedAt;
        }
        else if (run.Status == "running")
        {
            run.Status = "cancelRequested";
        }

        run.CancellationRequestedAt ??= requestedAt;
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<InventorySyncRun?> ClaimNextSyncRunAsync(
        string leaseOwner,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(leaseOwner) || leaseOwner.Length > 200)
        {
            throw new ArgumentException("Inventory lease owner is verplicht en maximaal 200 tekens.", nameof(leaseOwner));
        }

        for (var claimAttempt = 0; claimAttempt < 5; claimAttempt++)
        {
            var candidates = context.InventorySyncRuns.AsNoTracking()
                .Where(item => item.Status == "queued"
                    && !context.InventorySyncRuns.Any(active =>
                        active.Id != item.Id
                        && active.TenantId == item.TenantId
                        && active.ProviderCode == item.ProviderCode
                        && (active.Status == "running" || active.Status == "cancelRequested")));
            Guid? candidateId;
            if (context.Database.IsSqlite())
            {
                candidateId = (await candidates.Take(1000).ToListAsync(cancellationToken))
                    .Where(item => item.NextAttemptAt is null || item.NextAttemptAt <= now)
                    .OrderBy(item => item.NextAttemptAt ?? item.StartedAt)
                    .ThenBy(item => item.StartedAt)
                    .ThenBy(item => item.Id)
                    .Select(item => (Guid?)item.Id)
                    .FirstOrDefault();
            }
            else
            {
                candidateId = await candidates
                    .Where(item => item.NextAttemptAt == null || item.NextAttemptAt <= now)
                    .OrderBy(item => item.NextAttemptAt ?? item.StartedAt)
                    .ThenBy(item => item.StartedAt)
                    .ThenBy(item => item.Id)
                    .Select(item => (Guid?)item.Id)
                    .FirstOrDefaultAsync(cancellationToken);
            }

            if (candidateId is null)
            {
                return null;
            }

            var leaseId = Guid.NewGuid();
            var claimQuery = context.InventorySyncRuns
                .Where(item => item.Id == candidateId.Value
                    && item.Status == "queued"
                    && !context.InventorySyncRuns.Any(active =>
                        active.Id != item.Id
                        && active.TenantId == item.TenantId
                        && active.ProviderCode == item.ProviderCode
                        && (active.Status == "running" || active.Status == "cancelRequested")));
            if (!context.Database.IsSqlite())
            {
                claimQuery = claimQuery.Where(item => item.NextAttemptAt == null || item.NextAttemptAt <= now);
            }

            int affected;
            try
            {
                affected = await claimQuery.ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(item => item.Status, "running")
                            .SetProperty(item => item.Attempt, item => item.Attempt + 1)
                            .SetProperty(item => item.HeartbeatAt, now)
                            .SetProperty(item => item.LeaseId, leaseId)
                            .SetProperty(item => item.LeaseOwner, leaseOwner)
                            .SetProperty(item => item.LeaseAcquiredAt, now)
                            .SetProperty(item => item.LeaseExpiresAt, now.Add(InventoryRunDurabilityPolicy.LeaseDuration)),
                        cancellationToken);
            }
            catch (Exception exception) when (IsInventoryLeaseUniquenessConflict(exception))
            {
                context.ChangeTracker.Clear();
                continue;
            }
            context.ChangeTracker.Clear();
            if (affected == 1)
            {
                return await context.InventorySyncRuns.AsNoTracking().SingleAsync(
                    item => item.Id == candidateId.Value && item.LeaseId == leaseId,
                    cancellationToken);
            }
        }

        return null;
    }

    public async Task HeartbeatSyncRunLeaseAsync(
        InventorySyncRun run,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await RenewInventoryLeaseAsync(run, now, cancellationToken);
    }

    public Task<bool> IsCancellationRequestedAsync(
        Guid tenantId,
        Guid runId,
        CancellationToken cancellationToken) =>
        context.InventorySyncRuns.AsNoTracking().AnyAsync(
            item => item.TenantId == tenantId
                    && item.Id == runId
                    && item.Status == "cancelRequested",
            cancellationToken);

    public async Task<int> ReconcileExpiredSyncRunsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var interruptedQuery = context.InventorySyncRuns.AsNoTracking()
            .Where(item => item.Status == "running" || item.Status == "cancelRequested");
        var interrupted = context.Database.IsSqlite()
            ? (await interruptedQuery.Take(1000).ToListAsync(cancellationToken))
                .Where(item => item.LeaseExpiresAt is null || item.LeaseExpiresAt <= now)
                .OrderBy(item => item.LeaseExpiresAt)
                .ThenBy(item => item.Id)
                .ToList()
            : await interruptedQuery
                .Where(item => item.LeaseExpiresAt == null || item.LeaseExpiresAt <= now)
                .OrderBy(item => item.LeaseExpiresAt)
                .ThenBy(item => item.Id)
                .Take(1000)
                .ToListAsync(cancellationToken);
        var recovered = 0;
        foreach (var candidate in interrupted)
        {
            var recoveryLeaseId = Guid.NewGuid();
            var recoveryOwner = $"inventory-reconcile:{Environment.MachineName}";
            var recoveryQuery = context.InventorySyncRuns.Where(item =>
                item.Id == candidate.Id
                && item.Status == candidate.Status
                && item.LeaseId == candidate.LeaseId
                && item.LeaseExpiresAt == candidate.LeaseExpiresAt);
            if (!context.Database.IsSqlite())
            {
                recoveryQuery = recoveryQuery.Where(item => item.LeaseExpiresAt == null || item.LeaseExpiresAt <= now);
            }

            var acquired = await recoveryQuery.ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.LeaseId, recoveryLeaseId)
                    .SetProperty(item => item.LeaseOwner, recoveryOwner)
                    .SetProperty(item => item.LeaseAcquiredAt, now)
                    .SetProperty(item => item.HeartbeatAt, now)
                    .SetProperty(item => item.LeaseExpiresAt, now.Add(InventoryRunDurabilityPolicy.LeaseDuration)),
                cancellationToken);
            if (acquired != 1)
            {
                continue;
            }

            var run = await context.InventorySyncRuns.SingleAsync(
                item => item.Id == candidate.Id && item.LeaseId == recoveryLeaseId,
                cancellationToken);
            string eventType;
            string summary;
            if (run.Status == "cancelRequested")
            {
                run.Status = "cancelled";
                run.CompletedAt = now;
                run.HeartbeatAt = now;
                run.NextAttemptAt = null;
                eventType = "InventoryCancellationRecovered";
                summary = "De inventoryrun is na een verlopen annuleringslease veilig geannuleerd.";
            }
            else
            {
                var errors = DeserializeErrors(run.ErrorsJson).ToList();
                var exhausted = run.Attempt >= InventoryRunDurabilityPolicy.MaximumAttempts;
                var legacyUnleasedRun = candidate.LeaseExpiresAt is null;
                errors.Add(new NormalizedProviderError(
                    exhausted ? "terminal" : "transient",
                    exhausted
                        ? "inventory.leaseRetryExhausted"
                        : legacyUnleasedRun ? "inventory.recoveredAfterRestart" : "inventory.leaseExpired",
                    exhausted
                        ? "De inventoryrun overschreed het maximale aantal veilige leaseherstelpogingen."
                        : legacyUnleasedRun
                            ? "Een legacy inventoryrun zonder lease is na een restart veilig vrijgegeven voor een begrensde retry."
                            : "De verlopen inventorylease is veilig vrijgegeven voor een begrensde retry.",
                    !exhausted,
                    null,
                    run.ProviderCode,
                    null));
                run.ErrorsJson = Serialize(errors);
                run.HeartbeatAt = now;
                if (exhausted)
                {
                    run.Status = "failed";
                    run.CompletedAt = now;
                    run.NextAttemptAt = null;
                    eventType = "InventoryLeaseRecoveryExhausted";
                    summary = "De inventoryrun is na begrensd leaseherstel terminaal gestopt.";
                    await ApplyInventoryScopeHealthAsync(
                        run,
                        new InventoryScopeHealthUpdate("unavailable", "critical", "Inventoryleaseherstel is begrensd uitgeput."),
                        now,
                        cancellationToken);
                }
                else
                {
                    run.Status = "queued";
                    run.CompletedAt = null;
                    run.NextAttemptAt = InventoryRunDurabilityPolicy.NextAttemptAt(run.Id, run.Attempt, now);
                    eventType = legacyUnleasedRun ? "InventoryRunRecoveredAfterRestart" : "InventoryLeaseExpired";
                    summary = legacyUnleasedRun
                        ? "Een unleased legacy inventoryrun is na restart atomair vrijgegeven voor een begrensde retry."
                        : "De verlopen inventorylease is atomair vrijgegeven voor een begrensde retry.";
                    await ApplyInventoryScopeHealthAsync(
                        run,
                        new InventoryScopeHealthUpdate("degraded", "attention", "Een verlopen inventorylease wacht op een begrensde retry."),
                        now,
                        cancellationToken);
                }
            }

            context.AuditEvents.Add(CreateAudit(
                run.TenantId,
                run.RequestedBy,
                eventType,
                "inventory.syncRun",
                run.Id.ToString("D"),
                run.CorrelationId,
                summary,
                new
                {
                    runId = run.Id,
                    providerCode = run.ProviderCode,
                    run.Scope,
                    run.Status,
                    run.Attempt,
                    run.NextAttemptAt
                },
                now));
            await context.SaveChangesAsync(cancellationToken);
            recovered++;
        }

        await transaction.CommitAsync(cancellationToken);
        return recovered;
    }

    public async Task<bool> RequeueSyncRunAsync(
        InventorySyncRun run,
        IReadOnlyDictionary<string, int> counts,
        IReadOnlyList<NormalizedProviderError> errors,
        DateTimeOffset now,
        DateTimeOffset nextAttemptAt,
        InventoryScopeHealthUpdate scopeHealth,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var current = await context.InventorySyncRuns.AsNoTracking().SingleAsync(
            item => item.TenantId == run.TenantId && item.Id == run.Id,
            cancellationToken);
        if (current.Status == "queued" && SameInventoryLease(current, run))
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        await RenewInventoryLeaseAsync(run, now, cancellationToken);
        var persisted = await context.InventorySyncRuns.SingleAsync(
            item => item.TenantId == run.TenantId && item.Id == run.Id,
            cancellationToken);
        if (persisted.Status == "cancelRequested")
        {
            throw Problem(409, "inventory.cancellationRequested", "Inventorylease geweigerd", "De inventoryrun heeft een actief annuleringsverzoek.");
        }

        persisted.Status = "queued";
        persisted.CountsJson = Serialize(counts);
        persisted.ErrorsJson = Serialize(errors);
        persisted.HeartbeatAt = now;
        persisted.NextAttemptAt = nextAttemptAt;
        await ApplyInventoryScopeHealthAsync(persisted, scopeHealth, now, cancellationToken);
        context.AuditEvents.Add(CreateAudit(
            persisted.TenantId,
            persisted.RequestedBy,
            "InventoryRetryScheduled",
            "inventory.syncRun",
            persisted.Id.ToString("D"),
            persisted.CorrelationId,
            "De inventoryrun wacht op een begrensde, durable retry.",
            new
            {
                runId = persisted.Id,
                providerCode = persisted.ProviderCode,
                persisted.Scope,
                persisted.Attempt,
                nextAttemptAt,
                errorCodes = errors.Select(item => item.Code).OrderBy(item => item, StringComparer.Ordinal).ToArray()
            },
            now));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> FinalizeSyncRunAsync(
        InventorySyncRun run,
        string status,
        IReadOnlyDictionary<string, int> counts,
        IReadOnlyList<NormalizedProviderError> errors,
        DateTimeOffset now,
        InventoryScopeHealthUpdate? scopeHealth,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var tenantId = run.TenantId;
        var current = await context.InventorySyncRuns.AsNoTracking().SingleAsync(
            item => item.TenantId == run.TenantId && item.Id == run.Id,
            cancellationToken);
        if (IsTerminalInventoryStatus(current.Status))
        {
            if (current.Status == status && SameInventoryLease(current, run))
            {
                await transaction.CommitAsync(cancellationToken);
                return false;
            }

            throw Problem(409, "inventory.completionConflict", "Inventorycompletion geweigerd", "De run is al terminaal of hoort bij een andere lease.");
        }

        await RenewInventoryLeaseAsync(run, now, cancellationToken);
        var persisted = await context.InventorySyncRuns.SingleAsync(
            item => item.TenantId == run.TenantId && item.Id == run.Id,
            cancellationToken);
        if (persisted.Status == "cancelRequested" && status != "cancelled")
        {
            throw Problem(409, "inventory.cancellationRequested", "Inventorycompletion geweigerd", "De run kan na een annuleringsverzoek alleen cancelled eindigen.");
        }

        run = persisted;
        var finalCounts = counts.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        if (status == "succeeded" && run.Scope == McopConstants.LicenseInventoryScope)
        {
            var unseenSkus = await context.LicenseSkus
                .Where(item => item.TenantId == tenantId
                    && item.ProviderCode == run.ProviderCode
                    && item.DeletedAt == null
                    && item.LastSyncRunId != run.Id)
                .ToListAsync(cancellationToken);
            foreach (var item in unseenSkus)
            {
                item.DeletedAt = now;
                item.InventoryVersion++;
                item.CollectedAt = now;
                item.FreshUntil = now.AddMinutes(30);
            }

            var unseenAssignments = await context.UserLicenseAssignments
                .Where(item => item.TenantId == tenantId
                    && item.ProviderCode == run.ProviderCode
                    && item.DeletedAt == null
                    && item.LastSyncRunId != run.Id)
                .ToListAsync(cancellationToken);
            foreach (var item in unseenAssignments)
            {
                item.DeletedAt = now;
                item.InventoryVersion++;
                item.CollectedAt = now;
                item.FreshUntil = now.AddMinutes(30);
            }

            finalCounts["deletedSkus"] = unseenSkus.Count;
            finalCounts["deletedAssignments"] = unseenAssignments.Count;
        }

        if (status == "succeeded"
            && (run.Mode == "full" || finalCounts.GetValueOrDefault("fullFallbacks") > 0))
        {
            string[] objectTypes = run.Scope switch
            {
                McopConstants.DefaultInventoryScope => ["identity.user"],
                McopConstants.GroupInventoryScope => ["identity.group"],
                McopConstants.DirectoryRoleDefinitionsInventoryScope => ["identity.directoryRole"],
                McopConstants.DirectoryRoleAssignmentsInventoryScope => ["identity.roleAssignment"],
                McopConstants.DirectoryRoleEligibilitiesInventoryScope => ["identity.roleEligibility"],
                McopConstants.AuthenticationMethodsInventoryScope => ["identity.authenticationRegistration"],
                McopConstants.GuestsInventoryScope => ["identity.guest"],
                McopConstants.ConditionalAccessInventoryScope => ["identity.conditionalAccessPolicy"],
                McopConstants.AccessReviewsInventoryScope => ["identity.accessReview"],
                McopConstants.ApplicationsInventoryScope => ["identity.application", "identity.applicationCredential"],
                McopConstants.ServicePrincipalsInventoryScope => ["identity.servicePrincipal", "identity.applicationConsentGrant"],
                McopConstants.ConsentGrantsInventoryScope => ["identity.delegatedConsentGrant"],
                McopConstants.TeamsInventoryScope => ["collaboration.team", "collaboration.teamPolicy"],
                McopConstants.ChannelsInventoryScope => ["collaboration.channel", "collaboration.channelMembership"],
                McopConstants.SharePointInventoryScope => ["collaboration.sharePointSite"],
                McopConstants.OneDriveInventoryScope => ["collaboration.oneDriveAccount"],
                McopConstants.ExchangeMailFlowInventoryScope => ["exchange.acceptedDomain", "exchange.transportRule", "exchange.inboundConnector", "exchange.outboundConnector"],
                McopConstants.ExchangeDomainHealthInventoryScope => ["exchange.dkimConfig", "exchange.emailAuthentication", "collaboration.dnsHealth", "collaboration.certificateHealth"],
                McopConstants.ManagedDevicesInventoryScope => ["device.managed"],
                McopConstants.DirectoryDevicesInventoryScope => ["device.directory"],
                McopConstants.AutopilotDevicesInventoryScope => ["device.autopilotIdentity"],
                McopConstants.DeviceComplianceInventoryScope => ["device.compliancePolicy"],
                McopConstants.DeviceConfigurationsInventoryScope => ["device.configurationProfile"],
                McopConstants.DeviceApplicationsInventoryScope => ["device.application"],
                McopConstants.AzureRbacInventoryScope => ["azure.roleAssignment"],
                McopConstants.AzurePolicyInventoryScope => ["azure.policyAssignment"],
                McopConstants.AzureLocksInventoryScope => ["azure.resourceLock"],
                McopConstants.AzureNetworkExposureInventoryScope => ["azure.networkExposure"],
                McopConstants.AzureAdvisorInventoryScope => ["azure.advisorRecommendation"],
                McopConstants.AzureBackupInventoryScope => ["azure.backupProtection"],
                McopConstants.AzureHygieneInventoryScope => ["azure.hygieneCandidate"],
                McopConstants.AzureBudgetsInventoryScope => ["azure.budget"],
                McopConstants.AzureCostAllocationInventoryScope => ["azure.costAllocation"],
                McopConstants.AzureOptimizationInventoryScope => ["azure.optimizationProposal"],
                McopConstants.M365ServiceHealthInventoryScope => ["service.m365Health"],
                McopConstants.DefenderIncidentsInventoryScope => ["security.defenderIncident"],
                McopConstants.DefenderAlertsInventoryScope => ["security.defenderAlert"],
                McopConstants.PurviewCasesInventoryScope => ["security.purviewCase"],
                McopConstants.PurviewRetentionInventoryScope => ["security.purviewRetentionLabel"],
                McopConstants.AzureServiceHealthInventoryScope => ["service.azureHealth"],
                McopConstants.SentinelIncidentsInventoryScope => ["security.sentinelIncident"],
                McopConstants.HybridDirectoryInventoryScope => ["hybrid.user", "hybrid.group", "hybrid.computer", "hybrid.syncConnector"],
                _ => []
            };
            if (run.Scope == McopConstants.AzureInventoryScope
                && run.ProviderCode == McopConstants.AzureProviderCode)
            {
                var unseen = await context.ManagedObjects
                    .Where(item => item.TenantId == tenantId
                        && item.ProviderCode == McopConstants.AzureProviderCode
                        && item.DeletedAt == null
                        && item.LastSyncRunId != run.Id)
                    .ToListAsync(cancellationToken);
                foreach (var item in unseen)
                {
                    item.Status = "deleted";
                    item.Health = "attention";
                    item.AccountEnabled = false;
                    item.DeletedAt = now;
                    item.InventoryVersion++;
                    item.CollectedAt = now;
                    item.FreshUntil = now.AddMinutes(30);
                }

                finalCounts["deleted"] = unseen.Count;
            }
            else if (objectTypes.Length > 0)
            {
                var unseen = await context.ManagedObjects
                    .Where(item => item.TenantId == tenantId
                        && item.ProviderCode == run.ProviderCode
                        && objectTypes.Contains(item.ObjectType)
                        && item.DeletedAt == null
                        && item.LastSyncRunId != run.Id)
                    .ToListAsync(cancellationToken);
                foreach (var item in unseen)
                {
                    item.Status = "deleted";
                    item.Health = "attention";
                    item.AccountEnabled = false;
                    item.DeletedAt = now;
                    item.InventoryVersion++;
                    item.CollectedAt = now;
                    item.FreshUntil = now.AddMinutes(30);
                }

                finalCounts["deleted"] = unseen.Count;
            }
        }

        run.Status = status;
        run.CountsJson = Serialize(finalCounts);
        run.ErrorsJson = Serialize(errors);
        run.CompletedAt = now;
        run.HeartbeatAt = now;
        run.NextAttemptAt = null;
        if (scopeHealth is not null)
        {
            await ApplyInventoryScopeHealthAsync(run, scopeHealth, now, cancellationToken);
        }
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task UpsertInventoryPageAsync(
        InventorySyncRun run,
        IReadOnlyList<ProviderInventoryObject> items,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await RenewInventoryLeaseAsync(run, now, cancellationToken);
        foreach (var item in items)
        {
            var existing = await context.ManagedObjects.SingleOrDefaultAsync(
                managed => managed.TenantId == run.TenantId
                           && managed.ProviderCode == run.ProviderCode
                           && managed.ObjectType == item.ObjectType
                           && managed.ExternalId == item.ExternalId,
                cancellationToken);
            if (existing is null)
            {
                existing = new ManagedObject
                {
                    Id = DeterministicGuid.Create(
                        $"mcop:managed:{run.TenantId:D}:{run.ProviderCode}:{item.ObjectType}:{item.ExternalId}"),
                    TenantId = run.TenantId,
                    ProviderCode = run.ProviderCode,
                    ExternalId = item.ExternalId,
                    ObjectType = item.ObjectType,
                    DisplayName = item.DisplayName,
                    CanonicalName = item.CanonicalName,
                    Status = item.Status,
                    SourceOfAuthority = item.SourceOfAuthority,
                    Risk = item.Risk,
                    Health = item.Health,
                    AccountEnabled = item.AccountEnabled,
                    IsPrivileged = item.IsPrivileged,
                    PropertiesJson = Serialize(item.Properties),
                    ProviderVersion = item.ProviderVersion,
                    InventoryVersion = 1,
                    LastSyncRunId = run.Id,
                    CollectionMethod = item.CollectionMethod,
                    CoverageJson = Serialize(item.Coverage ?? new Dictionary<string, string>()),
                    CollectedAt = now,
                    FreshUntil = now.AddMinutes(30),
                    DeletedAt = item.Removed ? now : null
                };
                context.ManagedObjects.Add(existing);
            }
            else
            {
                existing.DisplayName = item.DisplayName;
                existing.CanonicalName = item.CanonicalName;
                existing.Status = item.Removed ? "deleted" : item.Status;
                existing.SourceOfAuthority = item.SourceOfAuthority;
                existing.Risk = item.Risk;
                existing.Health = item.Removed ? "attention" : item.Health;
                existing.AccountEnabled = !item.Removed && item.AccountEnabled;
                existing.IsPrivileged = item.IsPrivileged;
                existing.PropertiesJson = Serialize(item.Properties);
                existing.ProviderVersion = item.ProviderVersion;
                if (existing.LastSyncRunId != run.Id)
                {
                    existing.InventoryVersion++;
                }
                existing.LastSyncRunId = run.Id;
                existing.CollectionMethod = item.CollectionMethod;
                existing.CoverageJson = Serialize(item.Coverage ?? new Dictionary<string, string>());
                existing.CollectedAt = now;
                existing.FreshUntil = now.AddMinutes(30);
                existing.DeletedAt = item.Removed ? now : null;
            }
        }

        await context.SaveChangesAsync(cancellationToken);
        foreach (var item in items.Where(item => !item.Removed && item.Relationships is not null))
        {
            foreach (var relation in item.Relationships!)
            {
                var source = await context.ManagedObjects.SingleOrDefaultAsync(
                    managed => managed.TenantId == run.TenantId
                        && managed.ProviderCode == run.ProviderCode
                        && managed.ObjectType == relation.SourceObjectType
                        && managed.ExternalId == relation.SourceExternalId,
                    cancellationToken);
                var target = await context.ManagedObjects.SingleOrDefaultAsync(
                    managed => managed.TenantId == run.TenantId
                        && managed.ObjectType == relation.TargetObjectType
                        && managed.ExternalId == relation.TargetExternalId,
                    cancellationToken);
                if (source is null || target is null)
                {
                    continue;
                }

                await UpsertRelationshipAsync(
                    run,
                    source.Id,
                    target.Id,
                    relation.RelationshipType,
                    relation.ProjectionType,
                    relation.Coverage,
                    relation.CoverageReason,
                    relation.Properties,
                    now,
                    cancellationToken);
                if (relation.RelationshipType == "HAS_MEMBER")
                {
                    await UpsertRelationshipAsync(
                        run,
                        target.Id,
                        source.Id,
                        "MEMBER_OF",
                        relation.ProjectionType,
                        relation.Coverage,
                        relation.CoverageReason,
                        relation.Properties,
                        now,
                        cancellationToken);
                }
            }
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<DeltaCursor?> GetDeltaCursorAsync(
        Guid tenantId,
        string providerCode,
        string scope,
        CancellationToken cancellationToken) =>
        context.DeltaCursors.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId
                    && item.ProviderCode == providerCode
                    && item.Scope == scope,
            cancellationToken);

    public async Task UpsertDeltaCursorAsync(
        InventorySyncRun run,
        DeltaCursor cursor,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await RenewInventoryLeaseAsync(run, now, cancellationToken);
        if (cursor.TenantId != run.TenantId
            || !string.Equals(cursor.ProviderCode, run.ProviderCode, StringComparison.Ordinal)
            || !string.Equals(cursor.Scope, run.Scope, StringComparison.Ordinal))
        {
            throw Problem(
                409,
                "inventory.cursorScopeMismatch",
                "Deltacursor geweigerd",
                "De deltacursor hoort niet bij de actieve inventorylease.");
        }

        var existing = await context.DeltaCursors.SingleOrDefaultAsync(
            item => item.TenantId == cursor.TenantId
                    && item.ProviderCode == cursor.ProviderCode
                    && item.Scope == cursor.Scope,
            cancellationToken);
        if (existing is null)
        {
            context.DeltaCursors.Add(cursor);
        }
        else
        {
            existing.EncryptedCursor = cursor.EncryptedCursor;
            existing.KeyId = cursor.KeyId;
            existing.ProviderVersion = cursor.ProviderVersion;
            existing.ObtainedAt = cursor.ObtainedAt;
            existing.LastUsedAt = cursor.LastUsedAt;
            existing.InvalidatedAt = null;
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task InvalidateDeltaCursorAsync(
        InventorySyncRun run,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await RenewInventoryLeaseAsync(run, now, cancellationToken);
        var cursor = await context.DeltaCursors.SingleOrDefaultAsync(
            item => item.TenantId == run.TenantId
                    && item.ProviderCode == run.ProviderCode
                    && item.Scope == run.Scope,
            cancellationToken);
        if (cursor is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        cursor.InvalidatedAt = now;
        cursor.LastUsedAt = now;
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
