using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Mcop.Infrastructure;

public sealed class ConfigurationRecoveryService(
    McopDbContext database,
    IActorContextAccessor actorAccessor,
    IMcopStore coreStore,
    IClock clock,
    ISecretProtector protector,
    IConfiguration configuration)
{
    private const string SnapshotSchema = "mcop.configurationSnapshot.v1";
    private const string ManifestSchema = "mcop.configurationBaseline.v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, ProfileDefinition> Profiles =
        new Dictionary<string, ProfileDefinition>(StringComparer.Ordinal)
        {
            ["identity-access"] = new(
                "Conditional Access",
                McopConstants.GraphProviderCode,
                "entra.conditionalAccess.read",
                ["identity.conditionalAccessPolicy"],
                "critical"),
            ["exchange-mailflow"] = new(
                "Exchange mailflow",
                McopConstants.ExchangeProviderCode,
                McopConstants.MailFlowReadCapability,
                ["exchange.transportRule", "exchange.inboundConnector", "exchange.outboundConnector"],
                "critical"),
            ["device-configuration"] = new(
                "Intune device configuration",
                McopConstants.GraphProviderCode,
                McopConstants.DeviceConfigurationReadCapability,
                ["device.configurationProfile"],
                "high"),
            ["azure-policy"] = new(
                "Azure Policy assignments",
                McopConstants.AzureProviderCode,
                McopConstants.AzurePolicyReadCapability,
                ["azure.policyAssignment"],
                "critical")
        };

    private static readonly IReadOnlyDictionary<string, PlaybookDefinition> Playbooks =
        new Dictionary<string, PlaybookDefinition>(StringComparer.Ordinal)
        {
            [McopConstants.TenantLockoutPlaybookCode] = new(
                "Tenant lockout readiness",
                "critical",
                "Valideer emergency access, offline procedures, contacts en een non-destructive tabletop.",
                [
                    new("emergency-access", "Emergency-accessrecord gecontroleerd"),
                    new("offline-procedure", "Offline herstelprocedure gecontroleerd"),
                    new("admin-contacts", "Admincontacten en escalatie gecontroleerd"),
                    new("tabletop", "Tenant-lockouttabletop uitgevoerd"),
                    new("post-review", "Evidence en post-review afgerond")
                ]),
            [McopConstants.ConfigurationChangeWorkflowCode] = new(
                "Configuration regression recovery",
                "critical",
                "Valideer baseline, drift, recoverybesluit, controlled restore en post-validation.",
                [
                    new("baseline", "Approved baseline geïdentificeerd"),
                    new("current-snapshot", "Verse current snapshot vastgelegd"),
                    new("drift", "Drift en impact geëvalueerd"),
                    new("recovery-decision", "Recoverybesluit en canaryplan beoordeeld"),
                    new("post-validation", "Post-validation en evidence afgerond")
                ]),
            [McopConstants.PlatformRestorePlaybookCode] = new(
                "Isolated platform restore readiness",
                "high",
                "Registreer een geïsoleerde platformbackup-/restoretest zonder shelluitvoering vanuit de UI.",
                [
                    new("backup-hash", "Backuphash en retentie gecontroleerd"),
                    new("isolated-restore", "Geïsoleerde restore uitgevoerd"),
                    new("migrations", "Migraties en schema gecontroleerd"),
                    new("health", "API, web, worker en databasehealth gecontroleerd"),
                    new("report", "RTO/RPO en eindrapport vastgelegd")
                ])
        };

    private static readonly IReadOnlySet<string> ForbiddenPropertyNames =
        new HashSet<string>(
            [
                "createdDateTime",
                "modifiedDateTime",
                "lastModifiedDateTime",
                "collectedAt",
                "freshUntil",
                "password",
                "passwordProfile",
                "secret",
                "secretText",
                "token",
                "accessToken",
                "refreshToken",
                "credential",
                "credentials",
                "privateKey",
                "certificate",
                "certificateData",
                "payload",
                "scriptContent",
                "hardwareHash",
                "productKey",
                "messageContent",
                "fileContent"
            ],
            StringComparer.OrdinalIgnoreCase);

    private bool IsMockProfile =>
        string.Equals(configuration["MCOP_PROFILE"] ?? "live", "mock", StringComparison.OrdinalIgnoreCase);

    public async Task<ConfigurationRecoverySnapshotDto> GetSnapshotAsync(
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        await RequireCapabilityAsync(
            scope,
            McopConstants.ConfigurationReadCapability,
            allowReadOnly: true,
            cancellationToken);

        var authorizedProfiles = Profiles
            .Where(entry => AllowsProfile(scope, entry.Value, "read"))
            .ToArray();
        var authorizedProfileCodes = authorizedProfiles
            .Select(entry => entry.Key)
            .ToHashSet(StringComparer.Ordinal);

        var snapshots = (await database.ConfigurationSnapshots.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId)
                .ToListAsync(cancellationToken))
            .Where(item => authorizedProfileCodes.Contains(item.ProfileCode))
            .OrderByDescending(item => item.CapturedAt)
            .Take(200)
            .ToArray();
        var baselines = (await database.ConfigurationBaselines.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId)
                .ToListAsync(cancellationToken))
            .Where(item => authorizedProfileCodes.Contains(item.ProfileCode))
            .OrderByDescending(item => item.UpdatedAt)
            .Take(200)
            .ToArray();
        var authorizedBaselineIds = baselines.Select(item => item.Id).ToHashSet();
        var drifts = (await database.ConfigurationDrifts.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId)
                .ToListAsync(cancellationToken))
            .Where(item => authorizedBaselineIds.Contains(item.BaselineId))
            .OrderByDescending(item => item.EvaluatedAt)
            .Take(200)
            .ToArray();
        var recoveryRuns = (await database.ConfigurationRecoveryRuns.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId)
                .ToListAsync(cancellationToken))
            .Where(item => authorizedBaselineIds.Contains(item.BaselineId))
            .OrderByDescending(item => item.CreatedAt)
            .Take(100)
            .ToArray();
        var playbookRuns = (await PortableQuery.LatestAsync(
                database.Database,
                database.RecoveryPlaybookRuns.AsNoTracking()
                    .Where(item => item.TenantId == scope.TenantId),
                item => item.CreatedAt,
                100,
                cancellationToken))
            .ToArray();

        var actorCapabilities = await database.Capabilities.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ActorId == scope.Actor.PlatformUserId)
            .ToDictionaryAsync(item => item.Code, StringComparer.Ordinal, cancellationToken);
        var objectTypes = authorizedProfiles.SelectMany(item => item.Value.ObjectTypes).Distinct().ToArray();
        var currentObjects = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.DeletedAt == null
                && objectTypes.Contains(item.ObjectType))
            .ToListAsync(cancellationToken);
        var now = clock.UtcNow;
        var profileDtos = authorizedProfiles.Select(entry =>
        {
            var definition = entry.Value;
            var items = currentObjects
                .Where(item => item.ProviderCode == definition.ProviderCode
                    && definition.ObjectTypes.Contains(item.ObjectType, StringComparer.Ordinal))
                .ToArray();
            actorCapabilities.TryGetValue(definition.ReadCapabilityCode, out var readCapability);
            actorCapabilities.TryGetValue(
                McopConstants.ConfigurationSnapshotCaptureCapability,
                out var captureCapability);
            actorCapabilities.TryGetValue(
                McopConstants.ConfigurationRestoreExecuteCapability,
                out var restoreCapability);
            var captureAvailability = FirstBlockingAvailability(readCapability, captureCapability);
            var captureReason = FirstBlockingReason(readCapability, captureCapability);
            var captureExplanation = FirstBlockingExplanation(readCapability, captureCapability)
                ?? "De broncapability en server-side snapshotcapability zijn beschikbaar.";
            var restoreAvailability = IsMockProfile
                ? restoreCapability?.Availability ?? "unavailable"
                : "unavailable";
            var restoreReason = IsMockProfile
                ? restoreCapability?.ReasonCode
                : "liveRestoreNotRegistered";
            var restoreExplanation = IsMockProfile
                ? restoreCapability?.Explanation
                    ?? "De mock controlled-restorecapability is nog niet geëvalueerd."
                : "Voor deze provider is geen typed live restore-operation geregistreerd.";
            return new ConfigurationProfileDto(
                entry.Key,
                definition.DisplayName,
                definition.ProviderCode,
                definition.ReadCapabilityCode,
                captureAvailability,
                captureReason,
                captureExplanation,
                restoreAvailability,
                restoreReason,
                restoreExplanation,
                IsMockProfile ? "mockControlled" : "unavailable",
                definition.ObjectTypes,
                items.Length,
                ProfileFreshness(items, now, definition.ProviderCode));
        }).ToArray();

        return new ConfigurationRecoverySnapshotDto(
            profileDtos,
            snapshots.Select(MapSnapshot).ToArray(),
            baselines.Select(MapBaseline).ToArray(),
            drifts.Select(MapDrift).ToArray(),
            recoveryRuns.Select(MapRecoveryRun).ToArray(),
            Playbooks.Select(entry => MapPlaybook(entry.Key, entry.Value)).ToArray(),
            playbookRuns.Select(MapPlaybookRun).ToArray(),
            now);
    }

    public async Task<ConfigurationSnapshotMetadataDto> CaptureSnapshotAsync(
        ConfigurationSnapshotCaptureRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireOperatorScopeAsync("execute", cancellationToken);
        await RequireCapabilityAsync(
            scope,
            McopConstants.ConfigurationSnapshotCaptureCapability,
            allowReadOnly: true,
            cancellationToken);
        var (profileCode, profile) = RequireProfile(request.ProfileCode);
        RequireProfileScope(scope, profile, "execute");
        await RequireCapabilityAsync(
            scope,
            profile.ReadCapabilityCode,
            allowReadOnly: true,
            cancellationToken);
        var scenario = NormalizeEnum(
            request.Scenario ?? "current",
            ["current", "configurationDrift"],
            "scenario");
        if (scenario != "current" && !IsMockProfile)
        {
            throw Problem(
                409,
                "configuration.mockScenarioUnavailable",
                "Mockscenario niet beschikbaar",
                "Een configuratiedriftscenario kan uitsluitend in mockmode worden toegepast.");
        }
        if (scenario == "configurationdrift")
        {
            await ApplyMockDriftAsync(scope, profileCode, profile, cancellationToken);
        }

        var retainUntil = request.RetainUntil ?? clock.UtcNow.AddDays(180);
        if (retainUntil < clock.UtcNow.AddDays(1) || retainUntil > clock.UtcNow.AddYears(7))
        {
            throw Problem(
                400,
                "configuration.retentionInvalid",
                "Retentie ongeldig",
                "Kies een snapshotretentie tussen één dag en zeven jaar.");
        }

        var snapshot = await PersistSnapshotAsync(
            scope,
            profileCode,
            profile,
            scenario == "current" ? "inventory" : "mockScenario",
            retainUntil,
            correlationId,
            cancellationToken);
        AddAudit(
            scope,
            "ConfigurationSnapshotCaptured",
            "configuration.snapshot",
            snapshot.Id.ToString("D"),
            correlationId,
            "Encrypted normalized configurationsnapshot is vastgelegd.",
            new
            {
                snapshot.Id,
                snapshot.ProfileCode,
                snapshot.ProviderCode,
                snapshot.SchemaVersion,
                snapshot.SourceMode,
                snapshot.ContentHash,
                snapshot.ContentSize,
                snapshot.ItemCount,
                snapshot.RestoreSupport,
                snapshot.ProviderState,
                snapshot.CapturedAt,
                snapshot.FreshUntil,
                snapshot.RetainUntil
            },
            classification: "restricted");
        await database.SaveChangesAsync(cancellationToken);
        return MapSnapshot(snapshot);
    }

    public async Task<ConfigurationBaselineDto> CreateBaselineAsync(
        ConfigurationBaselineCreateRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireOperatorScopeAsync("plan", cancellationToken);
        await RequireCapabilityAsync(
            scope,
            McopConstants.ConfigurationBaselineManageCapability,
            allowReadOnly: true,
            cancellationToken);
        var snapshot = await database.ConfigurationSnapshots.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == request.SnapshotId && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "configuration.snapshotNotFound",
                "Snapshot niet gevonden",
                "De snapshot bestaat niet binnen de actieve tenant.");
        var name = RequiredText(request.Name, 3, 200, "name");
        ValidateReviewAt(request.ReviewAt);
        var profile = Profiles[snapshot.ProfileCode];
        RequireProfileScope(scope, profile, "plan");
        var nextVersion = (await database.ConfigurationBaselines.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ProfileCode == snapshot.ProfileCode
                && item.Name == name)
            .Select(item => (int?)item.Version)
            .MaxAsync(cancellationToken) ?? 0) + 1;
        var manifest = CreateManifest(
            snapshot.ProfileCode,
            profile,
            name,
            nextVersion,
            snapshot.ContentHash,
            "mcop-captured-snapshot",
            clock.UtcNow);
        var manifestJson = Canonicalize(Serialize(manifest));
        var now = clock.UtcNow;
        var baseline = new ConfigurationBaseline
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            SourceSnapshotId = snapshot.Id,
            CreatedBy = scope.Actor.PlatformUserId,
            Name = name,
            ProfileCode = snapshot.ProfileCode,
            Version = nextVersion,
            Status = "draft",
            ManifestJson = manifestJson,
            ManifestHash = Hash(manifestJson),
            ContentHash = snapshot.ContentHash,
            CorrelationId = correlationId,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now,
            ReviewAt = request.ReviewAt
        };
        database.ConfigurationBaselines.Add(baseline);
        AddAudit(
            scope,
            "ConfigurationBaselineDrafted",
            "configuration.baseline",
            baseline.Id.ToString("D"),
            correlationId,
            "Configurationbaseline is als niet-actieve draft gemaakt.",
            new
            {
                baseline.Id,
                baseline.Name,
                baseline.ProfileCode,
                baseline.Version,
                baseline.Status,
                baseline.SourceSnapshotId,
                baseline.ContentHash,
                baseline.ManifestHash,
                baseline.ReviewAt
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapBaseline(baseline);
    }

    public async Task<ConfigurationBaselineDto> ApproveBaselineAsync(
        Guid id,
        ConfigurationBaselineApprovalRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireChangeAdministratorScopeAsync(
            McopConstants.ConfigurationBaselineManageCapability,
            "execute",
            cancellationToken);
        var reason = RequiredText(request.Reason, 10, 1000, "reason");
        var baseline = await database.ConfigurationBaselines
            .SingleOrDefaultAsync(
                item => item.Id == id && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "configuration.baselineNotFound",
                "Baseline niet gevonden",
                "De baseline bestaat niet binnen de actieve tenant.");
        RequireProfileScope(scope, Profiles[baseline.ProfileCode], "execute");
        if (baseline.RowVersion != request.RowVersion)
        {
            throw Problem(
                409,
                "configuration.baselineStale",
                "Baseline gewijzigd",
                "Vernieuw de baseline voordat je hem goedkeurt.");
        }
        if (baseline.Status != "draft")
        {
            throw Problem(
                409,
                "configuration.baselineImmutable",
                "Baseline immutable",
                "Alleen een draft kan worden goedgekeurd; approved baselines worden niet overschreven.");
        }

        baseline.Status = "approved";
        baseline.ApprovedBy = scope.Actor.PlatformUserId;
        baseline.ApprovedAt = clock.UtcNow;
        baseline.UpdatedAt = clock.UtcNow;
        baseline.RowVersion++;
        AddAudit(
            scope,
            "ConfigurationBaselineApproved",
            "configuration.baseline",
            baseline.Id.ToString("D"),
            correlationId,
            "Configurationbaseline is expliciet goedgekeurd en immutable gemaakt.",
            new
            {
                baseline.Id,
                baseline.Name,
                baseline.ProfileCode,
                baseline.Version,
                baseline.ContentHash,
                baseline.ManifestHash,
                baseline.ApprovedBy,
                baseline.ApprovedAt,
                reasonHash = Hash(reason)
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapBaseline(baseline);
    }

    public async Task<ConfigurationBaselineManifestDto> ExportManifestAsync(
        Guid id,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        await RequireCapabilityAsync(
            scope,
            McopConstants.ConfigurationReadCapability,
            allowReadOnly: true,
            cancellationToken);
        var baseline = await database.ConfigurationBaselines.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == id && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "configuration.baselineNotFound",
                "Baseline niet gevonden",
                "De baseline bestaat niet binnen de actieve tenant.");
        RequireProfileScope(scope, Profiles[baseline.ProfileCode], "read");
        var manifest = Deserialize<ConfigurationBaselineManifestDto>(baseline.ManifestJson)
            ?? throw Problem(
                500,
                "configuration.manifestInvalid",
                "Manifest ongeldig",
                "De opgeslagen baseline bevat geen leesbaar manifest.");
        AddAudit(
            scope,
            "ConfigurationBaselineManifestRead",
            "configuration.baseline",
            baseline.Id.ToString("D"),
            correlationId,
            "Declaratief baseline-manifest is gelezen zonder snapshotpayload.",
            new
            {
                baseline.Id,
                baseline.ManifestHash,
                baseline.ProfileCode,
                baseline.Version
            });
        await database.SaveChangesAsync(cancellationToken);
        return manifest;
    }

    public async Task<ConfigurationBaselineDto> ImportManifestAsync(
        ConfigurationBaselineImportRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireOperatorScopeAsync("plan", cancellationToken);
        await RequireCapabilityAsync(
            scope,
            McopConstants.ConfigurationBaselineManageCapability,
            allowReadOnly: true,
            cancellationToken);
        var manifest = ValidateManifest(request.Manifest);
        RequireProfileScope(scope, Profiles[manifest.ProfileCode], "plan");
        ValidateReviewAt(request.ReviewAt);
        var snapshot = (await database.ConfigurationSnapshots.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ProfileCode == manifest.ProfileCode
                && item.ContentHash == manifest.ContentHash)
            .ToListAsync(cancellationToken))
            .OrderByDescending(item => item.CapturedAt)
            .FirstOrDefault()
            ?? throw Problem(
                422,
                "configuration.manifestSnapshotMissing",
                "Lokale snapshot ontbreekt",
                "Import activeert geen externe IDs of payload. Leg eerst binnen deze tenant een snapshot met dezelfde contenthash vast.");
        var name = RequiredText(manifest.BaselineName, 3, 200, "baselineName");
        var nextVersion = (await database.ConfigurationBaselines.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ProfileCode == manifest.ProfileCode
                && item.Name == name)
            .Select(item => (int?)item.Version)
            .MaxAsync(cancellationToken) ?? 0) + 1;
        var imported = manifest with
        {
            BaselineVersion = nextVersion,
            Source = "mcop-policy-as-code-import",
            GeneratedAt = clock.UtcNow
        };
        var manifestJson = Canonicalize(Serialize(imported));
        var now = clock.UtcNow;
        var baseline = new ConfigurationBaseline
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            SourceSnapshotId = snapshot.Id,
            CreatedBy = scope.Actor.PlatformUserId,
            Name = name,
            ProfileCode = manifest.ProfileCode,
            Version = nextVersion,
            Status = "draft",
            ManifestJson = manifestJson,
            ManifestHash = Hash(manifestJson),
            ContentHash = manifest.ContentHash,
            CorrelationId = correlationId,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now,
            ReviewAt = request.ReviewAt
        };
        database.ConfigurationBaselines.Add(baseline);
        AddAudit(
            scope,
            "ConfigurationBaselineManifestImported",
            "configuration.baseline",
            baseline.Id.ToString("D"),
            correlationId,
            "Schema-valide policy-as-codebaseline is als niet-actieve draft geïmporteerd.",
            new
            {
                baseline.Id,
                baseline.ProfileCode,
                baseline.Version,
                baseline.ContentHash,
                baseline.ManifestHash,
                baseline.SourceSnapshotId
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapBaseline(baseline);
    }

    public async Task<ConfigurationDriftDto> EvaluateDriftAsync(
        ConfigurationDriftEvaluateRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireOperatorScopeAsync("compare", cancellationToken);
        await RequireCapabilityAsync(
            scope,
            McopConstants.ConfigurationDriftEvaluateCapability,
            allowReadOnly: true,
            cancellationToken);
        var existing = await database.ConfigurationDrifts.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == scope.TenantId
                    && item.BaselineId == request.BaselineId
                    && item.CurrentSnapshotId == request.CurrentSnapshotId,
                cancellationToken);
        if (existing is not null)
        {
            var existingBaseline = await database.ConfigurationBaselines.AsNoTracking()
                .SingleAsync(
                    item => item.Id == existing.BaselineId && item.TenantId == scope.TenantId,
                    cancellationToken);
            RequireProfileScope(scope, Profiles[existingBaseline.ProfileCode], "compare");
            return MapDrift(existing);
        }

        var baseline = await database.ConfigurationBaselines.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == request.BaselineId && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "configuration.baselineNotFound",
                "Baseline niet gevonden",
                "De baseline bestaat niet binnen de actieve tenant.");
        RequireProfileScope(scope, Profiles[baseline.ProfileCode], "compare");
        if (baseline.Status != "approved")
        {
            throw Problem(
                409,
                "configuration.baselineNotApproved",
                "Baseline niet goedgekeurd",
                "Alleen een expliciet approved baseline kan drift classificeren.");
        }
        var current = await database.ConfigurationSnapshots.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == request.CurrentSnapshotId && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "configuration.snapshotNotFound",
                "Current snapshot niet gevonden",
                "De current snapshot bestaat niet binnen de actieve tenant.");
        if (current.ProfileCode != baseline.ProfileCode)
        {
            throw Problem(
                400,
                "configuration.profileMismatch",
                "Profielen verschillen",
                "Baseline en current snapshot moeten hetzelfde configurationprofiel gebruiken.");
        }

        var baselineSnapshot = await database.ConfigurationSnapshots.AsNoTracking()
            .SingleAsync(
                item => item.Id == baseline.SourceSnapshotId && item.TenantId == scope.TenantId,
                cancellationToken);
        var desiredPayload = DecryptAndVerify(baselineSnapshot);
        var currentPayload = DecryptAndVerify(current);
        var changes = CalculateDrift(desiredPayload, currentPayload, Profiles[baseline.ProfileCode]);
        var status = changes.Count == 0 ? "inSync" : "driftDetected";
        var classification = changes.Count == 0 ? "expectedApprovedChange" : "unapprovedDrift";
        var risk = changes.Count == 0 ? "low" : Profiles[baseline.ProfileCode].Risk;
        var changesJson = Canonicalize(Serialize(changes));
        var drift = new ConfigurationDrift
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            BaselineId = baseline.Id,
            CurrentSnapshotId = current.Id,
            EvaluatedBy = scope.Actor.PlatformUserId,
            Status = status,
            Classification = classification,
            Risk = risk,
            RestoreSupport = IsMockProfile ? "mockControlled" : "unavailable",
            ChangesJson = changesJson,
            DiffHash = Hash(changesJson),
            CorrelationId = correlationId,
            EvaluatedAt = clock.UtcNow
        };
        database.ConfigurationDrifts.Add(drift);
        AddAudit(
            scope,
            "ConfigurationDriftEvaluated",
            "configuration.drift",
            drift.Id.ToString("D"),
            correlationId,
            "Configurationdrift is server-side semantisch geëvalueerd.",
            new
            {
                drift.Id,
                drift.BaselineId,
                drift.CurrentSnapshotId,
                drift.Status,
                drift.Classification,
                drift.Risk,
                drift.RestoreSupport,
                changeCount = changes.Count,
                drift.DiffHash
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapDrift(drift);
    }

    public async Task<ConfigurationRecoveryPreviewDto> PreviewRecoveryAsync(
        ConfigurationRecoveryPreviewRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireChangeAdministratorScopeAsync(
            McopConstants.ConfigurationRestoreExecuteCapability,
            "plan",
            cancellationToken,
            allowPlanning: true);
        if (!IsMockProfile)
        {
            throw LiveRestoreUnavailable();
        }
        if (request.CanaryPercent is < 1 or > 50)
        {
            throw Problem(
                400,
                "configuration.canaryPercentInvalid",
                "Canarypercentage ongeldig",
                "Kies een canarypercentage tussen 1 en 50.");
        }
        var drift = await database.ConfigurationDrifts.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == request.DriftId && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "configuration.driftNotFound",
                "Drift niet gevonden",
                "De driftevaluatie bestaat niet binnen de actieve tenant.");
        if (drift.Status != "driftDetected")
        {
            throw Problem(
                409,
                "configuration.restoreNoChanges",
                "Geen herstel nodig",
                "Een in-sync vergelijking maakt geen restorepreview.");
        }
        var baseline = await database.ConfigurationBaselines.AsNoTracking()
            .SingleAsync(
                item => item.Id == drift.BaselineId && item.TenantId == scope.TenantId,
                cancellationToken);
        var current = await database.ConfigurationSnapshots.AsNoTracking()
            .SingleAsync(
                item => item.Id == drift.CurrentSnapshotId && item.TenantId == scope.TenantId,
                cancellationToken);
        if (current.FreshUntil <= clock.UtcNow)
        {
            throw Problem(
                409,
                "configuration.snapshotStale",
                "Current snapshot is stale",
                "Leg een verse current snapshot vast voordat je herstel voorbereidt.");
        }
        var (_, profile) = RequireProfile(baseline.ProfileCode);
        RequireProfileScope(scope, profile, "plan");
        var livePayload = await BuildCurrentPayloadAsync(scope.TenantId, baseline.ProfileCode, profile, cancellationToken);
        if (!FixedEquals(Hash(livePayload), current.ContentHash))
        {
            throw Problem(
                409,
                "configuration.snapshotChanged",
                "Configuratie gewijzigd",
                "De actuele mockproviderstate wijkt af van de gekozen current snapshot. Capture en evalueer opnieuw.");
        }

        var changes = Deserialize<IReadOnlyList<ConfigurationDriftChangeDto>>(drift.ChangesJson) ?? [];
        var targetIds = changes.Select(ChangeTargetId)
            .Where(item => item is not null)
            .Select(item => item!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (targetIds.Length == 0)
        {
            throw Problem(
                422,
                "configuration.restoreTargetsMissing",
                "Geen herstelbare targets",
                "De drift bevat geen exact mapbare bestaande configurationtargets.");
        }
        var canaryCount = Math.Max(1, (int)Math.Ceiling(targetIds.Length * request.CanaryPercent / 100d));
        var canaryIds = targetIds.Take(canaryCount).ToArray();
        var versions = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ProviderCode == profile.ProviderCode
                && targetIds.Contains(item.ExternalId)
                && item.DeletedAt == null)
            .ToDictionaryAsync(item => item.ExternalId, item => item.ProviderVersion, StringComparer.Ordinal, cancellationToken);
        if (versions.Count != targetIds.Length)
        {
            throw Problem(
                422,
                "configuration.mappingIncomplete",
                "Targetmapping onvolledig",
                "Een of meer drifttargets bestaan niet meer in de actuele providerprojectie.");
        }
        var now = clock.UtcNow;
        var confirmation = $"RESTORE {baseline.Name} CANARY {canaryIds.Length}";
        var fingerprint = Hash(string.Join(
            '\n',
            scope.TenantId.ToString("D"),
            baseline.Id.ToString("D"),
            current.Id.ToString("D"),
            drift.Id.ToString("D"),
            drift.DiffHash,
            request.CanaryPercent.ToString(),
            string.Join("|", targetIds),
            string.Join("|", canaryIds),
            Canonicalize(Serialize(versions)),
            now.ToUniversalTime().ToString("O")));
        var preview = new ConfigurationRecoveryPreview
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            BaselineId = baseline.Id,
            CurrentSnapshotId = current.Id,
            DriftId = drift.Id,
            ActorId = scope.Actor.PlatformUserId,
            TargetIdsJson = Serialize(targetIds),
            CanaryIdsJson = Serialize(canaryIds),
            ProviderVersionsJson = Serialize(versions),
            DiffHash = drift.DiffHash,
            Fingerprint = fingerprint,
            ConfirmationText = confirmation,
            Status = "active",
            CorrelationId = correlationId,
            CanaryPercent = request.CanaryPercent,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(10)
        };
        database.ConfigurationRecoveryPreviews.Add(preview);
        AddAudit(
            scope,
            "ConfigurationRecoveryPreviewCreated",
            "configuration.recoveryPreview",
            preview.Id.ToString("D"),
            correlationId,
            "Controlled restorepreview met canaryplan is vastgelegd.",
            new
            {
                preview.Id,
                preview.BaselineId,
                preview.CurrentSnapshotId,
                preview.DriftId,
                preview.DiffHash,
                preview.Fingerprint,
                targetCount = targetIds.Length,
                canaryCount = canaryIds.Length,
                preview.CanaryPercent,
                preview.ExpiresAt
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapPreview(preview);
    }

    public async Task<ConfigurationRecoveryRunDto> ExecuteRecoveryAsync(
        ConfigurationRecoveryExecuteRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireChangeAdministratorScopeAsync(
            McopConstants.ConfigurationRestoreExecuteCapability,
            "execute",
            cancellationToken);
        if (!IsMockProfile)
        {
            throw LiveRestoreUnavailable();
        }
        var scenario = NormalizeEnum(
            request.Scenario ?? "standard",
            ["standard", "canaryFailure", "pauseAfterCanary"],
            "scenario");
        var idempotencyKey = RequiredText(request.IdempotencyKey, 8, 200, "idempotencyKey");
        var intentHash = Hash(string.Join(
            '\n',
            request.PreviewId.ToString("D"),
            request.Fingerprint,
            request.ConfirmationText,
            scenario));
        var existing = await database.ConfigurationRecoveryRuns.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == scope.TenantId
                    && item.IdempotencyKey == idempotencyKey,
                cancellationToken);
        if (existing is not null)
        {
            if (!FixedEquals(existing.IntentHash, intentHash))
            {
                throw Problem(
                    409,
                    "configuration.idempotencyConflict",
                    "Idempotencyconflict",
                    "De idempotency-key hoort al bij een andere restore-intentie.");
            }
            return MapRecoveryRun(existing);
        }

        var preview = await database.ConfigurationRecoveryPreviews
            .SingleOrDefaultAsync(
                item => item.Id == request.PreviewId && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "configuration.previewNotFound",
                "Restorepreview niet gevonden",
                "De preview bestaat niet binnen de actieve tenant.");
        ValidatePreview(scope, preview, request.Fingerprint, request.ConfirmationText);
        var baseline = await database.ConfigurationBaselines.AsNoTracking()
            .SingleAsync(
                item => item.Id == preview.BaselineId && item.TenantId == scope.TenantId,
                cancellationToken);
        var (_, profile) = RequireProfile(baseline.ProfileCode);
        RequireProfileScope(scope, profile, "execute");
        await ValidateFrozenCurrentAsync(scope, preview, profile, cancellationToken);
        var beforePayload = await BuildCurrentPayloadAsync(
            scope.TenantId,
            baseline.ProfileCode,
            profile,
            cancellationToken);
        var now = clock.UtcNow;
        var run = new ConfigurationRecoveryRun
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            PreviewId = preview.Id,
            BaselineId = baseline.Id,
            ActorId = scope.Actor.PlatformUserId,
            Status = "running",
            Stage = "preflight",
            Scenario = scenario,
            IdempotencyKey = idempotencyKey,
            IntentHash = intentHash,
            StepsJson = Serialize(CreateRecoverySteps()),
            CompensationPayloadEncrypted = protector.Protect(
                CompensationPurpose(scope.TenantId, preview.Id),
                Encoding.UTF8.GetBytes(beforePayload)),
            CompensationKeyId = protector.CurrentKeyId,
            CorrelationId = correlationId,
            Attempt = 1,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        preview.Status = "consumed";
        preview.ConsumedAt = now;
        database.ConfigurationRecoveryRuns.Add(run);
        AddAudit(
            scope,
            "ConfigurationRecoveryStarted",
            "configuration.recoveryRun",
            run.Id.ToString("D"),
            correlationId,
            "Controlled mock restore is gestart via de frozen preview.",
            new
            {
                run.Id,
                run.PreviewId,
                run.BaselineId,
                run.Status,
                run.Stage,
                run.Scenario,
                run.Attempt,
                run.IntentHash
            });
        await database.SaveChangesAsync(cancellationToken);
        await RunPreflightAndCanaryAsync(scope, run, preview, baseline, profile, cancellationToken);
        return MapRecoveryRun(run);
    }

    public async Task<ConfigurationRecoveryRunDto> ResumeRecoveryAsync(
        Guid id,
        ConfigurationRecoveryTransitionRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireChangeAdministratorScopeAsync(
            McopConstants.ConfigurationRestoreExecuteCapability,
            "execute",
            cancellationToken);
        var reason = RequiredText(request.Reason, 10, 1000, "reason");
        var run = await LoadRecoveryRunAsync(scope.TenantId, id, cancellationToken);
        ValidateRunVersion(run, request.RowVersion);
        if (run.Status != "waiting" || run.Stage != "canaryValidated")
        {
            throw Problem(
                409,
                "configuration.recoveryNotResumable",
                "Run niet hervatbaar",
                "Alleen een run die na gevalideerde canary wacht kan worden hervat.");
        }
        var preview = await database.ConfigurationRecoveryPreviews.AsNoTracking()
            .SingleAsync(item => item.Id == run.PreviewId, cancellationToken);
        var baseline = await database.ConfigurationBaselines.AsNoTracking()
            .SingleAsync(item => item.Id == run.BaselineId, cancellationToken);
        var profile = Profiles[baseline.ProfileCode];
        RequireProfileScope(scope, profile, "execute");
        run.Status = "running";
        run.Stage = "rollout";
        run.SafeMessage = null;
        run.UpdatedAt = clock.UtcNow;
        run.RowVersion++;
        AddAudit(
            scope,
            "ConfigurationRecoveryResumed",
            "configuration.recoveryRun",
            run.Id.ToString("D"),
            correlationId,
            "Controlled restore is na de canarycheckpoint hervat.",
            new { run.Id, run.PreviewId, reasonHash = Hash(reason), run.RowVersion });
        await database.SaveChangesAsync(cancellationToken);
        await CompleteRolloutAsync(scope, run, preview, baseline, profile, cancellationToken);
        return MapRecoveryRun(run);
    }

    public async Task<ConfigurationRecoveryRunDto> CancelRecoveryAsync(
        Guid id,
        ConfigurationRecoveryTransitionRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireChangeAdministratorScopeAsync(
            McopConstants.ConfigurationRestoreExecuteCapability,
            "execute",
            cancellationToken);
        var reason = RequiredText(request.Reason, 10, 1000, "reason");
        var run = await LoadRecoveryRunAsync(scope.TenantId, id, cancellationToken);
        ValidateRunVersion(run, request.RowVersion);
        if (run.Status != "waiting" || run.Stage != "canaryValidated")
        {
            throw Problem(
                409,
                "configuration.recoveryNotCancellable",
                "Run niet annuleerbaar",
                "Annulering is alleen veilig op het persistente canarycheckpoint.");
        }
        var preview = await database.ConfigurationRecoveryPreviews.AsNoTracking()
            .SingleAsync(item => item.Id == run.PreviewId, cancellationToken);
        var baseline = await database.ConfigurationBaselines.AsNoTracking()
            .SingleAsync(item => item.Id == run.BaselineId, cancellationToken);
        var profile = Profiles[baseline.ProfileCode];
        RequireProfileScope(scope, profile, "execute");
        var canaryIds = Deserialize<string[]>(preview.CanaryIdsJson) ?? [];
        await RestoreCompensationAsync(scope.TenantId, run, profile, canaryIds, cancellationToken);
        var steps = ReadSteps(run);
        CompleteStep(steps, "compensation", "passed", "Canary is teruggezet naar de voor-snapshot.", clock.UtcNow);
        run.StepsJson = Serialize(steps);
        run.Status = "cancelled";
        run.Stage = "cancelled";
        run.CancellationRequestedAt = clock.UtcNow;
        run.CompletedAt = clock.UtcNow;
        run.UpdatedAt = clock.UtcNow;
        run.RowVersion++;
        run.SafeMessage = "Run geannuleerd op het canarycheckpoint; fictieve canarywijzigingen zijn gecompenseerd.";
        run.ReportHash = RecoveryReportHash(run, preview, "cancelled");
        AddAudit(
            scope,
            "ConfigurationRecoveryCancelled",
            "configuration.recoveryRun",
            run.Id.ToString("D"),
            correlationId,
            "Controlled restore is veilig geannuleerd en de canary is gecompenseerd.",
            new
            {
                run.Id,
                run.PreviewId,
                run.Status,
                run.Stage,
                run.ReportHash,
                reasonHash = Hash(reason)
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapRecoveryRun(run);
    }

    public async Task<ConfigurationRecoveryRunDto> RetryRecoveryAsync(
        Guid id,
        ConfigurationRecoveryTransitionRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireChangeAdministratorScopeAsync(
            McopConstants.ConfigurationRestoreExecuteCapability,
            "execute",
            cancellationToken);
        var reason = RequiredText(request.Reason, 10, 1000, "reason");
        var prior = await LoadRecoveryRunAsync(scope.TenantId, id, cancellationToken);
        ValidateRunVersion(prior, request.RowVersion);
        if (prior.Status != "failed")
        {
            throw Problem(
                409,
                "configuration.recoveryNotRetryable",
                "Run niet retrybaar",
                "Alleen een gefaalde en gecompenseerde recoveryrun kan opnieuw worden gestart.");
        }
        var preview = await database.ConfigurationRecoveryPreviews.AsNoTracking()
            .SingleAsync(item => item.Id == prior.PreviewId, cancellationToken);
        var baseline = await database.ConfigurationBaselines.AsNoTracking()
            .SingleAsync(item => item.Id == prior.BaselineId, cancellationToken);
        var profile = Profiles[baseline.ProfileCode];
        RequireProfileScope(scope, profile, "execute");
        var beforePayload = await BuildCurrentPayloadAsync(
            scope.TenantId,
            baseline.ProfileCode,
            profile,
            cancellationToken);
        var frozenSnapshot = await database.ConfigurationSnapshots.AsNoTracking()
            .SingleAsync(item => item.Id == preview.CurrentSnapshotId, cancellationToken);
        if (!FixedEquals(Hash(beforePayload), frozenSnapshot.ContentHash))
        {
            throw Problem(
                409,
                "configuration.retryStateChanged",
                "Gecompenseerde state gewijzigd",
                "De providerstate wijkt af van de frozen voor-snapshot; capture en evalueer opnieuw.");
        }
        var now = clock.UtcNow;
        var retry = new ConfigurationRecoveryRun
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            PreviewId = preview.Id,
            BaselineId = baseline.Id,
            ActorId = scope.Actor.PlatformUserId,
            Status = "running",
            Stage = "preflight",
            Scenario = "standard",
            IdempotencyKey = $"retry:{prior.Id:D}:{prior.Attempt + 1}",
            IntentHash = Hash($"{prior.IntentHash}\nretry\n{prior.Attempt + 1}"),
            StepsJson = Serialize(CreateRecoverySteps()),
            CompensationPayloadEncrypted = protector.Protect(
                CompensationPurpose(scope.TenantId, preview.Id),
                Encoding.UTF8.GetBytes(beforePayload)),
            CompensationKeyId = protector.CurrentKeyId,
            CorrelationId = correlationId,
            Attempt = prior.Attempt + 1,
            RetryOfRunId = prior.Id,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        database.ConfigurationRecoveryRuns.Add(retry);
        AddAudit(
            scope,
            "ConfigurationRecoveryRetried",
            "configuration.recoveryRun",
            retry.Id.ToString("D"),
            correlationId,
            "Een gecompenseerde recoveryrun is met een nieuwe attempt opnieuw gestart.",
            new
            {
                retry.Id,
                retry.RetryOfRunId,
                retry.Attempt,
                retry.IntentHash,
                reasonHash = Hash(reason)
            });
        await database.SaveChangesAsync(cancellationToken);
        await RunPreflightAndCanaryAsync(scope, retry, preview, baseline, profile, cancellationToken);
        return MapRecoveryRun(retry);
    }

    public async Task<RecoveryPlaybookRunDto> StartPlaybookAsync(
        RecoveryPlaybookStartRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireChangeAdministratorScopeAsync(
            McopConstants.RecoveryPlaybookRunCapability,
            "execute",
            cancellationToken);
        var code = request.PlaybookCode?.Trim() ?? string.Empty;
        if (!Playbooks.TryGetValue(code, out var definition))
        {
            throw Problem(
                400,
                "recovery.playbookUnknown",
                "Playbook onbekend",
                "Kies een versioned recoveryplaybook uit de registry.");
        }
        if (request.RtoMinutes is < 5 or > 10080 || request.RpoMinutes is < 0 or > 10080)
        {
            throw Problem(
                400,
                "recovery.objectiveInvalid",
                "RTO/RPO ongeldig",
                "RTO moet 5–10080 minuten zijn en RPO 0–10080 minuten.");
        }
        var now = clock.UtcNow;
        var run = new RecoveryPlaybookRun
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            ActorId = scope.Actor.PlatformUserId,
            PlaybookCode = code,
            PlaybookVersion = McopConstants.ConfigurationRecoveryVersion,
            Status = "running",
            StepsJson = Serialize(definition.Steps.Select(item =>
                new ConfigurationRecoveryStepDto(
                    item.Code,
                    item.DisplayName,
                    "pending",
                    null,
                    null,
                    null,
                    null,
                    null)).ToArray()),
            RtoMinutes = request.RtoMinutes,
            RpoMinutes = request.RpoMinutes,
            CorrelationId = correlationId,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        database.RecoveryPlaybookRuns.Add(run);
        AddAudit(
            scope,
            "RecoveryPlaybookStarted",
            "configuration.recoveryPlaybookRun",
            run.Id.ToString("D"),
            correlationId,
            "Versioned non-destructive recoveryplaybook is gestart.",
            new
            {
                run.Id,
                run.PlaybookCode,
                run.PlaybookVersion,
                run.RtoMinutes,
                run.RpoMinutes,
                stepCount = definition.Steps.Count,
                executesProviderWrites = false
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapPlaybookRun(run);
    }

    public async Task<RecoveryPlaybookRunDto> CheckpointPlaybookAsync(
        Guid id,
        RecoveryPlaybookCheckpointRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireChangeAdministratorScopeAsync(
            McopConstants.RecoveryPlaybookRunCapability,
            "execute",
            cancellationToken);
        var run = await database.RecoveryPlaybookRuns
            .SingleOrDefaultAsync(
                item => item.Id == id && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "recovery.playbookRunNotFound",
                "Playbookrun niet gevonden",
                "De playbookrun bestaat niet binnen de actieve tenant.");
        if (run.RowVersion != request.RowVersion)
        {
            throw Problem(
                409,
                "recovery.playbookRunStale",
                "Playbookrun gewijzigd",
                "Vernieuw de run voordat je een checkpoint vastlegt.");
        }
        if (run.Status != "running")
        {
            throw Problem(
                409,
                "recovery.playbookRunTerminal",
                "Playbookrun is terminaal",
                "Een terminale playbookrun kan niet worden gewijzigd.");
        }
        var result = NormalizeEnum(request.Result, ["passed", "failed", "blocked"], "result");
        var note = string.IsNullOrWhiteSpace(request.Note)
            ? null
            : RequiredText(request.Note, 3, 1000, "note");
        var evidenceReference = ValidateEvidenceReference(request.EvidenceReference);
        var steps = Deserialize<List<ConfigurationRecoveryStepDto>>(run.StepsJson) ?? [];
        var next = steps.FirstOrDefault(item => item.Status == "pending");
        if (next is null || next.Code != request.StepCode)
        {
            throw Problem(
                409,
                "recovery.checkpointOutOfOrder",
                "Checkpointvolgorde ongeldig",
                "Leg uitsluitend het eerstvolgende pending checkpoint vast.");
        }
        var index = steps.IndexOf(next);
        var now = clock.UtcNow;
        steps[index] = next with
        {
            Status = result == "passed" ? "succeeded" : "failed",
            Result = result,
            EvidenceReference = evidenceReference,
            Note = note,
            StartedAt = now,
            CompletedAt = now
        };
        run.StepsJson = Serialize(steps);
        run.ActualRecoveryMinutes = request.ActualRecoveryMinutes ?? run.ActualRecoveryMinutes;
        if (run.ActualRecoveryMinutes is < 0 or > 10080)
        {
            throw Problem(
                400,
                "recovery.actualDurationInvalid",
                "Hersteltijd ongeldig",
                "De werkelijke hersteltijd moet tussen 0 en 10080 minuten liggen.");
        }
        if (result != "passed" || steps.All(item => item.Status == "succeeded"))
        {
            run.Status = result == "passed" ? "succeeded" : "failed";
            run.Result = result == "passed"
                ? RecoveryObjectiveResult(run)
                : result;
            run.CompletedAt = now;
            run.ReportHash = PlaybookReportHash(run, steps);
        }
        run.UpdatedAt = now;
        run.RowVersion++;
        AddAudit(
            scope,
            "RecoveryPlaybookCheckpointRecorded",
            "configuration.recoveryPlaybookRun",
            run.Id.ToString("D"),
            correlationId,
            "Recoveryplaybookcheckpoint is auditwaardig vastgelegd.",
            new
            {
                run.Id,
                run.PlaybookCode,
                stepCode = request.StepCode,
                checkpointResult = result,
                evidenceReferenceHash = evidenceReference is null ? null : Hash(evidenceReference),
                noteHash = note is null ? null : Hash(note),
                run.Status,
                run.Result,
                run.ReportHash,
                run.RowVersion
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapPlaybookRun(run);
    }

    public async Task<RecoveryPlaybookRunDto> CancelPlaybookAsync(
        Guid id,
        ConfigurationRecoveryTransitionRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireChangeAdministratorScopeAsync(
            McopConstants.RecoveryPlaybookRunCapability,
            "execute",
            cancellationToken);
        var reason = RequiredText(request.Reason, 10, 1000, "reason");
        var run = await database.RecoveryPlaybookRuns
            .SingleOrDefaultAsync(
                item => item.Id == id && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "recovery.playbookRunNotFound",
                "Playbookrun niet gevonden",
                "De playbookrun bestaat niet binnen de actieve tenant.");
        if (run.RowVersion != request.RowVersion || run.Status != "running")
        {
            throw Problem(
                409,
                "recovery.playbookRunNotCancellable",
                "Playbookrun niet annuleerbaar",
                "Vernieuw de run; alleen een actieve playbookrun kan worden geannuleerd.");
        }
        var now = clock.UtcNow;
        run.Status = "cancelled";
        run.Result = "cancelled";
        run.CancellationRequestedAt = now;
        run.CompletedAt = now;
        run.UpdatedAt = now;
        run.RowVersion++;
        run.ReportHash = PlaybookReportHash(
            run,
            Deserialize<List<ConfigurationRecoveryStepDto>>(run.StepsJson) ?? []);
        AddAudit(
            scope,
            "RecoveryPlaybookCancelled",
            "configuration.recoveryPlaybookRun",
            run.Id.ToString("D"),
            correlationId,
            "Non-destructive recoveryplaybook is geannuleerd.",
            new
            {
                run.Id,
                run.PlaybookCode,
                run.Status,
                run.ReportHash,
                reasonHash = Hash(reason)
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapPlaybookRun(run);
    }

    private async Task RunPreflightAndCanaryAsync(
        RequestScope scope,
        ConfigurationRecoveryRun run,
        ConfigurationRecoveryPreview preview,
        ConfigurationBaseline baseline,
        ProfileDefinition profile,
        CancellationToken cancellationToken)
    {
        var steps = ReadSteps(run);
        CompleteStep(steps, "preflight", "passed", "Frozen preview, mappings, versions en hashes zijn geldig.", clock.UtcNow);
        run.Stage = "canary";
        run.StepsJson = Serialize(steps);
        run.UpdatedAt = clock.UtcNow;
        run.RowVersion++;
        await database.SaveChangesAsync(cancellationToken);

        var baselineSnapshot = await database.ConfigurationSnapshots.AsNoTracking()
            .SingleAsync(item => item.Id == baseline.SourceSnapshotId, cancellationToken);
        var desiredPayload = DecryptAndVerify(baselineSnapshot);
        var canaryIds = Deserialize<string[]>(preview.CanaryIdsJson) ?? [];
        StartStep(steps, "canary", clock.UtcNow);
        await ApplyPayloadAsync(scope.TenantId, profile, desiredPayload, canaryIds, cancellationToken);
        if (run.Scenario == "canaryfailure")
        {
            await RestoreCompensationAsync(scope.TenantId, run, profile, canaryIds, cancellationToken);
            CompleteStep(steps, "canary", "failed", "Geïnjecteerde mock canaryfailure; verdere rollout is niet gestart.", clock.UtcNow);
            CompleteStep(steps, "compensation", "passed", "Canary is teruggezet naar de voor-snapshot.", clock.UtcNow);
            run.StepsJson = Serialize(steps);
            run.Status = "failed";
            run.Stage = "compensated";
            run.FailureCode = "configuration.canaryValidationFailed";
            run.SafeMessage = "Canaryvalidatie faalde; rollout is gestopt en de fictieve canary is gecompenseerd.";
            run.CompletedAt = clock.UtcNow;
            run.UpdatedAt = clock.UtcNow;
            run.RowVersion++;
            run.ReportHash = RecoveryReportHash(run, preview, "canaryFailedCompensated");
            AddAudit(
                scope,
                "ConfigurationRecoveryCanaryFailed",
                "configuration.recoveryRun",
                run.Id.ToString("D"),
                run.CorrelationId,
                "Canaryvalidatie faalde; rollout stopte en compensation slaagde.",
                new
                {
                    run.Id,
                    run.PreviewId,
                    run.Status,
                    run.Stage,
                    run.FailureCode,
                    run.ReportHash,
                    canaryCount = canaryIds.Length
                });
            await database.SaveChangesAsync(cancellationToken);
            return;
        }

        if (!await ValidateTargetsAsync(
                scope.TenantId,
                profile,
                desiredPayload,
                canaryIds,
                cancellationToken))
        {
            await RestoreCompensationAsync(scope.TenantId, run, profile, canaryIds, cancellationToken);
            throw Problem(
                500,
                "configuration.canaryValidationFailed",
                "Canaryvalidatie mislukt",
                "De canary kon niet tegen de baseline worden gevalideerd en is gecompenseerd.");
        }
        CompleteStep(steps, "canary", "passed", "Canaryitems komen semantisch overeen met de approved baseline.", clock.UtcNow);
        run.StepsJson = Serialize(steps);
        if (run.Scenario == "pauseaftercanary")
        {
            run.Status = "waiting";
            run.Stage = "canaryValidated";
            run.SafeMessage = "Canary gevalideerd; hervat of annuleer op dit persistente veilige checkpoint.";
            run.UpdatedAt = clock.UtcNow;
            run.RowVersion++;
            AddAudit(
                scope,
                "ConfigurationRecoveryCanaryCheckpoint",
                "configuration.recoveryRun",
                run.Id.ToString("D"),
                run.CorrelationId,
                "Controlled restore wacht na een gevalideerde canary.",
                new { run.Id, run.Status, run.Stage, canaryCount = canaryIds.Length });
            await database.SaveChangesAsync(cancellationToken);
            return;
        }

        await CompleteRolloutAsync(scope, run, preview, baseline, profile, cancellationToken);
    }

    private async Task CompleteRolloutAsync(
        RequestScope scope,
        ConfigurationRecoveryRun run,
        ConfigurationRecoveryPreview preview,
        ConfigurationBaseline baseline,
        ProfileDefinition profile,
        CancellationToken cancellationToken)
    {
        var steps = ReadSteps(run);
        var desiredSnapshot = await database.ConfigurationSnapshots.AsNoTracking()
            .SingleAsync(item => item.Id == baseline.SourceSnapshotId, cancellationToken);
        var desiredPayload = DecryptAndVerify(desiredSnapshot);
        var targetIds = Deserialize<string[]>(preview.TargetIdsJson) ?? [];
        StartStep(steps, "rollout", clock.UtcNow);
        await ApplyPayloadAsync(scope.TenantId, profile, desiredPayload, targetIds, cancellationToken);
        CompleteStep(steps, "rollout", "passed", "Alle gemapte mocktargets zijn toegepast.", clock.UtcNow);
        StartStep(steps, "validation", clock.UtcNow);
        var currentPayload = await BuildCurrentPayloadAsync(
            scope.TenantId,
            baseline.ProfileCode,
            profile,
            cancellationToken);
        if (!FixedEquals(Hash(currentPayload), baseline.ContentHash))
        {
            await RestoreCompensationAsync(scope.TenantId, run, profile, targetIds, cancellationToken);
            CompleteStep(steps, "validation", "failed", "Post-validation week af; alle mocktargets zijn gecompenseerd.", clock.UtcNow);
            CompleteStep(steps, "compensation", "passed", "Voor-snapshot is teruggezet.", clock.UtcNow);
            run.Status = "failed";
            run.Stage = "compensated";
            run.FailureCode = "configuration.postValidationFailed";
            run.SafeMessage = "Post-validation faalde; mockwijzigingen zijn gecompenseerd.";
            run.CompletedAt = clock.UtcNow;
        }
        else
        {
            CompleteStep(steps, "validation", "passed", "Volledige current state matcht de approved baselinehash.", clock.UtcNow);
            var resultSnapshot = await PersistSnapshotAsync(
                scope,
                baseline.ProfileCode,
                profile,
                "mockRestore",
                clock.UtcNow.AddDays(180),
                run.CorrelationId,
                cancellationToken);
            run.ResultSnapshotId = resultSnapshot.Id;
            run.Status = "succeeded";
            run.Stage = "completed";
            run.SafeMessage = "Controlled mock restore en post-validation zijn geslaagd.";
            run.CompletedAt = clock.UtcNow;
        }
        run.StepsJson = Serialize(steps);
        run.UpdatedAt = clock.UtcNow;
        run.RowVersion++;
        run.ReportHash = RecoveryReportHash(run, preview, run.Status);
        AddAudit(
            scope,
            run.Status == "succeeded"
                ? "ConfigurationRecoverySucceeded"
                : "ConfigurationRecoveryFailed",
            "configuration.recoveryRun",
            run.Id.ToString("D"),
            run.CorrelationId,
            run.Status == "succeeded"
                ? "Controlled mock restore en validatie zijn geslaagd."
                : "Controlled mock restore faalde en is gecompenseerd.",
            new
            {
                run.Id,
                run.PreviewId,
                run.BaselineId,
                run.ResultSnapshotId,
                run.Status,
                run.Stage,
                run.FailureCode,
                run.ReportHash,
                targetCount = targetIds.Length
            });
        await database.SaveChangesAsync(cancellationToken);
    }

    private async Task<ConfigurationSnapshot> PersistSnapshotAsync(
        RequestScope scope,
        string profileCode,
        ProfileDefinition profile,
        string sourceMode,
        DateTimeOffset retainUntil,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var objects = await LoadProfileObjectsAsync(scope.TenantId, profile, true, cancellationToken);
        if (objects.Count == 0)
        {
            throw Problem(
                409,
                "configuration.inventoryEmpty",
                "Geen configuratie-inventory",
                "Vernieuw eerst de allowlisted providerinventory voor dit snapshotprofiel.");
        }
        var payload = BuildPayload(profileCode, profile, objects);
        var plaintext = Encoding.UTF8.GetBytes(payload);
        var connection = (await database.ProviderConnections.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ProviderCode == profile.ProviderCode)
            .ToListAsync(cancellationToken))
            .OrderByDescending(item => item.UpdatedAt)
            .FirstOrDefault();
        var id = Guid.NewGuid();
        var now = clock.UtcNow;
        var snapshot = new ConfigurationSnapshot
        {
            Id = id,
            TenantId = scope.TenantId,
            CapturedBy = scope.Actor.PlatformUserId,
            ProfileCode = profileCode,
            ProviderCode = profile.ProviderCode,
            SchemaVersion = SnapshotSchema,
            SourceMode = sourceMode,
            Status = "complete",
            EncryptedPayload = protector.Protect(
                SnapshotPurpose(scope.TenantId, id),
                plaintext),
            KeyId = protector.CurrentKeyId,
            ContentHash = Hash(plaintext),
            ContentSize = plaintext.LongLength,
            ItemCount = objects.Count,
            RestoreSupport = IsMockProfile ? "mockControlled" : "unavailable",
            ProviderState = connection?.Status ?? "notConfigured",
            CorrelationId = correlationId,
            CapturedAt = now,
            FreshUntil = objects.Min(item => item.FreshUntil),
            RetainUntil = retainUntil
        };
        database.ConfigurationSnapshots.Add(snapshot);
        return snapshot;
    }

    private async Task<string> BuildCurrentPayloadAsync(
        Guid tenantId,
        string profileCode,
        ProfileDefinition profile,
        CancellationToken cancellationToken)
    {
        var objects = await LoadProfileObjectsAsync(tenantId, profile, true, cancellationToken);
        return BuildPayload(profileCode, profile, objects);
    }

    private static string BuildPayload(
        string profileCode,
        ProfileDefinition profile,
        IReadOnlyList<ManagedObject> objects)
    {
        var items = new JsonArray();
        foreach (var item in objects.OrderBy(item => item.ExternalId, StringComparer.Ordinal))
        {
            JsonNode properties;
            try
            {
                using var document = JsonDocument.Parse(item.PropertiesJson);
                properties = NormalizeNode(document.RootElement);
            }
            catch (JsonException)
            {
                properties = new JsonObject();
            }
            items.Add(new JsonObject
            {
                ["externalId"] = item.ExternalId,
                ["objectType"] = item.ObjectType,
                ["displayName"] = item.DisplayName,
                ["status"] = item.Status,
                ["sourceOfAuthority"] = item.SourceOfAuthority,
                ["privileged"] = item.IsPrivileged,
                ["properties"] = properties
            });
        }
        return Canonicalize(new JsonObject
        {
            ["schemaVersion"] = SnapshotSchema,
            ["profileCode"] = profileCode,
            ["providerCode"] = profile.ProviderCode,
            ["items"] = items
        }.ToJsonString(JsonOptions));
    }

    private static JsonNode NormalizeNode(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var result = new JsonObject();
                foreach (var property in element.EnumerateObject()
                             .Where(item => !IsForbiddenProperty(item.Name))
                             .OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    result[property.Name] = NormalizeNode(property.Value);
                }
                return result;
            }
            case JsonValueKind.Array:
            {
                var normalized = element.EnumerateArray()
                    .Select(NormalizeNode)
                    .OrderBy(item => item.ToJsonString(JsonOptions), StringComparer.Ordinal)
                    .ToArray();
                var array = new JsonArray();
                foreach (var item in normalized)
                {
                    array.Add(item);
                }
                return array;
            }
            case JsonValueKind.String:
                return JsonValue.Create(element.GetString())!;
            case JsonValueKind.Number:
                return JsonNode.Parse(element.GetRawText())!;
            case JsonValueKind.True:
            case JsonValueKind.False:
                return JsonValue.Create(element.GetBoolean())!;
            default:
                return JsonNode.Parse("null")!;
        }
    }

    private static bool IsForbiddenProperty(string name) =>
        ForbiddenPropertyNames.Contains(name)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("token", StringComparison.OrdinalIgnoreCase)
        || name.Contains("password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("privatekey", StringComparison.OrdinalIgnoreCase)
        || name.Contains("content", StringComparison.OrdinalIgnoreCase)
        || name.Contains("payload", StringComparison.OrdinalIgnoreCase);

    private string DecryptAndVerify(ConfigurationSnapshot snapshot)
    {
        byte[] plaintext;
        try
        {
            plaintext = protector.Unprotect(
                SnapshotPurpose(snapshot.TenantId, snapshot.Id),
                snapshot.EncryptedPayload,
                snapshot.KeyId);
        }
        catch (CryptographicException)
        {
            throw Problem(
                409,
                "configuration.snapshotKeyUnavailable",
                "Snapshot niet ontsleutelbaar",
                "De vereiste snapshotkey is niet beschikbaar; herstel faalt dicht.");
        }
        if (!FixedEquals(Hash(plaintext), snapshot.ContentHash))
        {
            throw Problem(
                409,
                "configuration.snapshotIntegrityFailed",
                "Snapshotintegriteit ongeldig",
                "De snapshotcontent komt niet overeen met de vastgelegde hash.");
        }
        return Encoding.UTF8.GetString(plaintext);
    }

    private static IReadOnlyList<ConfigurationDriftChangeDto> CalculateDrift(
        string desiredPayload,
        string currentPayload,
        ProfileDefinition profile)
    {
        using var desiredDocument = JsonDocument.Parse(desiredPayload);
        using var currentDocument = JsonDocument.Parse(currentPayload);
        var desiredItems = ItemMap(desiredDocument.RootElement);
        var currentItems = ItemMap(currentDocument.RootElement);
        var result = new List<ConfigurationDriftChangeDto>();
        foreach (var id in desiredItems.Keys.Concat(currentItems.Keys)
                     .Distinct(StringComparer.Ordinal)
                     .Order(StringComparer.Ordinal))
        {
            if (!desiredItems.TryGetValue(id, out var desired))
            {
                result.Add(Change($"/items/{EscapePath(id)}", "added", null, Hash(currentItems[id].GetRawText()), profile));
                continue;
            }
            if (!currentItems.TryGetValue(id, out var current))
            {
                result.Add(Change($"/items/{EscapePath(id)}", "removed", Hash(desired.GetRawText()), null, profile));
                continue;
            }
            var desiredFields = Flatten(desired, $"/items/{EscapePath(id)}");
            var currentFields = Flatten(current, $"/items/{EscapePath(id)}");
            foreach (var path in desiredFields.Keys.Concat(currentFields.Keys)
                         .Distinct(StringComparer.Ordinal)
                         .Order(StringComparer.Ordinal))
            {
                desiredFields.TryGetValue(path, out var before);
                currentFields.TryGetValue(path, out var after);
                if (string.Equals(before, after, StringComparison.Ordinal))
                {
                    continue;
                }
                var changeType = before is null ? "added" : after is null ? "removed" : "changed";
                result.Add(Change(
                    path,
                    changeType,
                    before is null ? null : Hash(before),
                    after is null ? null : Hash(after),
                    profile));
                if (result.Count == 200)
                {
                    return result;
                }
            }
        }
        return result;
    }

    private static Dictionary<string, JsonElement> ItemMap(JsonElement payload) =>
        payload.GetProperty("items")
            .EnumerateArray()
            .ToDictionary(
                item => item.GetProperty("externalId").GetString()!,
                item => item.Clone(),
                StringComparer.Ordinal);

    private static Dictionary<string, string> Flatten(JsonElement element, string path)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        FlattenInto(element, path, result);
        return result;
    }

    private static void FlattenInto(
        JsonElement element,
        string path,
        IDictionary<string, string> result)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                if (property.Name == "externalId")
                {
                    continue;
                }
                FlattenInto(property.Value, $"{path}/{EscapePath(property.Name)}", result);
            }
            return;
        }
        result[path] = Canonicalize(element.GetRawText());
    }

    private static ConfigurationDriftChangeDto Change(
        string path,
        string changeType,
        string? previousHash,
        string? currentHash,
        ProfileDefinition profile) =>
        new(
            path,
            changeType,
            previousHash,
            currentHash,
            path.Contains("/properties/", StringComparison.Ordinal)
                ? "Configurationgedrag kan wijzigen; valideer provider-native impact en afhankelijkheden."
                : "Configurationobject of kernmetadata is gewijzigd.",
            profile.Risk);

    private async Task ApplyPayloadAsync(
        Guid tenantId,
        ProfileDefinition profile,
        string payload,
        IReadOnlyList<string> targetIds,
        CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(payload);
        var desired = ItemMap(document.RootElement);
        var objects = await database.ManagedObjects
            .Where(item => item.TenantId == tenantId
                && item.ProviderCode == profile.ProviderCode
                && targetIds.Contains(item.ExternalId)
                && item.DeletedAt == null)
            .ToListAsync(cancellationToken);
        if (objects.Count != targetIds.Count)
        {
            throw Problem(
                422,
                "configuration.mappingIncomplete",
                "Targetmapping onvolledig",
                "Een restoretarget bestaat niet meer in de mockproviderstate.");
        }
        foreach (var item in objects)
        {
            if (!desired.TryGetValue(item.ExternalId, out var value))
            {
                throw Problem(
                    422,
                    "configuration.restoreDeleteUnsupported",
                    "Restoretarget niet aanwezig",
                    "Controlled restore maakt of verwijdert in deze versie geen providerobjecten.");
            }
            item.DisplayName = value.GetProperty("displayName").GetString() ?? item.DisplayName;
            item.Status = value.GetProperty("status").GetString() ?? item.Status;
            item.SourceOfAuthority = value.GetProperty("sourceOfAuthority").GetString() ?? item.SourceOfAuthority;
            item.IsPrivileged = value.GetProperty("privileged").GetBoolean();
            item.PropertiesJson = Canonicalize(value.GetProperty("properties").GetRawText());
            item.ProviderVersion++;
            item.InventoryVersion++;
            item.CollectedAt = clock.UtcNow;
            item.FreshUntil = clock.UtcNow.AddMinutes(30);
        }
        await database.SaveChangesAsync(cancellationToken);
    }

    private async Task<bool> ValidateTargetsAsync(
        Guid tenantId,
        ProfileDefinition profile,
        string desiredPayload,
        IReadOnlyList<string> targetIds,
        CancellationToken cancellationToken)
    {
        using var desiredDocument = JsonDocument.Parse(desiredPayload);
        var desired = ItemMap(desiredDocument.RootElement);
        var currentObjects = await LoadProfileObjectsAsync(tenantId, profile, true, cancellationToken);
        var currentPayload = BuildPayload(
            desiredDocument.RootElement.GetProperty("profileCode").GetString()!,
            profile,
            currentObjects);
        using var currentDocument = JsonDocument.Parse(currentPayload);
        var current = ItemMap(currentDocument.RootElement);
        return targetIds.All(id =>
            desired.TryGetValue(id, out var desiredItem)
            && current.TryGetValue(id, out var currentItem)
            && FixedEquals(
                Hash(Canonicalize(desiredItem.GetRawText())),
                Hash(Canonicalize(currentItem.GetRawText()))));
    }

    private async Task RestoreCompensationAsync(
        Guid tenantId,
        ConfigurationRecoveryRun run,
        ProfileDefinition profile,
        IReadOnlyList<string> targetIds,
        CancellationToken cancellationToken)
    {
        byte[] plaintext;
        try
        {
            plaintext = protector.Unprotect(
                CompensationPurpose(tenantId, run.PreviewId),
                run.CompensationPayloadEncrypted,
                run.CompensationKeyId);
        }
        catch (CryptographicException)
        {
            throw Problem(
                409,
                "configuration.compensationKeyUnavailable",
                "Compensation niet ontsleutelbaar",
                "De voor-snapshotkey ontbreekt; recovery faalt dicht en vereist handmatige opvolging.");
        }
        await ApplyPayloadAsync(
            tenantId,
            profile,
            Encoding.UTF8.GetString(plaintext),
            targetIds,
            cancellationToken);
    }

    private async Task ValidateFrozenCurrentAsync(
        RequestScope scope,
        ConfigurationRecoveryPreview preview,
        ProfileDefinition profile,
        CancellationToken cancellationToken)
    {
        var current = await database.ConfigurationSnapshots.AsNoTracking()
            .SingleAsync(
                item => item.Id == preview.CurrentSnapshotId && item.TenantId == scope.TenantId,
                cancellationToken);
        var payload = await BuildCurrentPayloadAsync(
            scope.TenantId,
            current.ProfileCode,
            profile,
            cancellationToken);
        if (!FixedEquals(Hash(payload), current.ContentHash))
        {
            throw Problem(
                409,
                "configuration.previewStale",
                "Restorepreview is stale",
                "De providerstate wijzigde na preview; capture, drift en preview moeten opnieuw.");
        }
        var expectedVersions = Deserialize<Dictionary<string, long>>(preview.ProviderVersionsJson)
            ?? new Dictionary<string, long>();
        var actualVersions = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ProviderCode == profile.ProviderCode
                && expectedVersions.Keys.Contains(item.ExternalId)
                && item.DeletedAt == null)
            .ToDictionaryAsync(item => item.ExternalId, item => item.ProviderVersion, StringComparer.Ordinal, cancellationToken);
        if (actualVersions.Count != expectedVersions.Count
            || expectedVersions.Any(item => !actualVersions.TryGetValue(item.Key, out var version) || version != item.Value))
        {
            throw Problem(
                409,
                "configuration.previewStale",
                "Restorepreview is stale",
                "Een targetversie wijzigde na preview; voer een verse analyse uit.");
        }
    }

    private async Task ApplyMockDriftAsync(
        RequestScope scope,
        string profileCode,
        ProfileDefinition profile,
        CancellationToken cancellationToken)
    {
        var target = await database.ManagedObjects
            .Where(item => item.TenantId == scope.TenantId
                && item.ProviderCode == profile.ProviderCode
                && profile.ObjectTypes.Contains(item.ObjectType)
                && item.DeletedAt == null)
            .OrderBy(item => item.ExternalId)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw Problem(
                409,
                "configuration.inventoryEmpty",
                "Geen configuratie-inventory",
                "Vernieuw eerst de allowlisted providerinventory.");
        var properties = Deserialize<Dictionary<string, JsonElement>>(target.PropertiesJson)
            ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var mutable = properties.ToDictionary(item => item.Key, item => (object?)item.Value.Clone(), StringComparer.Ordinal);
        switch (profileCode)
        {
            case "identity-access":
                mutable["state"] = "disabled";
                break;
            case "exchange-mailflow":
                mutable["mode"] = "Audit";
                break;
            case "device-configuration":
                mutable["version"] = ReadInt(properties.GetValueOrDefault("version")) + 1;
                mutable["description"] = "Fictieve ongeautoriseerde configuratiedrift.";
                break;
            case "azure-policy":
                mutable["enforcementMode"] = "DoNotEnforce";
                break;
        }
        target.PropertiesJson = Serialize(mutable);
        target.ProviderVersion++;
        target.InventoryVersion++;
        target.CollectedAt = clock.UtcNow;
        target.FreshUntil = clock.UtcNow.AddMinutes(30);
        await database.SaveChangesAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<ManagedObject>> LoadProfileObjectsAsync(
        Guid tenantId,
        ProfileDefinition profile,
        bool tracking,
        CancellationToken cancellationToken)
    {
        IQueryable<ManagedObject> query = database.ManagedObjects;
        if (!tracking)
        {
            query = query.AsNoTracking();
        }
        return await query
            .Where(item => item.TenantId == tenantId
                && item.ProviderCode == profile.ProviderCode
                && profile.ObjectTypes.Contains(item.ObjectType)
                && item.DeletedAt == null)
            .OrderBy(item => item.ExternalId)
            .ToListAsync(cancellationToken);
    }

    private async Task<ConfigurationRecoveryRun> LoadRecoveryRunAsync(
        Guid tenantId,
        Guid id,
        CancellationToken cancellationToken) =>
        await database.ConfigurationRecoveryRuns
            .SingleOrDefaultAsync(
                item => item.Id == id && item.TenantId == tenantId,
                cancellationToken)
        ?? throw Problem(
            404,
            "configuration.recoveryRunNotFound",
            "Recoveryrun niet gevonden",
            "De recoveryrun bestaat niet binnen de actieve tenant.");

    private static void ValidateRunVersion(ConfigurationRecoveryRun run, long rowVersion)
    {
        if (run.RowVersion != rowVersion)
        {
            throw Problem(
                409,
                "configuration.recoveryRunStale",
                "Recoveryrun gewijzigd",
                "Vernieuw de recoveryrun voordat je de transitie uitvoert.");
        }
    }

    private void ValidatePreview(
        RequestScope scope,
        ConfigurationRecoveryPreview preview,
        string fingerprint,
        string confirmation)
    {
        if (preview.ActorId != scope.Actor.PlatformUserId
            || preview.Status != "active"
            || preview.ExpiresAt <= clock.UtcNow)
        {
            throw Problem(
                409,
                "configuration.previewExpired",
                "Restorepreview niet uitvoerbaar",
                "De preview is verlopen, verbruikt of hoort bij een andere actor.");
        }
        if (!FixedEquals(preview.Fingerprint, fingerprint)
            || !FixedEquals(preview.ConfirmationText, confirmation))
        {
            throw Problem(
                409,
                "configuration.confirmationMismatch",
                "Bevestiging ongeldig",
                "Fingerprint en exact getypte bevestiging moeten overeenkomen met de frozen preview.");
        }
    }

    private async Task<RequestScope> RequireReadScopeAsync(CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        if (!actor.Roles.Any(role => role is
                McopConstants.CloudAdministratorRole
                or McopConstants.PlatformAdministratorRole
                or McopConstants.SecurityAdministratorRole
                or McopConstants.AuditorRole))
        {
            throw Problem(
                403,
                "authorization.roleMissing",
                "Onvoldoende platformrol",
                "Configuration & Recovery vereist een expliciete platformrol.");
        }
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "configuration", "read");
        return new RequestScope(actor, session);
    }

    private async Task<RequestScope> RequireOperatorScopeAsync(
        string action,
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        if (!scope.Actor.Roles.Any(role => role is
                McopConstants.CloudAdministratorRole
                or McopConstants.PlatformAdministratorRole
                or McopConstants.SecurityAdministratorRole))
        {
            throw Problem(
                403,
                "authorization.readOnlyRole",
                "Alleen-lezen platformrol",
                "Auditor mag configuration- en recoverymetadata lezen maar niet wijzigen.");
        }
        TenantGrantAuthorization.Require(scope.Session, "configuration", action);
        return scope;
    }

    private async Task<RequestScope> RequireChangeAdministratorScopeAsync(
        string capabilityCode,
        string action,
        CancellationToken cancellationToken,
        bool allowPlanning = false)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        if (!scope.Actor.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "authorization.cloudAdministratorRequired",
                "Cloud Administrator vereist",
                "Baselinegoedkeuring, controlled restore en recoveryplaybooks vereisen Cloud Administrator.");
        }
        TenantGrantAuthorization.Require(scope.Session, "configuration", action);
        if (scope.Tenant.Mode != "change" && !(allowPlanning && scope.Tenant.Mode == "planning"))
        {
            throw Problem(
                409,
                "mode.changeRequired",
                "Change mode vereist",
                allowPlanning
                    ? "Gebruik planning- of change mode voor een restorepreview."
                    : "Gebruik change mode voor deze configuration- of recoverytransitie.");
        }
        await RequireCapabilityAsync(
            scope,
            capabilityCode,
            allowReadOnly: allowPlanning,
            cancellationToken);
        return scope;
    }

    private async Task RequireCapabilityAsync(
        RequestScope scope,
        string code,
        bool allowReadOnly,
        CancellationToken cancellationToken)
    {
        var capability = await database.Capabilities.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == scope.TenantId
                    && item.ActorId == scope.Actor.PlatformUserId
                    && item.Code == code,
                cancellationToken);
        if (capability is null
            || (capability.Availability != "available"
                && (!allowReadOnly || capability.Availability != "readOnly")))
        {
            throw Problem(
                403,
                capability?.ReasonCode ?? "capability.unavailable",
                "Capability niet beschikbaar",
                capability?.Explanation
                    ?? $"Capability {code} is niet geëvalueerd voor deze actor en tenant.");
        }
    }

    private static (string Code, ProfileDefinition Definition) RequireProfile(string? code)
    {
        var normalized = code?.Trim().ToLowerInvariant() ?? string.Empty;
        return Profiles.TryGetValue(normalized, out var profile)
            ? (normalized, profile)
            : throw Problem(
                400,
                "configuration.profileUnknown",
                "Snapshotprofiel onbekend",
                "Kies een expliciet allowlisted configurationprofiel.");
    }

    private static bool AllowsProfile(
        RequestScope scope,
        ProfileDefinition profile,
        string action) =>
        profile.ObjectTypes.All(objectType =>
            TenantGrantAuthorization.AllowsObject(scope.Session, objectType, action));

    private static void RequireProfileScope(
        RequestScope scope,
        ProfileDefinition profile,
        string action)
    {
        foreach (var objectType in profile.ObjectTypes)
        {
            TenantGrantAuthorization.RequireObject(scope.Session, objectType, action);
        }
    }

    private static ConfigurationBaselineManifestDto CreateManifest(
        string profileCode,
        ProfileDefinition profile,
        string name,
        int version,
        string contentHash,
        string source,
        DateTimeOffset generatedAt) =>
        new(
            ManifestSchema,
            profileCode,
            name,
            version,
            SnapshotSchema,
            contentHash,
            profile.ObjectTypes.Select(item => $"objectType:{item}").ToArray(),
            [profile.ReadCapabilityCode],
            source,
            generatedAt);

    private static ConfigurationBaselineManifestDto ValidateManifest(
        ConfigurationBaselineManifestDto manifest)
    {
        if (manifest.SchemaVersion != ManifestSchema
            || manifest.SnapshotSchemaVersion != SnapshotSchema
            || !Profiles.TryGetValue(manifest.ProfileCode, out var profile)
            || !IsHash(manifest.ContentHash)
            || manifest.Selectors.Count is < 1 or > 20
            || manifest.RequiredCapabilities.Count is < 1 or > 20
            || !manifest.Selectors.SequenceEqual(
                profile.ObjectTypes.Select(item => $"objectType:{item}"),
                StringComparer.Ordinal)
            || !manifest.RequiredCapabilities.SequenceEqual(
                [profile.ReadCapabilityCode],
                StringComparer.Ordinal)
            || manifest.Source.Length > 100)
        {
            throw Problem(
                422,
                "configuration.manifestValidationFailed",
                "Policy-as-code-manifest ongeldig",
                "Schema, profiel, selectors, capability of contenthash komt niet overeen met het allowlisted contract.");
        }
        _ = RequiredText(manifest.BaselineName, 3, 200, "baselineName");
        return manifest;
    }

    private static void ValidateReviewAt(DateTimeOffset value)
    {
        var now = DateTimeOffset.UtcNow;
        if (value < now.AddDays(1) || value > now.AddYears(2))
        {
            throw Problem(
                400,
                "configuration.reviewAtInvalid",
                "Reviewdatum ongeldig",
                "Kies een reviewdatum tussen één dag en twee jaar.");
        }
    }

    private static IReadOnlyList<ConfigurationRecoveryStepDto> CreateRecoverySteps() =>
    [
        new("preflight", "Preflight en frozen-statevalidatie", "pending", null, null, null, null, null),
        new("canary", "Canary toepassen en valideren", "pending", null, null, null, null, null),
        new("rollout", "Resterende targets toepassen", "pending", null, null, null, null, null),
        new("validation", "Volledige post-validation", "pending", null, null, null, null, null),
        new("compensation", "Compensation indien nodig", "pending", null, null, null, null, null)
    ];

    private static List<ConfigurationRecoveryStepDto> ReadSteps(ConfigurationRecoveryRun run) =>
        Deserialize<List<ConfigurationRecoveryStepDto>>(run.StepsJson) ?? [];

    private static void StartStep(
        IList<ConfigurationRecoveryStepDto> steps,
        string code,
        DateTimeOffset now)
    {
        var index = steps.ToList().FindIndex(item => item.Code == code);
        if (index >= 0)
        {
            steps[index] = steps[index] with { Status = "running", StartedAt = now };
        }
    }

    private static void CompleteStep(
        IList<ConfigurationRecoveryStepDto> steps,
        string code,
        string result,
        string note,
        DateTimeOffset now)
    {
        var index = steps.ToList().FindIndex(item => item.Code == code);
        if (index >= 0)
        {
            steps[index] = steps[index] with
            {
                Status = result == "passed" ? "succeeded" : "failed",
                Result = result,
                Note = note,
                StartedAt = steps[index].StartedAt ?? now,
                CompletedAt = now
            };
        }
    }

    private static string RecoveryObjectiveResult(RecoveryPlaybookRun run)
    {
        if (!run.ActualRecoveryMinutes.HasValue)
        {
            return "passedDurationNotRecorded";
        }
        return run.ActualRecoveryMinutes.Value <= run.RtoMinutes
            ? "passedWithinRto"
            : "passedRtoExceeded";
    }

    private static string? ValidateEvidenceReference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var normalized = RequiredText(value, 5, 500, "evidenceReference");
        if (!(normalized.StartsWith("audit:", StringComparison.Ordinal)
              || normalized.StartsWith("evidence:", StringComparison.Ordinal)
              || normalized.StartsWith("run:", StringComparison.Ordinal)
              || normalized.StartsWith("external:", StringComparison.Ordinal))
            || normalized.Contains("://", StringComparison.Ordinal))
        {
            throw Problem(
                400,
                "recovery.evidenceReferenceInvalid",
                "Evidenceverwijzing ongeldig",
                "Gebruik een audit:, evidence:, run: of external:-referentie zonder URL of inhoud.");
        }
        return normalized;
    }

    private static string RecoveryReportHash(
        ConfigurationRecoveryRun run,
        ConfigurationRecoveryPreview preview,
        string result) =>
        Hash(string.Join(
            '\n',
            "mcop.configurationRecoveryReport.v1",
            run.Id.ToString("D"),
            run.PreviewId.ToString("D"),
            run.BaselineId.ToString("D"),
            preview.DiffHash,
            run.Attempt.ToString(),
            result,
            Hash(run.StepsJson)));

    private static string PlaybookReportHash(
        RecoveryPlaybookRun run,
        IReadOnlyList<ConfigurationRecoveryStepDto> steps) =>
        Hash(string.Join(
            '\n',
            "mcop.recoveryPlaybookReport.v1",
            run.Id.ToString("D"),
            run.PlaybookCode,
            run.PlaybookVersion.ToString(),
            run.RtoMinutes.ToString(),
            run.RpoMinutes.ToString(),
            run.ActualRecoveryMinutes?.ToString() ?? string.Empty,
            run.Status,
            run.Result ?? string.Empty,
            Hash(Serialize(steps))));

    private void AddAudit(
        RequestScope scope,
        string eventType,
        string targetType,
        string targetId,
        string correlationId,
        string summary,
        object payloadValue,
        string classification = "internal")
    {
        var payload = Serialize(payloadValue);
        database.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            ActorId = scope.Actor.PlatformUserId,
            OccurredAt = clock.UtcNow,
            EventType = eventType,
            TargetType = targetType,
            TargetId = targetId,
            CorrelationId = correlationId,
            Classification = classification,
            Summary = summary,
            PayloadJson = payload,
            PayloadHash = Hash(payload)
        });
    }

    private static ConfigurationSnapshotMetadataDto MapSnapshot(ConfigurationSnapshot item) =>
        new(
            item.Id,
            item.ProfileCode,
            item.ProviderCode,
            item.SchemaVersion,
            item.SourceMode,
            item.Status,
            item.ContentHash,
            item.ContentSize,
            item.ItemCount,
            item.RestoreSupport,
            item.ProviderState,
            item.CapturedBy,
            item.CapturedAt,
            item.FreshUntil,
            item.RetainUntil,
            item.CorrelationId);

    private static ConfigurationBaselineDto MapBaseline(ConfigurationBaseline item) =>
        new(
            item.Id,
            item.SourceSnapshotId,
            item.Name,
            item.ProfileCode,
            item.Version,
            item.Status,
            item.ManifestHash,
            item.ContentHash,
            item.CreatedBy,
            item.ApprovedBy,
            item.RowVersion,
            item.CreatedAt,
            item.UpdatedAt,
            item.ApprovedAt,
            item.ReviewAt,
            item.CorrelationId);

    private static ConfigurationDriftDto MapDrift(ConfigurationDrift item) =>
        new(
            item.Id,
            item.BaselineId,
            item.CurrentSnapshotId,
            item.Status,
            item.Classification,
            item.Risk,
            item.RestoreSupport,
            Deserialize<IReadOnlyList<ConfigurationDriftChangeDto>>(item.ChangesJson) ?? [],
            item.DiffHash,
            item.EvaluatedBy,
            item.EvaluatedAt,
            item.CorrelationId);

    private static ConfigurationRecoveryPreviewDto MapPreview(ConfigurationRecoveryPreview item) =>
        new(
            item.Id,
            item.BaselineId,
            item.CurrentSnapshotId,
            item.DriftId,
            Deserialize<string[]>(item.TargetIdsJson) ?? [],
            Deserialize<string[]>(item.CanaryIdsJson) ?? [],
            item.DiffHash,
            item.Fingerprint,
            item.ConfirmationText,
            item.Status,
            item.CanaryPercent,
            item.CreatedAt,
            item.ExpiresAt,
            item.CorrelationId);

    private static ConfigurationRecoveryRunDto MapRecoveryRun(ConfigurationRecoveryRun item) =>
        new(
            item.Id,
            item.PreviewId,
            item.BaselineId,
            item.ResultSnapshotId,
            item.Status,
            item.Stage,
            item.Scenario,
            Deserialize<IReadOnlyList<ConfigurationRecoveryStepDto>>(item.StepsJson) ?? [],
            item.ReportHash,
            item.FailureCode,
            item.SafeMessage,
            item.Attempt,
            item.RetryOfRunId,
            item.RowVersion,
            item.CreatedAt,
            item.UpdatedAt,
            item.CancellationRequestedAt,
            item.CompletedAt,
            item.CorrelationId);

    private static RecoveryPlaybookDefinitionDto MapPlaybook(
        string code,
        PlaybookDefinition item) =>
        new(
            code,
            McopConstants.ConfigurationRecoveryVersion,
            item.DisplayName,
            item.Risk,
            item.Purpose,
            item.Steps.Select(step => step.Code).ToArray(),
            false);

    private static RecoveryPlaybookRunDto MapPlaybookRun(RecoveryPlaybookRun item) =>
        new(
            item.Id,
            item.PlaybookCode,
            item.PlaybookVersion,
            item.Status,
            Deserialize<IReadOnlyList<ConfigurationRecoveryStepDto>>(item.StepsJson) ?? [],
            item.RtoMinutes,
            item.RpoMinutes,
            item.ActualRecoveryMinutes,
            item.Result,
            item.ReportHash,
            item.RowVersion,
            item.CreatedAt,
            item.UpdatedAt,
            item.CancellationRequestedAt,
            item.CompletedAt,
            item.CorrelationId);

    private static FreshnessDto ProfileFreshness(
        IReadOnlyList<ManagedObject> items,
        DateTimeOffset now,
        string providerCode) =>
        items.Count == 0
            ? new FreshnessDto("unknown", null, null, providerCode)
            : new FreshnessDto(
                items.All(item => item.FreshUntil > now) ? "recent" : "stale",
                items.Max(item => item.CollectedAt),
                items.Min(item => item.FreshUntil),
                providerCode);

    private static string FirstBlockingAvailability(params CapabilityEvidence?[] capabilities)
    {
        var values = capabilities.Where(item => item is not null).Select(item => item!).ToArray();
        if (values.Length != capabilities.Length)
        {
            return "unavailable";
        }
        if (values.Any(item => item.Availability == "unavailable"))
        {
            return "unavailable";
        }
        return values.Any(item => item.Availability == "readOnly") ? "readOnly" : "available";
    }

    private static string? FirstBlockingReason(params CapabilityEvidence?[] capabilities) =>
        capabilities.FirstOrDefault(item => item is null || item.Availability != "available")?.ReasonCode
        ?? (capabilities.Any(item => item is null) ? "capabilityNotEvaluated" : null);

    private static string? FirstBlockingExplanation(params CapabilityEvidence?[] capabilities) =>
        capabilities.FirstOrDefault(item => item is not null && item.Availability != "available")?.Explanation
        ?? (capabilities.Any(item => item is null)
            ? "Een vereiste capability is nog niet voor deze actor en tenant geëvalueerd."
            : null);

    private static string ChangeTargetId(ConfigurationDriftChangeDto change)
    {
        var prefix = "/items/";
        if (!change.Path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return string.Empty;
        }
        var remainder = change.Path[prefix.Length..];
        var slash = remainder.IndexOf('/');
        return UnescapePath(slash < 0 ? remainder : remainder[..slash]);
    }

    private static string EscapePath(string value) =>
        value.Replace("~", "~0", StringComparison.Ordinal)
            .Replace("/", "~1", StringComparison.Ordinal);

    private static string UnescapePath(string value) =>
        value.Replace("~1", "/", StringComparison.Ordinal)
            .Replace("~0", "~", StringComparison.Ordinal);

    private static int ReadInt(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : 0;

    private static string RequiredText(
        string? value,
        int minLength,
        int maxLength,
        string field)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length < minLength || normalized.Length > maxLength)
        {
            throw Problem(
                400,
                $"validation.{field}",
                "Invoer ongeldig",
                $"{field} moet tussen {minLength} en {maxLength} tekens bevatten.");
        }
        return normalized;
    }

    private static string NormalizeEnum(string? value, string[] allowed, string field)
    {
        var normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!allowed.Select(item => item.ToLowerInvariant()).Contains(normalized, StringComparer.Ordinal))
        {
            throw Problem(
                400,
                $"validation.{field}",
                "Invoer ongeldig",
                $"{field} bevat geen geregistreerde waarde.");
        }
        return normalized;
    }

    private static string SnapshotPurpose(Guid tenantId, Guid snapshotId) =>
        $"configuration-snapshot:{tenantId:D}:{snapshotId:D}";

    private static string CompensationPurpose(Guid tenantId, Guid previewId) =>
        $"configuration-compensation:{tenantId:D}:{previewId:D}";

    private static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, JsonOptions);

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string Canonicalize(string json)
    {
        using var document = JsonDocument.Parse(json);
        return CanonicalizeNode(document.RootElement).ToJsonString(JsonOptions);
    }

    private static JsonNode CanonicalizeNode(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var result = new JsonObject();
                foreach (var property in element.EnumerateObject()
                             .OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    result[property.Name] = CanonicalizeNode(property.Value);
                }
                return result;
            }
            case JsonValueKind.Array:
            {
                var normalized = element.EnumerateArray()
                    .Select(CanonicalizeNode)
                    .OrderBy(item => item.ToJsonString(JsonOptions), StringComparer.Ordinal)
                    .ToArray();
                var array = new JsonArray();
                foreach (var item in normalized)
                {
                    array.Add(item);
                }
                return array;
            }
            case JsonValueKind.String:
                return JsonValue.Create(element.GetString())!;
            case JsonValueKind.Number:
                return JsonNode.Parse(element.GetRawText())!;
            case JsonValueKind.True:
            case JsonValueKind.False:
                return JsonValue.Create(element.GetBoolean())!;
            default:
                return JsonNode.Parse("null")!;
        }
    }

    private static bool FixedEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length
            && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static bool IsHash(string value) =>
        value.Length == 64 && value.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));

    private static string Hash(ReadOnlySpan<byte> value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private static McopProblemException LiveRestoreUnavailable() =>
        Problem(
            409,
            "configuration.liveRestoreUnavailable",
            "Live restore niet beschikbaar",
            "Er is geen provider-specifieke typed live restore-operation geregistreerd; mockmode blijft volledig beschikbaar.");

    private static McopProblemException Problem(
        int status,
        string code,
        string title,
        string detail) =>
        new(status, code, title, detail);

    private sealed record ProfileDefinition(
        string DisplayName,
        string ProviderCode,
        string ReadCapabilityCode,
        IReadOnlyList<string> ObjectTypes,
        string Risk);

    private sealed record PlaybookDefinition(
        string DisplayName,
        string Risk,
        string Purpose,
        IReadOnlyList<PlaybookStepDefinition> Steps);

    private sealed record PlaybookStepDefinition(string Code, string DisplayName);

    private sealed record RequestScope(ActorContext Actor, SessionData Session)
    {
        public Tenant Tenant => Session.Tenant;
        public Guid TenantId => Session.Tenant.Id;
    }
}
