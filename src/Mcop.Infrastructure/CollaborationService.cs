using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public sealed class CollaborationService(
    McopDbContext database,
    IActorContextAccessor actorAccessor,
    IMcopStore coreStore,
    IClock clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, SectionDefinition> Sections =
        new Dictionary<string, SectionDefinition>(StringComparer.Ordinal)
        {
            ["teams"] = new(
                "Teams",
                McopConstants.GraphProviderCode,
                McopConstants.TeamsReadCapability,
                McopConstants.TeamsInventoryScope,
                ["collaboration.team"],
                "Team-, Microsoft 365 group- en per-Team metadata; chat- en berichtinhoud worden niet opgehaald."),
            ["channels"] = new(
                "Channels en memberships",
                McopConstants.GraphProviderCode,
                McopConstants.ChannelsReadCapability,
                McopConstants.ChannelsInventoryScope,
                ["collaboration.channel", "collaboration.channelMembership"],
                "Private/shared membership komt uitsluitend uit het channel-endpoint en wordt niet uit Team membership afgeleid."),
            ["policies"] = new(
                "Team settings en policydekking",
                McopConstants.GraphProviderCode,
                McopConstants.TeamsPolicyReadCapability,
                McopConstants.TeamsInventoryScope,
                ["collaboration.teamPolicy"],
                "Per-Team Graph settings zijn beschikbaar; tenant/user Teams PowerShell-policydekking blijft expliciet unsupported zonder afzonderlijke actor-bound provider."),
            ["sharepoint"] = new(
                "SharePoint sites",
                McopConstants.GraphProviderCode,
                McopConstants.SharePointReadCapability,
                McopConstants.SharePointInventoryScope,
                ["collaboration.sharePointSite"],
                "Alleen site-, storage- en activitymetadata; site-, lijst-, pagina- en filecontent zijn uitgesloten."),
            ["onedrive"] = new(
                "OneDrive accounts",
                McopConstants.GraphProviderCode,
                McopConstants.OneDriveReadCapability,
                McopConstants.OneDriveInventoryScope,
                ["collaboration.oneDriveAccount"],
                "Alleen account-, storage- en activitymetadata; drive-items en filecontent zijn uitgesloten."),
            ["mailflow"] = new(
                "Mailflow",
                McopConstants.ExchangeProviderCode,
                McopConstants.MailFlowReadCapability,
                McopConstants.ExchangeMailFlowInventoryScope,
                ["exchange.transportRule", "exchange.inboundConnector", "exchange.outboundConnector"],
                "Typed Exchange read-cmdlets leveren begrensde configuratiesamenvattingen zonder berichtinhoud."),
            ["acceptedDomains"] = new(
                "Accepted domains",
                McopConstants.ExchangeProviderCode,
                McopConstants.AcceptedDomainReadCapability,
                McopConstants.ExchangeMailFlowInventoryScope,
                ["exchange.acceptedDomain"],
                "Exchange accepted-domainconfiguratie is providerstate en bewijst geen autoritatieve DNS-zonepublicatie."),
            ["emailAuthentication"] = new(
                "DKIM, SPF en DMARC",
                McopConstants.ExchangeProviderCode,
                McopConstants.EmailAuthenticationReadCapability,
                McopConstants.ExchangeDomainHealthInventoryScope,
                ["exchange.dkimConfig", "exchange.emailAuthentication"],
                "DKIM bevat alleen enabled/selector metadata. SPF/DMARC houden verwachte en waargenomen staat gescheiden; geen private keys."),
            ["dnsHealth"] = new(
                "DNS health",
                McopConstants.ExchangeProviderCode,
                McopConstants.DnsHealthReadCapability,
                McopConstants.ExchangeDomainHealthInventoryScope,
                ["collaboration.dnsHealth"],
                "Zonder allowlisted public-zoneobservatie is coverage configurationOnly en health unknown, nooit impliciet gezond."),
            ["certificateHealth"] = new(
                "Certificate health",
                McopConstants.ExchangeProviderCode,
                McopConstants.CertificateHealthReadCapability,
                McopConstants.ExchangeDomainHealthInventoryScope,
                ["collaboration.certificateHealth"],
                "Alleen publieke endpoint- en lifecyclemetadata; private keys en certificaatarchieven zijn uitgesloten.")
        };

    public async Task<CollaborationSnapshotDto> GetSnapshotAsync(
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        var providerCodes = Sections.Values
            .Select(item => item.ProviderCode)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var objectTypes = Sections.Values
            .SelectMany(item => item.ObjectTypes)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var inventoryScopes = Sections.Values
            .Select(item => item.InventoryScope)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        // Inventory workers publish object pages before terminalizing the run. Read run state first so
        // a terminal status can never be paired with object state from before that final publication.
        var runRows = await PortableQuery.LatestAsync(
            database.Database,
            database.InventorySyncRuns.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId
                    && providerCodes.Contains(item.ProviderCode)
                    && inventoryScopes.Contains(item.Scope)),
            item => item.StartedAt,
            200,
            cancellationToken);
        var objects = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && providerCodes.Contains(item.ProviderCode)
                && objectTypes.Contains(item.ObjectType)
                && item.DeletedAt == null)
            .OrderBy(item => item.ObjectType)
            .ThenBy(item => item.DisplayName)
            .ToListAsync(cancellationToken);
        var capabilities = await database.Capabilities.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ActorId == scope.Actor.PlatformUserId)
            .ToDictionaryAsync(item => item.Code, StringComparer.Ordinal, cancellationToken);
        var connectionRows = await database.ProviderConnections.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && providerCodes.Contains(item.ProviderCode))
            .ToListAsync(cancellationToken);
        var connections = connectionRows.ToDictionary(item => item.ProviderCode, StringComparer.Ordinal);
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
        var sections = Sections.Select(entry =>
        {
            var definition = entry.Value;
            var sectionObjects = objects
                .Where(item => item.ProviderCode == definition.ProviderCode
                    && definition.ObjectTypes.Contains(item.ObjectType, StringComparer.Ordinal))
                .ToArray();
            var sectionRuns = runRows
                .Where(item => item.ProviderCode == definition.ProviderCode
                    && item.Scope == definition.InventoryScope)
                .Take(12)
                .ToArray();
            capabilities.TryGetValue(definition.CapabilityCode, out var capability);
            connections.TryGetValue(definition.ProviderCode, out var connection);
            var fallbackAvailability = connection?.Status == "connected" ? "unavailable" : "readOnly";
            var fallbackExplanation = connection is null
                ? $"{ProviderDisplayName(definition.ProviderCode)} is niet geconfigureerd."
                : "Capability evidence is nog niet vernieuwd.";
            return new CollaborationSectionDto(
                entry.Key,
                definition.DisplayName,
                definition.ProviderCode,
                definition.CapabilityCode,
                capability?.Availability ?? fallbackAvailability,
                capability?.ReasonCode ?? "capabilityNotEvaluated",
                capability?.Explanation ?? fallbackExplanation,
                Deserialize<string[]>(capability?.RequiredConditionsJson) ?? [],
                definition.CoverageNote,
                sectionObjects.Length,
                sectionObjects.Length > 100,
                sectionObjects.Take(100).Select(MapItem).ToArray(),
                sectionRuns.Select(MapRun).ToArray(),
                SectionFreshness(sectionObjects, sectionRuns, now, definition.ProviderCode));
        }).ToArray();
        return new CollaborationSnapshotDto(providers, sections, now);
    }

    public async Task<CollaborationSyncBatchDto> StartSyncAsync(
        CollaborationSyncRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireWriteScopeAsync(cancellationToken);
        var selected = request.Sections is null || request.Sections.Count == 0
            ? Sections.Keys.ToArray()
            : request.Sections
                .Select(item => item.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        var invalid = selected.FirstOrDefault(item => !Sections.ContainsKey(item));
        if (invalid is not null)
        {
            throw Problem(
                400,
                "collaboration.sectionInvalid",
                "Onbekende Collaborationsectie",
                $"Sectie {invalid} is niet allowlisted.");
        }
        foreach (var section in selected)
        {
            foreach (var objectType in Sections[section].ObjectTypes)
            {
                TenantGrantAuthorization.RequireObject(scope.Session, objectType, "execute");
            }
        }

        var collections = selected
            .Select(section => Sections[section])
            .Select(item => new CollectionDefinition(item.ProviderCode, item.InventoryScope))
            .Distinct()
            .ToArray();
        var providerCodes = collections.Select(item => item.ProviderCode).Distinct().ToArray();
        var connectionRows = await database.ProviderConnections.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && providerCodes.Contains(item.ProviderCode))
            .ToListAsync(cancellationToken);
        var connections = connectionRows.ToDictionary(item => item.ProviderCode, StringComparer.Ordinal);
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
                    $"Reconnect of herstel {ProviderDisplayName(collection.ProviderCode)} voordat deze collectie wordt vernieuwd."));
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
                run,
                correlationId,
                "CollaborationInventoryStarted",
                "Een read-only Collaboration inventoryrun is queued.");
            references.Add(new OperationReferenceDto(
                run.Id,
                $"/api/v1/sync-runs/{run.Id:D}",
                correlationId));
        }

        await database.SaveChangesAsync(cancellationToken);
        return new CollaborationSyncBatchDto(references, skipped, blocked);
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
                "Collaboration-inventory vereist Cloud Administrator, Security Administrator, Platform Administrator of Auditor.");
        }

        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "collaboration", "read");
        return new RequestScope(actor, session);
    }

    private async Task<RequestScope> RequireWriteScopeAsync(CancellationToken cancellationToken)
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
                "Auditor mag Collaboration-inventory lezen maar niet vernieuwen.");
        }
        TenantGrantAuthorization.Require(scope.Session, "collaboration", "execute");
        return scope;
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
            var collectedAt = items.Max(item => item.CollectedAt);
            var freshUntil = items.Min(item => item.FreshUntil);
            return new FreshnessDto(
                freshUntil > now ? "recent" : "stale",
                collectedAt,
                freshUntil,
                providerCode);
        }

        var latest = runs.OrderByDescending(item => item.StartedAt).FirstOrDefault();
        return new FreshnessDto(
            "unknown",
            latest?.CompletedAt,
            latest?.CompletedAt?.AddMinutes(30),
            providerCode);
    }

    private static IReadOnlyList<string> ProviderDiagnostics(string? json)
    {
        var value = Deserialize<ProviderHealthState>(json);
        return value?.Diagnostics ?? [];
    }

    private static string ProviderDisplayName(string providerCode) =>
        providerCode switch
        {
            McopConstants.GraphProviderCode => "Microsoft Graph",
            McopConstants.ExchangeProviderCode => "Exchange Online",
            _ => providerCode
        };

    private void AddAudit(
        RequestScope scope,
        InventorySyncRun run,
        string correlationId,
        string eventType,
        string summary)
    {
        var payload = JsonSerializer.Serialize(
            new { run.Id, run.ProviderCode, run.Scope, run.Mode },
            JsonOptions);
        database.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            ActorId = scope.Actor.PlatformUserId,
            OccurredAt = clock.UtcNow,
            EventType = eventType,
            TargetType = "inventory.syncRun",
            TargetId = run.Id.ToString("D"),
            CorrelationId = correlationId,
            Classification = "internal",
            Summary = summary,
            PayloadJson = payload,
            PayloadHash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant()
        });
    }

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
    private sealed record RequestScope(ActorContext Actor, SessionData Session)
    {
        public Guid TenantId => Session.Tenant.Id;
    }
    private sealed record ProviderHealthState(IReadOnlyList<string> Diagnostics);
}
