using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public sealed class TenancyHybridService(
    McopDbContext database,
    IMcopStore coreStore,
    IActorContextAccessor actorAccessor,
    IClock clock,
    ICapabilityRefreshService capabilityRefresh)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlySet<string> AllowedEnvironments = new HashSet<string>(
        ["development", "test", "acceptance", "sandbox", "production"],
        StringComparer.Ordinal);

    public async Task<TenancyOverviewDto> GetOverviewAsync(
        CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(cancellationToken);
        var access = await LoadAccessAsync(scope.Actor.PlatformUserId, cancellationToken);
        var tenantIds = access.Select(item => item.Grant.TenantId).ToArray();
        var relationships = await database.DelegatedAdminRelationships
            .AsNoTracking()
            .Where(item => tenantIds.Contains(item.TenantId))
            .OrderBy(item => item.Model)
            .ToListAsync(cancellationToken);
        var assignments = await database.WorkerTenantAssignments
            .AsNoTracking()
            .Where(item => tenantIds.Contains(item.TenantId))
            .OrderBy(item => item.TenantId)
            .ThenBy(item => item.ZoneCode)
            .ToListAsync(cancellationToken);
        var zoneCodes = assignments.Select(item => item.ZoneCode).Distinct().ToArray();
        var zones = await database.WorkerZones
            .AsNoTracking()
            .Where(item => zoneCodes.Contains(item.Code))
            .ToDictionaryAsync(item => item.Code, cancellationToken);
        var hybrid = await LoadHybridAsync(scope.Session.TenantId, cancellationToken);
        var activeCloud = access.Single(item => item.Grant.TenantId == scope.Session.TenantId).Tenant.Cloud;

        return new TenancyOverviewDto(
            scope.Session.TenantId,
            scope.Session.TenantContextVersion,
            access.Select(item => MapAccess(item, scope.Session.TenantId)).ToArray(),
            relationships.Select(MapRelationship).ToArray(),
            SovereignCloudCatalog(activeCloud),
            assignments.Select(item => MapAssignment(item, zones[item.ZoneCode])).ToArray(),
            hybrid,
            [
                "De actieve tenant wordt server-side in de platformsessie bewaard.",
                "Platformrollen geven zonder actieve tenantgrant geen tenanttoegang.",
                "Provideridentiteiten, tokencaches, inventory, jobs en audit blijven tenantgebonden.",
                "Cross-tenant vergelijking bevat uitsluitend expliciet geselecteerde aggregaten.",
                "Hybrid directory is read-only; de worker kiest nooit zelf een tenant."
            ]);
    }

    public async Task<TenantContextDto> UpdateProfileAsync(
        TenantProfileUpdateDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(cancellationToken);
        if (string.Equals(
                scope.Actor.AuthenticationMethod,
                "demo",
                StringComparison.OrdinalIgnoreCase))
        {
            throw Problem(
                403,
                "demo.readOnly",
                "Demo is alleen-lezen",
                "Een gastdemo kan het tenantprofiel niet wijzigen.");
        }

        if (!scope.Actor.Roles.Contains(
                McopConstants.PlatformAdministratorRole,
                StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "authorization.platformAdministratorRequired",
                "Platformbeheerder vereist",
                "Alleen een Platform Administrator kan het tenantprofiel wijzigen.");
        }

        var session = await coreStore.GetSessionAsync(
            scope.Actor.PlatformUserId,
            cancellationToken);
        TenantGrantAuthorization.Require(session, "configuration", "execute");
        if (session.Tenant.Id != scope.Session.TenantId)
        {
            throw Problem(
                403,
                "tenancy.activeContextDenied",
                "Actieve tenantcontext geweigerd",
                "De actieve tenantcontext is tijdens de aanvraag gewijzigd.");
        }

        var displayName = request.DisplayName?.Trim() ?? string.Empty;
        if (displayName.Length is < 2 or > 200 || displayName.Any(char.IsControl))
        {
            throw Problem(
                400,
                "tenancy.displayNameInvalid",
                "Weergavenaam ongeldig",
                "Gebruik een weergavenaam van twee tot tweehonderd tekens zonder controletekens.");
        }

        var environment = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!AllowedEnvironments.Contains(environment))
        {
            throw Problem(
                400,
                "tenancy.environmentInvalid",
                "Omgeving ongeldig",
                "Kies ontwikkeling, test, acceptatie, sandbox of productie.");
        }

        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length is < 5 or > 500 || reason.Any(char.IsControl))
        {
            throw Problem(
                400,
                "tenancy.reasonInvalid",
                "Reden ongeldig",
                "Geef een reden van vijf tot vijfhonderd tekens zonder controletekens.");
        }

        if (request.ExpectedVersion < 1)
        {
            throw Problem(
                400,
                "tenancy.profileVersionInvalid",
                "Profielversie ongeldig",
                "Vernieuw het tenantprofiel en probeer opnieuw.");
        }

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var current = await database.Tenants
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == session.Tenant.Id && item.Status == "active",
                cancellationToken)
            ?? throw Problem(
                403,
                "tenancy.activeContextDenied",
                "Actieve tenantcontext geweigerd",
                "De actieve tenant is niet beschikbaar.");
        if (current.ConcurrencyVersion != request.ExpectedVersion)
        {
            throw ProfileConflict();
        }

        var affected = await database.Tenants
            .Where(item => item.Id == current.Id
                && item.Status == "active"
                && item.ConcurrencyVersion == request.ExpectedVersion)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.DisplayName, displayName)
                    .SetProperty(item => item.Environment, environment)
                    .SetProperty(
                        item => item.ConcurrencyVersion,
                        item => item.ConcurrencyVersion + 1),
                cancellationToken);
        if (affected != 1)
        {
            throw ProfileConflict();
        }

        var nextVersion = request.ExpectedVersion + 1;
        var payload = JsonSerializer.Serialize(
            new
            {
                before = new
                {
                    current.DisplayName,
                    current.Environment,
                    profileVersion = current.ConcurrencyVersion
                },
                after = new
                {
                    displayName,
                    environment,
                    profileVersion = nextVersion
                },
                reason
            },
            JsonOptions);
        database.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = current.Id,
            ActorId = scope.Actor.PlatformUserId,
            OccurredAt = clock.UtcNow,
            EventType = "tenant.profile.updated",
            TargetType = "tenant",
            TargetId = current.Id.ToString("D"),
            CorrelationId = correlationId,
            Classification = "administrative",
            Summary = $"Tenantprofiel gewijzigd naar {displayName} ({environment}).",
            PayloadJson = payload,
            PayloadHash = Hash(payload)
        });
        await database.SaveChangesAsync(cancellationToken);
        var updated = await database.Tenants
            .AsNoTracking()
            .SingleAsync(item => item.Id == current.Id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return MapTenant(updated);
    }

    public async Task<TenantSwitchResultDto> SwitchAsync(
        TenantSwitchRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(cancellationToken, trackedSession: true);
        var now = clock.UtcNow;
        var grant = await database.TenantAccessGrants
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.ActorId == scope.Actor.PlatformUserId
                    && item.TenantId == request.TenantId,
                cancellationToken);
        var target = await database.Tenants
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == request.TenantId, cancellationToken);
        if (grant is null
            || target is null
            || grant.Status != "active"
            || target.Status != "active"
            || grant.CustomerApprovedAt is null
            || grant.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            throw Problem(
                403,
                "tenancy.accessDenied",
                "Tenanttoegang geweigerd",
                "De actieve platformidentiteit heeft geen geldige, klantgoedgekeurde tenantgrant.");
        }

        var previousTenantId = scope.Session.TenantId;
        if (previousTenantId == target.Id)
        {
            return new TenantSwitchResultDto(
                previousTenantId,
                target.Id,
                scope.Session.TenantContextVersion,
                scope.Session.TenantSwitchedAt ?? now);
        }

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        scope.Session.TenantId = target.Id;
        scope.Session.TenantContextVersion++;
        scope.Session.TenantSwitchedAt = now;
        scope.Session.LastSeenAt = now;
        var payload = JsonSerializer.Serialize(
            new
            {
                previousTenantId,
                activeTenantId = target.Id,
                scope.Session.TenantContextVersion,
                grant.DelegationModel,
                relationshipVerified = grant.CustomerApprovedAt is not null
            },
            JsonOptions);
        database.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = target.Id,
            ActorId = scope.Actor.PlatformUserId,
            OccurredAt = now,
            EventType = "tenant.context.switched",
            TargetType = "tenant",
            TargetId = target.Id.ToString("D"),
            CorrelationId = correlationId,
            Classification = "administrative",
            Summary = $"Actieve tenantcontext gewijzigd naar {target.DisplayName}.",
            PayloadJson = payload,
            PayloadHash = Hash(payload)
        });
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await capabilityRefresh.RefreshAsync(
            target.Id,
            scope.Actor.PlatformUserId,
            scope.Actor.Roles,
            target.Mode,
            cancellationToken);
        return new TenantSwitchResultDto(
            previousTenantId,
            target.Id,
            scope.Session.TenantContextVersion,
            now);
    }

    public async Task<TenantComparisonDto> CompareAsync(
        TenantComparisonRequestDto request,
        CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(cancellationToken);
        var actor = scope.Actor;
        if (!actor.Roles.Any(role => role is McopConstants.CloudAdministratorRole
                or McopConstants.AuditorRole
                or McopConstants.PlatformAdministratorRole))
        {
            throw Problem(
                403,
                "tenancy.comparisonRoleRequired",
                "Vergelijking geweigerd",
                "Een expliciete beheer- of auditorrol is vereist.");
        }

        var requested = request.TenantIds.Distinct().ToArray();
        if (requested.Length is < 2 or > 20)
        {
            throw Problem(
                400,
                "tenancy.comparisonSelectionInvalid",
                "Ongeldige tenantselectie",
                "Selecteer twee tot twintig unieke tenants.");
        }

        var access = await LoadAccessAsync(actor.PlatformUserId, cancellationToken);
        var selected = access.Where(item =>
                requested.Contains(item.Grant.TenantId)
                && Deserialize(item.Grant.ActionScopesJson).Contains(
                    "compare",
                    StringComparer.Ordinal))
            .ToArray();
        if (selected.Length != requested.Length)
        {
            throw Problem(
                403,
                "tenancy.comparisonAccessDenied",
                "Vergelijking geweigerd",
                "Elke geselecteerde tenant vereist een geldige tenantgrant met compare-scope; onbekende tenants en ontbrekende scopes worden niet onderscheiden.");
        }

        var rows = new List<TenantComparisonRowDto>();
        foreach (var item in selected.OrderBy(item => item.Tenant.DisplayName))
        {
            var tenantId = item.Tenant.Id;
            var managed = await database.ManagedObjects.AsNoTracking()
                .Where(row => row.TenantId == tenantId && row.DeletedAt == null)
                .Select(row => row.CollectedAt)
                .ToListAsync(cancellationToken);
            rows.Add(new TenantComparisonRowDto(
                tenantId,
                item.Tenant.DisplayName,
                item.Tenant.Cloud,
                item.Tenant.Mode,
                item.Grant.DelegationModel,
                managed.Count,
                await database.Findings.CountAsync(
                    row => row.TenantId == tenantId && row.Status != "resolved",
                    cancellationToken),
                await database.Jobs.CountAsync(
                    row => row.TenantId == tenantId
                        && (row.Status == "queued" || row.Status == "leased" || row.Status == "running"),
                    cancellationToken),
                await database.ProviderConnections.CountAsync(
                    row => row.TenantId == tenantId
                        && row.Status != "connected",
                    cancellationToken),
                managed.Count == 0 ? null : managed.Max()));
        }

        return new TenantComparisonDto(
            rows,
            clock.UtcNow,
            "aggregate-only",
            [
                "Geen objectlijsten, zoekresultaten of providerpayloads worden cross-tenant samengevoegd.",
                "Resultaten zijn cached control-plane aggregaten en geen live Microsoft-write of live permission proof."
            ]);
    }

    private async Task<RequestScope> ResolveScopeAsync(
        CancellationToken cancellationToken,
        bool trackedSession = false)
    {
        var actor = actorAccessor.Current;
        if (actor.PlatformSessionId is not { } sessionId)
        {
            throw Problem(
                401,
                "tenancy.sessionRequired",
                "Platformsessie vereist",
                "Meld opnieuw aan om een server-side tenantcontext te verkrijgen.");
        }

        var query = trackedSession
            ? database.PlatformSessions.AsQueryable()
            : database.PlatformSessions.AsNoTracking();
        var session = await query.SingleOrDefaultAsync(
            item => item.Id == sessionId
                && item.ActorId == actor.PlatformUserId
                && item.RevokedAt == null,
            cancellationToken)
            ?? throw Problem(
                401,
                "tenancy.sessionInvalid",
                "Platformsessie ongeldig",
                "Meld opnieuw aan.");
        var access = await LoadAccessAsync(actor.PlatformUserId, cancellationToken);
        if (access.All(item => item.Grant.TenantId != session.TenantId))
        {
            throw Problem(
                403,
                "tenancy.activeContextDenied",
                "Actieve tenantcontext geweigerd",
                "De actieve tenantgrant is verlopen of ingetrokken.");
        }

        return new RequestScope(actor, session);
    }

    private async Task<IReadOnlyList<AccessRow>> LoadAccessAsync(
        Guid actorId,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var grants = (await database.TenantAccessGrants
                .AsNoTracking()
                .Where(item => item.ActorId == actorId && item.Status == "active")
                .ToListAsync(cancellationToken))
            .Where(item => item.CustomerApprovedAt is not null
                && (item.ExpiresAt is null || item.ExpiresAt > now))
            .ToArray();
        var tenantIds = grants.Select(item => item.TenantId).ToArray();
        var tenants = await database.Tenants
            .AsNoTracking()
            .Where(item => tenantIds.Contains(item.Id) && item.Status == "active")
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        return grants
            .Where(item => tenants.ContainsKey(item.TenantId))
            .Select(item => new AccessRow(item, tenants[item.TenantId]))
            .OrderBy(item => item.Tenant.DisplayName)
            .ToArray();
    }

    private async Task<HybridDirectoryProfileDto?> LoadHybridAsync(
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var profile = await database.HybridDirectoryProfiles
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.TenantId == tenantId, cancellationToken);
        if (profile is null)
        {
            return null;
        }

        var objects = await database.ManagedObjects
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId
                && item.ProviderCode == McopConstants.HybridAdProviderCode
                && item.DeletedAt == null)
            .OrderBy(item => item.DisplayName)
            .Select(item => new HybridDirectoryObjectDto(
                item.Id,
                item.ExternalId,
                item.ObjectType,
                item.DisplayName,
                item.CanonicalName,
                item.SourceOfAuthority,
                item.Status,
                item.CollectedAt,
                item.FreshUntil))
            .ToListAsync(cancellationToken);
        return new HybridDirectoryProfileDto(
            tenantId,
            profile.WorkerZoneCode,
            profile.ForestName,
            profile.DomainName,
            profile.ConnectorType,
            profile.Status,
            profile.LastSuccessfulSyncAt,
            Deserialize(profile.DiagnosticsJson),
            objects);
    }

    private static TenantAccessDto MapAccess(AccessRow row, Guid activeTenantId) =>
        new(
            row.Tenant.Id,
            row.Tenant.DisplayName,
            row.Tenant.PrimaryDomain,
            row.Tenant.Environment,
            row.Tenant.Mode,
            row.Tenant.Cloud,
            row.Tenant.Status,
            row.Grant.DelegationModel,
            Deserialize(row.Grant.DomainScopesJson),
            Deserialize(row.Grant.ActionScopesJson),
            Deserialize(row.Grant.ResourceScopesJson),
            row.Grant.ExpiresAt,
            row.Tenant.Id == activeTenantId,
            row.Tenant.ConcurrencyVersion);

    private static TenantContextDto MapTenant(Tenant tenant) =>
        new(
            tenant.Id,
            tenant.ExternalTenantId,
            tenant.DisplayName,
            tenant.PrimaryDomain,
            tenant.Environment,
            tenant.Mode,
            null,
            tenant.Cloud);

    private static DelegatedAdminRelationshipDto MapRelationship(
        DelegatedAdminRelationship item) =>
        new(
            item.TenantId,
            item.Model,
            item.Status,
            Deserialize(item.RoleScopesJson),
            Deserialize(item.ResourceScopesJson),
            item.CustomerApprovedAt,
            item.ExpiresAt,
            item.LastVerifiedAt);

    private static WorkerTenantAssignmentDto MapAssignment(
        WorkerTenantAssignment item,
        WorkerZone zone) =>
        new(
            item.WorkerId,
            item.TenantId,
            zone.Code,
            zone.DisplayName,
            zone.ZoneType,
            zone.Status,
            zone.NetworkBoundary,
            item.ProviderCode,
            Deserialize(item.OperationsJson),
            item.Active);

    private static IReadOnlyList<SovereignCloudEndpointDto> SovereignCloudCatalog(
        string activeCloud) =>
        [
            Cloud(
                "public",
                "https://login.microsoftonline.com",
                "https://graph.microsoft.com",
                "https://management.azure.com",
                activeCloud),
            Cloud(
                "usGovernment",
                "https://login.microsoftonline.us",
                "https://graph.microsoft.us",
                "https://management.usgovcloudapi.net",
                activeCloud),
            Cloud(
                "usGovernmentDoD",
                "https://login.microsoftonline.us",
                "https://dod-graph.microsoft.us",
                "https://management.usgovcloudapi.net",
                activeCloud),
            Cloud(
                "china",
                "https://login.chinacloudapi.cn",
                "https://microsoftgraph.chinacloudapi.cn",
                "https://management.chinacloudapi.cn",
                activeCloud)
        ];

    private static SovereignCloudEndpointDto Cloud(
        string cloud,
        string authority,
        string graph,
        string arm,
        string activeCloud) =>
        new(cloud, authority, graph, arm, cloud == activeCloud, false);

    private static IReadOnlyList<string> Deserialize(string json) =>
        JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static McopProblemException ProfileConflict() =>
        Problem(
            409,
            "tenancy.profileChanged",
            "Tenantprofiel gewijzigd",
            "Het tenantprofiel is intussen gewijzigd. Vernieuw de pagina en probeer opnieuw.");

    private static McopProblemException Problem(
        int status,
        string code,
        string title,
        string detail) =>
        new(status, code, title, detail);

    private sealed record RequestScope(ActorContext Actor, PlatformSessionRecord Session);
    private sealed record AccessRow(TenantAccessGrant Grant, Tenant Tenant);
}
