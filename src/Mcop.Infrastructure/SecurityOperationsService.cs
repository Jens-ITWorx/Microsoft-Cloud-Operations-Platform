using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public sealed class SecurityOperationsService(
    McopDbContext database,
    IActorContextAccessor actorAccessor,
    IMcopStore coreStore,
    IClock clock,
    ISecretProtector protector,
    M3IdentityService identityService)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, SectionDefinition> Sections =
        new Dictionary<string, SectionDefinition>(StringComparer.Ordinal)
        {
            ["m365Health"] = new(
                "Microsoft 365 service health",
                McopConstants.GraphProviderCode,
                McopConstants.M365ServiceHealthReadCapability,
                McopConstants.M365ServiceHealthInventoryScope,
                ["service.m365Health"],
                "Service- en issue-state zonder vendorposts, HTML of berichtinhoud."),
            ["azureHealth"] = new(
                "Azure service health",
                McopConstants.AzureProviderCode,
                McopConstants.AzureServiceHealthReadCapability,
                McopConstants.AzureServiceHealthInventoryScope,
                ["service.azureHealth"],
                "Resource Health-eventmetadata zonder gevoelige eventdetails."),
            ["defenderIncidents"] = new(
                "Defender XDR incidents",
                McopConstants.GraphProviderCode,
                McopConstants.DefenderIncidentsReadCapability,
                McopConstants.DefenderIncidentsInventoryScope,
                ["security.defenderIncident"],
                "Incidentmetadata en tellingen; alerts, comments en evidencecontent worden niet gekopieerd."),
            ["defenderAlerts"] = new(
                "Defender XDR alerts",
                McopConstants.GraphProviderCode,
                McopConstants.DefenderAlertsReadCapability,
                McopConstants.DefenderAlertsInventoryScope,
                ["security.defenderAlert"],
                "Allowlisted alertmetadata zonder entities, raw evidence of investigationcontent."),
            ["purviewCases"] = new(
                "Purview eDiscovery cases",
                McopConstants.GraphProviderCode,
                McopConstants.PurviewCasesReadCapability,
                McopConstants.PurviewCasesInventoryScope,
                ["security.purviewCase"],
                "Casemetadata zonder custodians, zoekopdrachten, exports of inhoud."),
            ["purviewRetention"] = new(
                "Purview retention labels",
                McopConstants.GraphProviderCode,
                McopConstants.PurviewRetentionReadCapability,
                McopConstants.PurviewRetentionInventoryScope,
                ["security.purviewRetentionLabel"],
                "Retentionlabelmetadata; recordscontent en exports blijven uitgesloten."),
            ["sentinelIncidents"] = new(
                "Microsoft Sentinel incidents",
                McopConstants.AzureProviderCode,
                McopConstants.SentinelIncidentsReadCapability,
                McopConstants.SentinelIncidentsInventoryScope,
                ["security.sentinelIncident"],
                "Incidentmetadata zonder comments, entities, queries of Log Analytics-content.")
        };

    private static readonly IReadOnlySet<string> IncidentSourceTypes =
        new HashSet<string>(
            [
                "manual",
                "defender",
                "sentinel",
                "m365-service-health",
                "azure-service-health"
            ],
            StringComparer.Ordinal);

    public async Task<SecurityOperationsSnapshotDto> GetSnapshotAsync(
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        await RequireCapabilityAsync(
            scope,
            McopConstants.SecurityIncidentReadCapability,
            allowReadOnly: true,
            cancellationToken);
        await RequireCapabilityAsync(
            scope,
            McopConstants.SecurityEvidenceReadCapability,
            allowReadOnly: true,
            cancellationToken);

        var authorizedSections = Sections
            .Where(entry => entry.Value.ObjectTypes.All(objectType =>
                TenantGrantAuthorization.AllowsObject(scope.Session, objectType)))
            .ToArray();
        var providerCodes = authorizedSections.Select(item => item.Value.ProviderCode)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var objectTypes = authorizedSections.SelectMany(item => item.Value.ObjectTypes)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var inventoryScopes = authorizedSections.Select(item => item.Value.InventoryScope)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        // Inventory workers publish object pages before terminalizing the run. Read run state first so
        // a terminal status can never be paired with object state from before that final publication.
        var runs = (await PortableQuery.LatestAsync(
                database.Database,
                database.InventorySyncRuns.AsNoTracking()
                    .Where(item => item.TenantId == scope.TenantId
                        && providerCodes.Contains(item.ProviderCode)
                        && inventoryScopes.Contains(item.Scope)),
                item => item.StartedAt,
                200,
                cancellationToken))
            .ToArray();
        var objects = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && providerCodes.Contains(item.ProviderCode)
                && objectTypes.Contains(item.ObjectType)
                && item.DeletedAt == null)
            .OrderBy(item => item.ObjectType)
            .ThenBy(item => item.DisplayName)
            .ToListAsync(cancellationToken);
        var capabilityRows = await database.Capabilities.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ActorId == scope.Actor.PlatformUserId)
            .ToListAsync(cancellationToken);
        var capabilities = capabilityRows.ToDictionary(item => item.Code, StringComparer.Ordinal);
        var connectionRows = await database.ProviderConnections.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && providerCodes.Contains(item.ProviderCode))
            .ToListAsync(cancellationToken);
        var connections = connectionRows
            .GroupBy(item => item.ProviderCode, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(item => item.UpdatedAt).First(),
                StringComparer.Ordinal);
        var incidentRows = await PortableQuery.LatestAsync(
            database.Database,
            database.SecurityIncidents.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId),
            item => item.UpdatedAt,
            100,
            cancellationToken);
        var evidenceRows = await PortableQuery.LatestAsync(
            database.Database,
            database.SecurityEvidenceArtifacts.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId),
            item => item.CapturedAt,
            200,
            cancellationToken);
        var evidenceIds = evidenceRows.Select(item => item.Id).ToArray();
        var chainRows = await database.SecurityEvidenceChainEvents.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && evidenceIds.Contains(item.ArtifactId))
            .OrderByDescending(item => item.Sequence)
            .ToListAsync(cancellationToken);
        var chains = chainRows
            .GroupBy(item => item.ArtifactId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(item => item.Sequence).ToArray());
        var containmentRows = await PortableQuery.LatestAsync(
            database.Database,
            database.SecurityContainmentRuns.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId),
            item => item.CreatedAt,
            100,
            cancellationToken);
        var actionRunIds = containmentRows
            .SelectMany(item => new[] { item.RevokeActionRunId, item.DisableActionRunId })
            .Where(item => item.HasValue)
            .Select(item => item!.Value)
            .Distinct()
            .ToArray();
        var actionRuns = await database.ActionRuns.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId && actionRunIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        if (evidenceRows.Count > 0)
        {
            AddAudit(
                scope,
                "SecurityEvidenceMetadataAccessed",
                "security.evidenceCollection",
                scope.TenantId.ToString("D"),
                correlationId,
                "Restricted evidence-metadata en integrityhashes zijn gelezen; artifactinhoud bleef gesloten.",
                new
                {
                    evidenceCount = evidenceRows.Count,
                    incidentCount = evidenceRows.Select(item => item.IncidentId).Distinct().Count()
                });
            await database.SaveChangesAsync(cancellationToken);
        }

        var now = clock.UtcNow;
        var providers = providerCodes.Select(providerCode =>
        {
            connections.TryGetValue(providerCode, out var connection);
            return new CollaborationProviderDto(
                providerCode,
                ProviderDisplayName(providerCode),
                connection?.Status ?? "notConfigured",
                connection?.LastHealthAt,
                ProviderDiagnostics(connection?.HealthJson));
        }).ToArray();
        var sections = authorizedSections.Select(entry =>
        {
            var definition = entry.Value;
            var sectionObjects = objects
                .Where(item => item.ProviderCode == definition.ProviderCode
                    && definition.ObjectTypes.Contains(item.ObjectType, StringComparer.Ordinal))
                .ToArray();
            var sectionRuns = runs
                .Where(item => item.ProviderCode == definition.ProviderCode
                    && item.Scope == definition.InventoryScope)
                .Take(12)
                .ToArray();
            capabilities.TryGetValue(definition.CapabilityCode, out var capability);
            connections.TryGetValue(definition.ProviderCode, out var connection);
            return new CollaborationSectionDto(
                entry.Key,
                definition.DisplayName,
                definition.ProviderCode,
                definition.CapabilityCode,
                capability?.Availability ?? (connection is null ? "unavailable" : "readOnly"),
                capability?.ReasonCode ?? "capabilityNotEvaluated",
                capability?.Explanation
                    ?? $"{ProviderDisplayName(definition.ProviderCode)} capability evidence is nog niet vernieuwd.",
                Deserialize<string[]>(capability?.RequiredConditionsJson) ?? [],
                definition.CoverageNote,
                sectionObjects.Length,
                sectionObjects.Length > 100,
                sectionObjects.Take(100).Select(MapItem).ToArray(),
                sectionRuns.Select(MapRun).ToArray(),
                SectionFreshness(sectionObjects, sectionRuns, now, definition.ProviderCode));
        }).ToArray();

        return new SecurityOperationsSnapshotDto(
            providers,
            sections,
            incidentRows.Select(MapIncident).ToArray(),
            evidenceRows.Select(item =>
            {
                var chain = chains.GetValueOrDefault(item.Id) ?? [];
                return MapEvidence(
                    item,
                    chain.LastOrDefault()?.EventHash ?? new string('0', 64),
                    VerifyEvidenceChain(item, chain) ? "verified" : "failed");
            }).ToArray(),
            containmentRows.Select(item => MapContainmentRun(item, actionRuns)).ToArray(),
            now);
    }

    public async Task<CollaborationSyncBatchDto> StartSyncAsync(
        SecurityOperationsSyncRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireWriteScopeAsync("execute", cancellationToken);
        var selected = request.Sections is null || request.Sections.Count == 0
            ? Sections.Keys.ToArray()
            : request.Sections.Select(item => item.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        var invalid = selected.FirstOrDefault(item => !Sections.ContainsKey(item));
        if (invalid is not null)
        {
            throw Problem(
                400,
                "securityOperations.sectionInvalid",
                "Onbekende Security Operations-sectie",
                $"Sectie {invalid} is niet allowlisted.");
        }

        foreach (var section in selected)
        {
            foreach (var objectType in Sections[section].ObjectTypes)
            {
                TenantGrantAuthorization.RequireObject(scope.Session, objectType, "execute");
            }
        }

        var collections = selected.Select(section => Sections[section])
            .Select(item => new CollectionDefinition(item.ProviderCode, item.InventoryScope))
            .Distinct()
            .ToArray();
        var providerCodes = collections.Select(item => item.ProviderCode).Distinct().ToArray();
        var connectionRows = await database.ProviderConnections.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && providerCodes.Contains(item.ProviderCode))
            .ToListAsync(cancellationToken);
        var connections = connectionRows
            .GroupBy(item => item.ProviderCode, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(item => item.UpdatedAt).First(),
                StringComparer.Ordinal);
        var references = new List<OperationReferenceDto>();
        var skipped = new List<string>();
        var blocked = new List<CollaborationBlockedScopeDto>();
        var now = clock.UtcNow;
        foreach (var collection in collections)
        {
            if (!connections.TryGetValue(collection.ProviderCode, out var connection))
            {
                blocked.Add(new CollaborationBlockedScopeDto(
                    collection.ProviderCode,
                    collection.InventoryScope,
                    "providerNotConfigured",
                    $"{ProviderDisplayName(collection.ProviderCode)} is niet geconfigureerd."));
                continue;
            }

            if (connection.Status is "notConfigured" or "disabled" or "reauthenticationRequired")
            {
                blocked.Add(new CollaborationBlockedScopeDto(
                    collection.ProviderCode,
                    collection.InventoryScope,
                    "providerNotReady",
                    $"Reconnect of herstel {ProviderDisplayName(collection.ProviderCode)} voor deze collectie."));
                continue;
            }

            var active = await database.InventorySyncRuns.AsNoTracking()
                .FirstOrDefaultAsync(item => item.TenantId == scope.TenantId
                    && item.ProviderCode == collection.ProviderCode
                    && item.Scope == collection.InventoryScope
                    && (item.Status == "queued"
                        || item.Status == "running"
                        || item.Status == "cancelRequested"),
                    cancellationToken);
            if (active is not null)
            {
                skipped.Add($"{collection.ProviderCode}:{collection.InventoryScope}");
                references.Add(new OperationReferenceDto(
                    active.Id,
                    $"/api/v1/sync-runs/{active.Id:D}",
                    active.CorrelationId));
                continue;
            }

            var run = new InventorySyncRun
            {
                Id = Guid.NewGuid(),
                TenantId = scope.TenantId,
                ProviderCode = collection.ProviderCode,
                Scope = collection.InventoryScope,
                Mode = "full",
                Status = "queued",
                RequestedBy = scope.Actor.PlatformUserId,
                StartedAt = now,
                CountsJson = "{}",
                ErrorsJson = "[]",
                CorrelationId = correlationId,
                Attempt = 0
            };
            database.InventorySyncRuns.Add(run);
            AddAudit(
                scope,
                "SecurityOperationsInventoryStarted",
                "inventory.syncRun",
                run.Id.ToString("D"),
                correlationId,
                "Read-only Security Operations-inventory is queued.",
                new { run.Id, run.ProviderCode, run.Scope, run.Mode });
            references.Add(new OperationReferenceDto(
                run.Id,
                $"/api/v1/sync-runs/{run.Id:D}",
                correlationId));
        }

        await database.SaveChangesAsync(cancellationToken);
        return new CollaborationSyncBatchDto(references, skipped, blocked);
    }

    public async Task<SecurityIncidentDto> CreateIncidentAsync(
        SecurityIncidentCreateDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireWriteScopeAsync("execute", cancellationToken);
        await RequireCapabilityAsync(
            scope,
            McopConstants.SecurityIncidentManageCapability,
            allowReadOnly: false,
            cancellationToken);
        var title = RequiredText(request.Title, 5, 300, "title");
        var summary = RequiredText(request.Summary, 10, 4000, "summary");
        var severity = NormalizeEnum(
            request.Severity,
            ["low", "medium", "high", "critical"],
            "severity");
        var sourceType = string.IsNullOrWhiteSpace(request.SourceType)
            ? "manual"
            : request.SourceType.Trim();
        if (!IncidentSourceTypes.Contains(sourceType))
        {
            throw Problem(
                400,
                "securityIncident.sourceInvalid",
                "Bron ongeldig",
                "Gebruik een geregistreerde incidentbron.");
        }

        var sourceExternalId = string.IsNullOrWhiteSpace(request.SourceExternalId)
            ? null
            : RequiredText(request.SourceExternalId, 1, 1000, "sourceExternalId");
        if (sourceType == "manual" && sourceExternalId is not null)
        {
            throw Problem(
                400,
                "securityIncident.manualSourceReferenceRejected",
                "Bronreferentie ongeldig",
                "Een handmatig incident gebruikt geen externe provideridentifier.");
        }

        if (sourceExternalId is not null)
        {
            var existing = await database.SecurityIncidents.AsNoTracking()
                .SingleOrDefaultAsync(item => item.TenantId == scope.TenantId
                    && item.SourceType == sourceType
                    && item.SourceExternalId == sourceExternalId,
                    cancellationToken);
            if (existing is not null)
            {
                return MapIncident(existing);
            }
        }

        var affectedObjectIds = (request.AffectedObjectIds ?? [])
            .Distinct()
            .Take(100)
            .ToArray();
        if (request.AffectedObjectIds?.Distinct().Count() > affectedObjectIds.Length)
        {
            throw Problem(
                400,
                "securityIncident.affectedObjectsTooMany",
                "Te veel objecten",
                "Een incident accepteert maximaal 100 getroffen objecten.");
        }

        var affectedObjects = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && affectedObjectIds.Contains(item.Id)
                && item.DeletedAt == null)
            .ToArrayAsync(cancellationToken);
        if (affectedObjects.Length != affectedObjectIds.Length)
        {
            throw Problem(
                404,
                "securityIncident.affectedObjectNotFound",
                "Getroffen object niet gevonden",
                "Minstens één object bestaat niet in de actieve tenant.");
        }
        foreach (var affectedObject in affectedObjects)
        {
            TenantGrantAuthorization.RequireObject(
                scope.Session,
                affectedObject.ObjectType,
                "execute");
        }

        var providerReferences = (request.ProviderReferences ?? [])
            .Select(item => RequiredText(item, 1, 1000, "providerReference"))
            .Distinct(StringComparer.Ordinal)
            .Take(100)
            .ToArray();
        var now = clock.UtcNow;
        var incident = new SecurityIncident
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            CreatedBy = scope.Actor.PlatformUserId,
            Code = $"INC-{now:yyyyMMdd}-{Guid.NewGuid():N}"[..21].ToUpperInvariant(),
            Title = title,
            Severity = severity,
            Status = "new",
            SourceType = sourceType,
            SourceExternalId = sourceExternalId,
            Summary = summary,
            AffectedObjectsJson = Serialize(affectedObjectIds),
            ProviderReferencesJson = Serialize(providerReferences),
            CorrelationId = correlationId,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        database.SecurityIncidents.Add(incident);
        AddAudit(
            scope,
            "SecurityIncidentCreated",
            "security.incident",
            incident.Id.ToString("D"),
            correlationId,
            "Securityincident is handmatig of vanuit een providerreferentie geregistreerd.",
            new
            {
                incident.Id,
                incident.Code,
                incident.Severity,
                incident.SourceType,
                affectedObjectCount = affectedObjectIds.Length,
                providerReferenceCount = providerReferences.Length
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapIncident(incident);
    }

    public async Task<SecurityIncidentDto> UpdateIncidentStatusAsync(
        Guid incidentId,
        SecurityIncidentStatusDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireWriteScopeAsync("execute", cancellationToken);
        await RequireCapabilityAsync(
            scope,
            McopConstants.SecurityIncidentManageCapability,
            allowReadOnly: false,
            cancellationToken);
        var incident = await database.SecurityIncidents.SingleOrDefaultAsync(
            item => item.Id == incidentId && item.TenantId == scope.TenantId,
            cancellationToken)
            ?? throw Problem(
                404,
                "securityIncident.notFound",
                "Incident niet gevonden",
                "Het incident bestaat niet in de actieve tenant.");
        if (incident.RowVersion != request.RowVersion)
        {
            throw Problem(
                409,
                "securityIncident.versionChanged",
                "Incident gewijzigd",
                "Haal het incident opnieuw op voordat de status wordt gewijzigd.");
        }

        var next = NormalizeEnum(
            request.Status,
            ["new", "active", "contained", "recovering", "closed"],
            "status");
        var transitions = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["new"] = new HashSet<string>(["active"], StringComparer.Ordinal),
            ["active"] = new HashSet<string>(["contained", "recovering", "closed"], StringComparer.Ordinal),
            ["contained"] = new HashSet<string>(["recovering", "active"], StringComparer.Ordinal),
            ["recovering"] = new HashSet<string>(["closed", "active"], StringComparer.Ordinal),
            ["closed"] = new HashSet<string>(StringComparer.Ordinal)
        };
        if (!transitions.GetValueOrDefault(incident.Status, new HashSet<string>())
                .Contains(next))
        {
            throw Problem(
                409,
                "securityIncident.transitionInvalid",
                "Statusovergang ongeldig",
                $"Overgang van {incident.Status} naar {next} is niet toegestaan.");
        }

        var reason = RequiredText(request.Reason, 10, 1000, "reason");
        var previous = incident.Status;
        incident.Status = next;
        incident.RowVersion++;
        incident.UpdatedAt = clock.UtcNow;
        incident.ClosedAt = next == "closed" ? incident.UpdatedAt : null;
        AddAudit(
            scope,
            "SecurityIncidentStatusChanged",
            "security.incident",
            incident.Id.ToString("D"),
            correlationId,
            $"Incidentstatus veranderde van {previous} naar {next}.",
            new
            {
                incident.Id,
                from = previous,
                to = next,
                reasonHash = Hash(reason),
                incident.RowVersion
            });
        try
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw Problem(
                409,
                "securityIncident.versionChanged",
                "Incident gewijzigd",
                "De incidentstatus veranderde gelijktijdig; haal de actuele state opnieuw op.");
        }

        return MapIncident(incident);
    }

    public async Task<SecurityEvidenceMetadataDto> CaptureEvidenceAsync(
        Guid incidentId,
        SecurityEvidenceCaptureDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireWriteScopeAsync("execute", cancellationToken);
        await RequireCapabilityAsync(
            scope,
            McopConstants.SecurityEvidenceCaptureCapability,
            allowReadOnly: false,
            cancellationToken);
        var incident = await database.SecurityIncidents.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == incidentId && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "securityIncident.notFound",
                "Incident niet gevonden",
                "Het incident bestaat niet in de actieve tenant.");
        var purpose = RequiredText(request.Purpose, 10, 500, "purpose");
        ManagedObject? target = null;
        if (request.TargetObjectId.HasValue)
        {
            target = await database.ManagedObjects.AsNoTracking()
                .SingleOrDefaultAsync(
                    item => item.Id == request.TargetObjectId.Value
                        && item.TenantId == scope.TenantId
                        && item.DeletedAt == null,
                    cancellationToken)
                ?? throw Problem(
                    404,
                    "securityEvidence.targetNotFound",
                    "Doelobject niet gevonden",
                    "Het evidence-doelobject bestaat niet in de actieve tenant.");
            TenantGrantAuthorization.RequireObject(scope.Session, target.ObjectType, "execute");
        }

        var now = NormalizeDatabaseTimestamp(clock.UtcNow);
        var retainUntil = request.RetainUntil ?? now.AddDays(90);
        if (retainUntil < now.AddDays(1) || retainUntil > now.AddYears(7))
        {
            throw Problem(
                400,
                "securityEvidence.retentionInvalid",
                "Retentie ongeldig",
                "Kies een retentie tussen één dag en zeven jaar.");
        }

        var payload = Serialize(new
        {
            schema = "mcop.securityEvidence.v1",
            capturedAt = now,
            incident = new
            {
                incident.Id,
                incident.Code,
                incident.Status,
                incident.Severity,
                incident.RowVersion
            },
            target = target is null
                ? null
                : new
                {
                    target.Id,
                    target.ExternalId,
                    target.ObjectType,
                    target.DisplayName,
                    target.Status,
                    target.ProviderCode,
                    target.SourceOfAuthority,
                    target.AccountEnabled,
                    target.IsPrivileged,
                    target.ProviderVersion,
                    target.InventoryVersion,
                    target.CollectionMethod,
                    target.CollectedAt,
                    target.FreshUntil,
                    propertiesHash = Hash(target.PropertiesJson),
                    coverageHash = Hash(target.CoverageJson)
                },
            purpose
        });
        var plaintext = Encoding.UTF8.GetBytes(payload);
        var contentHash = Hash(plaintext);
        var artifact = new SecurityEvidenceArtifact
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            IncidentId = incident.Id,
            TargetObjectId = target?.Id,
            CapturedBy = scope.Actor.PlatformUserId,
            ArtifactType = target is null ? "incidentSnapshot" : "managedObjectSnapshot",
            Source = target?.ProviderCode ?? "platform",
            Classification = "restricted",
            CaptureMethod = "server-side-normalized-snapshot",
            EncryptedPayload = protector.Protect(
                EvidencePurpose(scope.TenantId, incident.Id),
                plaintext),
            KeyId = protector.CurrentKeyId,
            ContentHash = contentHash,
            ContentSize = plaintext.LongLength,
            MimeType = "application/json",
            Purpose = "Incident evidence capture",
            CorrelationId = correlationId,
            CapturedAt = now,
            RetainUntil = retainUntil,
            LegalHold = request.LegalHold
        };
        var eventHash = Hash(string.Join(
            '\n',
            artifact.Id.ToString("D"),
            "1",
            "captured",
            new string('0', 64),
            contentHash,
            scope.Actor.PlatformUserId.ToString("D"),
            now.ToUniversalTime().ToString("O")));
        var chainEvent = new SecurityEvidenceChainEvent
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            ArtifactId = artifact.Id,
            ActorId = scope.Actor.PlatformUserId,
            Sequence = 1,
            EventType = "captured",
            Purpose = "Incident evidence capture",
            PreviousHash = new string('0', 64),
            PayloadHash = contentHash,
            EventHash = eventHash,
            CorrelationId = correlationId,
            OccurredAt = now
        };
        database.SecurityEvidenceArtifacts.Add(artifact);
        database.SecurityEvidenceChainEvents.Add(chainEvent);
        AddAudit(
            scope,
            "SecurityEvidenceCaptured",
            "security.evidenceArtifact",
            artifact.Id.ToString("D"),
            correlationId,
            "Versleuteld incidentbewijs is server-side vastgelegd.",
            new
            {
                artifact.Id,
                artifact.IncidentId,
                artifact.TargetObjectId,
                artifact.ArtifactType,
                artifact.Classification,
                artifact.ContentHash,
                artifact.ContentSize,
                artifact.RetainUntil,
                artifact.LegalHold,
                chainEvent.EventHash,
                purposeHash = Hash(purpose)
            },
            classification: "restricted");
        await database.SaveChangesAsync(cancellationToken);
        return MapEvidence(artifact, chainEvent.EventHash, "verified");
    }

    public async Task<SecurityContainmentPreviewDto> PreviewContainmentAsync(
        Guid incidentId,
        SecurityContainmentPreviewRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireContainmentScopeAsync("plan", cancellationToken);
        var incident = await database.SecurityIncidents.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == incidentId && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "securityIncident.notFound",
                "Incident niet gevonden",
                "Het incident bestaat niet in de actieve tenant.");
        if (incident.Status == "closed")
        {
            throw Problem(
                409,
                "securityContainment.incidentClosed",
                "Incident gesloten",
                "Heropen het incident expliciet voordat containment wordt voorbereid.");
        }

        var target = await database.ManagedObjects.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == request.TargetObjectId
                    && item.TenantId == scope.TenantId
                    && item.DeletedAt == null,
                cancellationToken)
            ?? throw Problem(
                404,
                "securityContainment.targetNotFound",
                "Doelobject niet gevonden",
                "Het doelobject bestaat niet in de actieve tenant.");
        if (target.ObjectType != "identity.user")
        {
            throw Problem(
                400,
                "securityContainment.targetTypeInvalid",
                "Doeltype ongeldig",
                "Emergency containment accepteert uitsluitend een identity.user.");
        }
        TenantGrantAuthorization.RequireObject(scope.Session, target.ObjectType, "plan");

        var evidence = await database.SecurityEvidenceArtifacts.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == request.EvidenceArtifactId
                    && item.TenantId == scope.TenantId
                    && item.IncidentId == incident.Id
                    && item.TargetObjectId == target.Id,
                cancellationToken)
            ?? throw Problem(
                409,
                "securityContainment.evidenceMismatch",
                "Evidence ongeldig",
                "Gebruik versleuteld evidence dat aan dit incident en doelobject is gekoppeld.");
        var evidenceChain = await database.SecurityEvidenceChainEvents.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ArtifactId == evidence.Id)
            .OrderBy(item => item.Sequence)
            .ToArrayAsync(cancellationToken);
        if (!VerifyEvidenceChain(evidence, evidenceChain))
        {
            throw Problem(
                409,
                "securityContainment.evidenceIntegrityFailed",
                "Evidence-integriteit ongeldig",
                "Containment faalt dicht zonder een volledig verifieerbare evidenceketen.");
        }
        var chainHead = evidenceChain[^1].EventHash;
        if (string.Equals(
                target.ExternalId,
                scope.Actor.DirectoryExternalId,
                StringComparison.Ordinal))
        {
            throw Problem(
                409,
                "securityContainment.currentActorBlocked",
                "Eigen account beschermd",
                "De actieve actor kan zichzelf niet via emergency containment blokkeren.");
        }

        var protection = await database.ProtectedObjects.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == scope.TenantId && item.ObjectId == target.Id,
                cancellationToken);
        var protectionDecision = ProtectedObjectPolicy.Evaluate(
            protection?.ProtectionLevel,
            bulk: false);
        if (protectionDecision.Blocked || protectionDecision.RequiresStrongConfirmation)
        {
            throw Problem(
                409,
                "securityContainment.protectedObject",
                "Beschermd object",
                "Protected-objectbeleid blokkeert samengestelde emergency containment.");
        }

        var reason = $"Incident {incident.Code} emergency containment.";
        var parameters = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["reason"] = JsonSerializer.SerializeToElement(reason, JsonOptions)
        };
        var actionPreviews = new List<ActionPreviewReference>();
        foreach (var actionCode in new[]
                 {
                     McopConstants.RevokeSessionsActionCode,
                     McopConstants.DisableUserActionCode
                 })
        {
            var actionPreview = await identityService.PreviewTypedProviderAsync(
                new ActionPreviewRequest(actionCode, 1, [target.Id], parameters),
                correlationId,
                cancellationToken);
            if (actionPreview.Status != "ready")
            {
                throw Problem(
                    409,
                    "securityContainment.actionBlocked",
                    "Onderliggende actie geblokkeerd",
                    $"{actionCode} is niet uitvoerbaar; containment faalt dicht.");
            }

            actionPreviews.Add(new ActionPreviewReference(
                actionCode,
                actionPreview.Id,
                actionPreview.Fingerprint));
        }

        var now = clock.UtcNow;
        var actionCodes = actionPreviews.Select(item => item.ActionCode).ToArray();
        var fingerprint = Hash(Serialize(new
        {
            version = McopConstants.SecurityOperationsVersion,
            incidentId = incident.Id,
            incidentRowVersion = incident.RowVersion,
            targetId = target.Id,
            targetExternalId = target.ExternalId,
            targetProviderVersion = target.ProviderVersion,
            evidenceId = evidence.Id,
            evidenceContentHash = evidence.ContentHash,
            chainHead,
            actionCodes
        }));
        var confirmationText = $"CONTAIN {target.DisplayName} IN {scope.Tenant.DisplayName}";
        var preview = new SecurityContainmentPreview
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            IncidentId = incident.Id,
            ActorId = scope.Actor.PlatformUserId,
            TargetObjectId = target.Id,
            EvidenceArtifactId = evidence.Id,
            TargetProviderVersion = target.ProviderVersion,
            ActionCodesJson = Serialize(actionCodes),
            ActionPreviewsJson = Serialize(actionPreviews),
            Fingerprint = fingerprint,
            ConfirmationText = confirmationText,
            Status = "ready",
            CorrelationId = correlationId,
            CreatedAt = now,
            ExpiresAt = actionPreviews.Count == 0
                ? now
                : now.AddMinutes(10)
        };
        database.SecurityContainmentPreviews.Add(preview);
        AddAudit(
            scope,
            "SecurityContainmentPreviewCreated",
            "security.containmentPreview",
            preview.Id.ToString("D"),
            correlationId,
            "Evidence-gebonden emergency containment-preview is gemaakt.",
            new
            {
                preview.Id,
                preview.IncidentId,
                preview.TargetObjectId,
                preview.EvidenceArtifactId,
                preview.Fingerprint,
                actionCodes,
                preview.ExpiresAt
            },
            classification: "restricted");
        await database.SaveChangesAsync(cancellationToken);
        return MapContainmentPreview(preview);
    }

    public async Task<SecurityContainmentRunDto> ExecuteContainmentAsync(
        SecurityContainmentExecuteDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireContainmentScopeAsync("execute", cancellationToken);
        if (scope.Tenant.Mode != "change")
        {
            throw Problem(
                403,
                "mode.changeRequired",
                "Change-modus vereist",
                "Emergency containment kan uitsluitend in change-modus worden uitgevoerd.");
        }

        var preview = await database.SecurityContainmentPreviews.SingleOrDefaultAsync(
            item => item.Id == request.PreviewId && item.TenantId == scope.TenantId,
            cancellationToken)
            ?? throw Problem(
                404,
                "securityContainment.previewNotFound",
                "Preview niet gevonden",
                "Maak een nieuwe containment-preview.");
        var existing = await database.SecurityContainmentRuns.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == scope.TenantId && item.PreviewId == preview.Id,
                cancellationToken);
        if (existing is not null)
        {
            return MapContainmentRun(
                existing,
                await LoadActionRunsAsync(scope.TenantId, existing, cancellationToken));
        }

        if (preview.ActorId != scope.Actor.PlatformUserId
            || preview.Status != "ready"
            || preview.ConsumedAt.HasValue
            || preview.ExpiresAt <= clock.UtcNow)
        {
            throw Problem(
                409,
                "securityContainment.previewNotReady",
                "Preview niet uitvoerbaar",
                "Maak als dezelfde actor een nieuwe containment-preview.");
        }
        if (!FixedEquals(preview.Fingerprint, request.Fingerprint))
        {
            throw Problem(
                409,
                "securityContainment.fingerprintMismatch",
                "Preview gewijzigd",
                "De containment-fingerprint komt niet overeen.");
        }
        if (!string.Equals(
                preview.ConfirmationText,
                request.ConfirmationText,
                StringComparison.Ordinal))
        {
            throw Problem(
                400,
                "securityContainment.confirmationMismatch",
                "Bevestiging ongeldig",
                "Typ exact de getoonde containmentbevestiging.");
        }

        var target = await database.ManagedObjects.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == preview.TargetObjectId
                    && item.TenantId == scope.TenantId
                    && item.DeletedAt == null,
                cancellationToken)
            ?? throw Problem(
                404,
                "securityContainment.targetNotFound",
                "Doelobject niet gevonden",
                "Het containmentdoel bestaat niet meer.");
        TenantGrantAuthorization.RequireObject(scope.Session, target.ObjectType, "execute");
        if (target.ProviderVersion != preview.TargetProviderVersion)
        {
            preview.Status = "stale";
            await database.SaveChangesAsync(cancellationToken);
            throw Problem(
                409,
                "securityContainment.previewStale",
                "Preview verouderd",
                "De providerstate veranderde na de preview.");
        }

        var evidence = await database.SecurityEvidenceArtifacts.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == preview.EvidenceArtifactId
                    && item.TenantId == scope.TenantId
                    && item.IncidentId == preview.IncidentId
                    && item.TargetObjectId == target.Id,
                cancellationToken)
            ?? throw Problem(
                409,
                "securityContainment.evidenceMismatch",
                "Evidence ongeldig",
                "De gebonden evidence is niet meer beschikbaar.");
        _ = evidence;

        var references = Deserialize<ActionPreviewReference[]>(preview.ActionPreviewsJson)
            ?? throw Problem(
                409,
                "securityContainment.actionPreviewsInvalid",
                "Actiepreviews ongeldig",
                "Maak een nieuwe containment-preview.");
        if (references.Length != 2
            || references[0].ActionCode != McopConstants.RevokeSessionsActionCode
            || references[1].ActionCode != McopConstants.DisableUserActionCode)
        {
            throw Problem(
                409,
                "securityContainment.actionPlanInvalid",
                "Actieplan ongeldig",
                "De containmentactievolgorde is niet geregistreerd.");
        }

        var now = clock.UtcNow;
        var runId = Guid.NewGuid();
        var intentHash = Hash($"{preview.Id:D}\n{preview.Fingerprint}\n{preview.EvidenceArtifactId:D}");
        var run = new SecurityContainmentRun
        {
            Id = runId,
            TenantId = scope.TenantId,
            IncidentId = preview.IncidentId,
            PreviewId = preview.Id,
            ActorId = scope.Actor.PlatformUserId,
            TargetObjectId = preview.TargetObjectId,
            EvidenceArtifactId = preview.EvidenceArtifactId,
            Status = "queueing",
            IdempotencyKey = $"security-containment:{preview.Id:N}",
            IntentHash = intentHash,
            CorrelationId = correlationId,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        preview.Status = "consumed";
        preview.ConsumedAt = now;
        database.SecurityContainmentRuns.Add(run);
        AddAudit(
            scope,
            "SecurityContainmentConfirmed",
            "security.containmentRun",
            run.Id.ToString("D"),
            correlationId,
            "Emergency containment is evidence-gebonden bevestigd.",
            new
            {
                run.Id,
                run.IncidentId,
                run.TargetObjectId,
                run.EvidenceArtifactId,
                run.IntentHash,
                preview.Fingerprint
            },
            classification: "restricted");
        await database.SaveChangesAsync(cancellationToken);

        try
        {
            var confirmation = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["confirmed"] = JsonSerializer.SerializeToElement(true, JsonOptions)
            };
            var revoke = await identityService.ExecuteTypedProviderAsync(
                new ActionRunCreate(
                    references[0].PreviewId,
                    references[0].Fingerprint,
                    confirmation),
                $"security:{runId:N}:revoke",
                cancellationToken);
            run.RevokeActionRunId = revoke.Id;
            run.Status = "queueing";
            run.UpdatedAt = clock.UtcNow;
            run.RowVersion++;
            await database.SaveChangesAsync(cancellationToken);

            var disable = await identityService.ExecuteTypedProviderAsync(
                new ActionRunCreate(
                    references[1].PreviewId,
                    references[1].Fingerprint,
                    confirmation),
                $"security:{runId:N}:disable",
                cancellationToken);
            run.DisableActionRunId = disable.Id;
            run.Status = "queued";
            run.UpdatedAt = clock.UtcNow;
            run.RowVersion++;
            AddAudit(
                scope,
                "SecurityContainmentQueued",
                "security.containmentRun",
                run.Id.ToString("D"),
                correlationId,
                "Sessierevocation en aanmeldingsblokkering zijn als typed providerjobs queued.",
                new
                {
                    run.Id,
                    run.RevokeActionRunId,
                    run.DisableActionRunId,
                    run.IntentHash
                },
                classification: "restricted");
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (McopProblemException exception)
        {
            run.Status = run.RevokeActionRunId.HasValue ? "partialFailure" : "failed";
            run.FailureCode = exception.Code;
            run.SafeMessage = exception.Detail;
            run.UpdatedAt = clock.UtcNow;
            run.CompletedAt = run.UpdatedAt;
            run.RowVersion++;
            AddAudit(
                scope,
                "SecurityContainmentQueueFailed",
                "security.containmentRun",
                run.Id.ToString("D"),
                correlationId,
                "Emergency containment kon niet volledig worden queued.",
                new
                {
                    run.Id,
                    run.Status,
                    run.FailureCode,
                    run.RevokeActionRunId
                },
                classification: "restricted");
            await database.SaveChangesAsync(cancellationToken);
            throw;
        }

        return MapContainmentRun(
            run,
            await LoadActionRunsAsync(scope.TenantId, run, cancellationToken));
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
                "Security Operations vereist een expliciete platformrol.");
        }

        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "security", "read");
        return new RequestScope(actor, session);
    }

    private async Task<RequestScope> RequireWriteScopeAsync(
        string action,
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        if (!scope.Actor.Roles.Any(role => role is
                McopConstants.CloudAdministratorRole
                or McopConstants.SecurityAdministratorRole))
        {
            throw Problem(
                403,
                "authorization.readOnlyRole",
                "Alleen-lezen platformrol",
                "Auditor en Platform Administrator mogen Security Operations lezen maar niet wijzigen of vernieuwen.");
        }
        TenantGrantAuthorization.Require(scope.Session, "security", action);

        return scope;
    }

    private async Task<RequestScope> RequireContainmentScopeAsync(
        string action,
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        if (!scope.Actor.Roles.Contains(
                McopConstants.CloudAdministratorRole,
                StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "authorization.cloudAdministratorRequired",
                "Cloud Administrator vereist",
                "Emergency containment vereist de expliciete Cloud Administrator-platformrol.");
        }
        TenantGrantAuthorization.Require(scope.Session, "security", action);
        await RequireCapabilityAsync(
            scope,
            McopConstants.SecurityContainmentCapability,
            allowReadOnly: scope.Tenant.Mode == "planning",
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

    private async Task<IReadOnlyDictionary<Guid, ActionRun>> LoadActionRunsAsync(
        Guid tenantId,
        SecurityContainmentRun run,
        CancellationToken cancellationToken)
    {
        var ids = new[] { run.RevokeActionRunId, run.DisableActionRunId }
            .Where(item => item.HasValue)
            .Select(item => item!.Value)
            .ToArray();
        return await database.ActionRuns.AsNoTracking()
            .Where(item => item.TenantId == tenantId && ids.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
    }

    private static SecurityContainmentRunDto MapContainmentRun(
        SecurityContainmentRun run,
        IReadOnlyDictionary<Guid, ActionRun> actionRuns)
    {
        var statuses = new[] { run.RevokeActionRunId, run.DisableActionRunId }
            .Where(item => item.HasValue)
            .Select(item => actionRuns.GetValueOrDefault(item!.Value)?.Status)
            .Where(item => item is not null)
            .Cast<string>()
            .ToArray();
        var derivedStatus = run.Status is "failed" or "partialFailure"
            ? run.Status
            : statuses.Length < 2
                ? run.Status
                : statuses.All(item => item is "succeeded" or "noOp" or "pendingExternal")
                    ? statuses.Any(item => item == "pendingExternal")
                        ? "succeededWithPendingValidation"
                        : "succeeded"
                    : statuses.Any(item => item is "failed" or "canceled")
                        ? statuses.Any(item => item is "succeeded" or "noOp")
                            ? "partialFailure"
                            : "failed"
                        : statuses.Any(item => item == "running")
                            ? "running"
                            : "queued";
        var completedAt = derivedStatus is
            "succeeded" or "succeededWithPendingValidation" or "failed" or "partialFailure"
            ? statuses.Select(status => actionRuns.Values
                    .FirstOrDefault(item => item.Status == status)?.CompletedAt)
                .Where(item => item.HasValue)
                .Select(item => item!.Value)
                .DefaultIfEmpty(run.CompletedAt ?? run.UpdatedAt)
                .Max()
            : run.CompletedAt;
        return new SecurityContainmentRunDto(
            run.Id,
            run.IncidentId,
            run.PreviewId,
            run.TargetObjectId,
            run.EvidenceArtifactId,
            derivedStatus,
            run.RevokeActionRunId,
            run.DisableActionRunId,
            run.FailureCode,
            run.SafeMessage,
            run.CreatedAt,
            run.UpdatedAt,
            completedAt,
            run.CorrelationId);
    }

    private static SecurityContainmentPreviewDto MapContainmentPreview(
        SecurityContainmentPreview preview) =>
        new(
            preview.Id,
            preview.IncidentId,
            preview.TargetObjectId,
            preview.EvidenceArtifactId,
            Deserialize<string[]>(preview.ActionCodesJson) ?? [],
            preview.Fingerprint,
            preview.ConfirmationText,
            preview.Status,
            preview.ExpiresAt,
            preview.CorrelationId);

    private static SecurityIncidentDto MapIncident(SecurityIncident incident) =>
        new(
            incident.Id,
            incident.Code,
            incident.Title,
            incident.Severity,
            incident.Status,
            incident.SourceType,
            incident.SourceExternalId,
            incident.Summary,
            Deserialize<Guid[]>(incident.AffectedObjectsJson) ?? [],
            Deserialize<string[]>(incident.ProviderReferencesJson) ?? [],
            incident.CreatedBy,
            incident.OwnerId,
            incident.RowVersion,
            incident.CreatedAt,
            incident.UpdatedAt,
            incident.ClosedAt,
            incident.CorrelationId);

    private static SecurityEvidenceMetadataDto MapEvidence(
        SecurityEvidenceArtifact artifact,
        string chainHeadHash,
        string integrity) =>
        new(
            artifact.Id,
            artifact.IncidentId,
            artifact.TargetObjectId,
            artifact.ArtifactType,
            artifact.Source,
            artifact.Classification,
            artifact.CaptureMethod,
            artifact.ContentHash,
            artifact.ContentSize,
            artifact.MimeType,
            artifact.CapturedBy,
            artifact.CapturedAt,
            artifact.RetainUntil,
            artifact.LegalHold,
            chainHeadHash,
            integrity,
            artifact.CorrelationId);

    private static bool VerifyEvidenceChain(
        SecurityEvidenceArtifact artifact,
        IReadOnlyList<SecurityEvidenceChainEvent> events)
    {
        if (events.Count == 0)
        {
            return false;
        }

        var previousHash = new string('0', 64);
        for (var index = 0; index < events.Count; index++)
        {
            var chainEvent = events[index];
            var expectedSequence = index + 1;
            if (chainEvent.Sequence != expectedSequence
                || !FixedEquals(chainEvent.PreviousHash, previousHash)
                || (expectedSequence == 1
                    && !FixedEquals(chainEvent.PayloadHash, artifact.ContentHash)))
            {
                return false;
            }

            var expectedHash = Hash(string.Join(
                '\n',
                artifact.Id.ToString("D"),
                chainEvent.Sequence.ToString(),
                chainEvent.EventType,
                chainEvent.PreviousHash,
                chainEvent.PayloadHash,
                chainEvent.ActorId.ToString("D"),
                chainEvent.OccurredAt.ToUniversalTime().ToString("O")));
            if (!FixedEquals(chainEvent.EventHash, expectedHash))
            {
                return false;
            }

            previousHash = chainEvent.EventHash;
        }

        return true;
    }

    private static DateTimeOffset NormalizeDatabaseTimestamp(DateTimeOffset value)
    {
        var utcTicks = value.UtcDateTime.Ticks;
        return new DateTimeOffset(
            utcTicks - utcTicks % TimeSpan.TicksPerMicrosecond,
            TimeSpan.Zero);
    }

    private static IdentityGovernanceItemDto MapItem(ManagedObject item) =>
        new(
            item.Id,
            item.ExternalId,
            item.ObjectType,
            item.DisplayName,
            item.Status,
            item.Risk,
            item.Health,
            item.IsPrivileged,
            Deserialize<Dictionary<string, object?>>(item.PropertiesJson)
                ?? new Dictionary<string, object?>(),
            new FreshnessDto(
                item.FreshUntil > DateTimeOffset.UtcNow ? "recent" : "stale",
                item.CollectedAt,
                item.FreshUntil,
                item.ProviderCode));

    private static IdentityGovernanceRunDto MapRun(InventorySyncRun run)
    {
        var errors = Deserialize<NormalizedProviderError[]>(run.ErrorsJson) ?? [];
        return new IdentityGovernanceRunDto(
            run.Id,
            run.Scope,
            run.Mode,
            run.Status,
            Deserialize<Dictionary<string, int>>(run.CountsJson)
                ?? new Dictionary<string, int>(),
            errors.Select(item => new NormalizedErrorDto(
                item.Category,
                item.Code,
                item.SafeMessage,
                item.Retryable,
                item.RetryAfterSeconds,
                item.ProviderCode,
                item.TechnicalReference)).ToArray(),
            run.StartedAt,
            run.CompletedAt,
            run.CorrelationId);
    }

    private static FreshnessDto SectionFreshness(
        IReadOnlyList<ManagedObject> items,
        IReadOnlyList<InventorySyncRun> runs,
        DateTimeOffset now,
        string providerCode)
    {
        if (items.Count > 0)
        {
            return new FreshnessDto(
                items.Min(item => item.FreshUntil) > now ? "recent" : "stale",
                items.Max(item => item.CollectedAt),
                items.Min(item => item.FreshUntil),
                providerCode);
        }

        var latest = runs.OrderByDescending(item => item.StartedAt).FirstOrDefault();
        return new FreshnessDto(
            "unknown",
            latest?.CompletedAt,
            latest?.CompletedAt?.AddMinutes(30),
            providerCode);
    }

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

    private static IReadOnlyList<string> ProviderDiagnostics(string? json) =>
        Deserialize<ProviderHealthState>(json)?.Diagnostics ?? [];

    private static string ProviderDisplayName(string providerCode) =>
        providerCode switch
        {
            McopConstants.GraphProviderCode => "Microsoft Graph",
            McopConstants.AzureProviderCode => "Azure Resource Manager",
            _ => providerCode
        };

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

    private static string NormalizeEnum(
        string? value,
        string[] allowed,
        string field)
    {
        var normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!allowed.Contains(normalized))
        {
            throw Problem(
                400,
                $"validation.{field}",
                "Invoer ongeldig",
                $"{field} bevat geen geregistreerde waarde.");
        }

        return normalized;
    }

    private static bool FixedEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length
            && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static string EvidencePurpose(Guid tenantId, Guid incidentId) =>
        $"security-evidence:{tenantId:D}:{incidentId:D}";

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

    private static string Hash(string value) =>
        Hash(Encoding.UTF8.GetBytes(value));

    private static string Hash(ReadOnlySpan<byte> value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private static McopProblemException Problem(
        int status,
        string code,
        string title,
        string detail) =>
        new(status, code, title, detail);

    private sealed record SectionDefinition(
        string DisplayName,
        string ProviderCode,
        string CapabilityCode,
        string InventoryScope,
        IReadOnlyList<string> ObjectTypes,
        string CoverageNote);

    private sealed record CollectionDefinition(string ProviderCode, string InventoryScope);
    private sealed record ActionPreviewReference(
        string ActionCode,
        Guid PreviewId,
        string Fingerprint);
    private sealed record RequestScope(ActorContext Actor, SessionData Session)
    {
        public Tenant Tenant => Session.Tenant;
        public Guid TenantId => Session.Tenant.Id;
    }
    private sealed record ProviderHealthState(IReadOnlyList<string> Diagnostics);
}
