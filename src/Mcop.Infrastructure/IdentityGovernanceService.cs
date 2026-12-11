using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public sealed class IdentityGovernanceService(
    McopDbContext database,
    IActorContextAccessor actorAccessor,
    IMcopStore coreStore,
    IClock clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, SectionDefinition> Sections =
        new Dictionary<string, SectionDefinition>(StringComparer.Ordinal)
        {
            ["roles"] = new(
                "Directoryrollen",
                "entra.roles.read",
                [McopConstants.DirectoryRoleDefinitionsInventoryScope],
                ["identity.directoryRole"]),
            ["pim"] = new(
                "PIM active en eligible",
                "entra.pim.read",
                [
                    McopConstants.DirectoryRoleAssignmentsInventoryScope,
                    McopConstants.DirectoryRoleEligibilitiesInventoryScope
                ],
                ["identity.roleAssignment", "identity.roleEligibility"]),
            ["authentication"] = new(
                "Authentication methods",
                "entra.authMethods.read",
                [McopConstants.AuthenticationMethodsInventoryScope],
                ["identity.authenticationRegistration"]),
            ["guests"] = new(
                "Guests",
                "entra.guests.read",
                [McopConstants.GuestsInventoryScope],
                ["identity.guest"]),
            ["conditionalAccess"] = new(
                "Conditional Access",
                "entra.conditionalAccess.read",
                [McopConstants.ConditionalAccessInventoryScope],
                ["identity.conditionalAccessPolicy"]),
            ["accessReviews"] = new(
                "Access reviews",
                "entra.accessReviews.read",
                [McopConstants.AccessReviewsInventoryScope],
                ["identity.accessReview"]),
            ["applications"] = new(
                "App registrations en enterprise applications",
                "application.read",
                [
                    McopConstants.ApplicationsInventoryScope,
                    McopConstants.ServicePrincipalsInventoryScope
                ],
                ["identity.application", "identity.servicePrincipal"]),
            ["consents"] = new(
                "Consent grants",
                "application.consent.read",
                [
                    McopConstants.ConsentGrantsInventoryScope,
                    McopConstants.ServicePrincipalsInventoryScope
                ],
                ["identity.delegatedConsentGrant", "identity.applicationConsentGrant"]),
            ["credentials"] = new(
                "Credential lifecycle",
                "application.credentials.read",
                [McopConstants.ApplicationsInventoryScope],
                ["identity.applicationCredential"])
        };

    public async Task<IdentityGovernanceSnapshotDto> GetSnapshotAsync(
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        var objectTypes = Sections.Values
            .SelectMany(item => item.ObjectTypes)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var inventoryScopes = Sections.Values
            .SelectMany(item => item.InventoryScopes)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        // Inventory workers publish object pages before terminalizing the run. Read run state first so
        // a terminal status can never be paired with object state from before that final publication.
        var runs = await PortableQuery.LatestAsync(
            database.Database,
            database.InventorySyncRuns.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId
                    && item.ProviderCode == McopConstants.GraphProviderCode
                    && inventoryScopes.Contains(item.Scope)),
            item => item.StartedAt,
            100,
            cancellationToken);
        var objects = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ProviderCode == McopConstants.GraphProviderCode
                && objectTypes.Contains(item.ObjectType)
                && item.DeletedAt == null)
            .OrderBy(item => item.ObjectType)
            .ThenBy(item => item.DisplayName)
            .ToListAsync(cancellationToken);
        var capabilities = await database.Capabilities.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ActorId == scope.Actor.PlatformUserId)
            .ToDictionaryAsync(item => item.Code, StringComparer.Ordinal, cancellationToken);
        var provider = await database.ProviderConnections.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == scope.TenantId
                    && item.ProviderCode == McopConstants.GraphProviderCode,
                cancellationToken);
        var now = clock.UtcNow;
        var sections = Sections.Select(entry =>
        {
            var definition = entry.Value;
            var sectionObjects = objects
                .Where(item => definition.ObjectTypes.Contains(item.ObjectType, StringComparer.Ordinal))
                .ToArray();
            var sectionRuns = runs
                .Where(item => definition.InventoryScopes.Contains(item.Scope, StringComparer.Ordinal))
                .Take(12)
                .ToArray();
            capabilities.TryGetValue(definition.CapabilityCode, out var capability);
            var fallbackAvailability = provider?.Status == "connected" ? "unavailable" : "readOnly";
            var fallbackExplanation = provider is null
                ? "Microsoft Graph is niet geconfigureerd."
                : "Capability evidence is nog niet vernieuwd.";
            return new IdentityGovernanceSectionDto(
                entry.Key,
                definition.DisplayName,
                definition.CapabilityCode,
                capability?.Availability ?? fallbackAvailability,
                capability?.ReasonCode ?? "capabilityNotEvaluated",
                capability?.Explanation ?? fallbackExplanation,
                Deserialize<string[]>(capability?.RequiredConditionsJson) ?? [],
                sectionObjects.Select(MapItem).ToArray(),
                sectionRuns.Select(MapRun).ToArray(),
                SectionFreshness(sectionObjects, sectionRuns, now));
        }).ToArray();

        return new IdentityGovernanceSnapshotDto(
            provider?.Status ?? "notConfigured",
            provider?.LastHealthAt,
            ProviderDiagnostics(provider?.HealthJson),
            sections,
            now);
    }

    public async Task<IdentityGovernanceSyncBatchDto> StartSyncAsync(
        IdentityGovernanceSyncRequestDto request,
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
                "identityGovernance.sectionInvalid",
                "Onbekende governancesectie",
                $"Sectie {invalid} is niet allowlisted.");
        }
        foreach (var section in selected)
        {
            foreach (var objectType in Sections[section].ObjectTypes)
            {
                TenantGrantAuthorization.RequireObject(scope.Session, objectType, "execute");
            }
        }

        var connection = await database.ProviderConnections.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == scope.TenantId
                    && item.ProviderCode == McopConstants.GraphProviderCode,
                cancellationToken)
            ?? throw Problem(
                409,
                "identityGovernance.providerNotConfigured",
                "Graph niet geconfigureerd",
                "Configureer eerst een expliciete Microsoft Graph-providerverbinding.");
        if (connection.Status is "notConfigured" or "disabled" or "reauthenticationRequired")
        {
            throw Problem(
                409,
                "identityGovernance.providerNotReady",
                "Graph niet gereed",
                "Reconnect of herstel Microsoft Graph voordat een verse inventory wordt gestart.");
        }

        var requestedScopes = selected
            .SelectMany(section => Sections[section].InventoryScopes)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var active = await database.InventorySyncRuns.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ProviderCode == McopConstants.GraphProviderCode
                && requestedScopes.Contains(item.Scope)
                && (item.Status == "queued"
                    || item.Status == "running"
                    || item.Status == "cancelRequested"))
            .ToListAsync(cancellationToken);
        var skipped = active.Select(item => item.Scope).Distinct(StringComparer.Ordinal).ToArray();
        var references = active.Select(item =>
            new OperationReferenceDto(
                item.Id,
                $"/api/v1/sync-runs/{item.Id:D}",
                item.CorrelationId)).ToList();
        var now = clock.UtcNow;
        foreach (var inventoryScope in requestedScopes.Except(skipped, StringComparer.Ordinal))
        {
            var run = new InventorySyncRun
            {
                Id = Guid.NewGuid(),
                TenantId = scope.TenantId,
                ProviderCode = McopConstants.GraphProviderCode,
                Scope = inventoryScope,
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
                "IdentityGovernanceInventoryStarted",
                "Een read-only identity governance inventoryrun is queued.");
            references.Add(new OperationReferenceDto(
                run.Id,
                $"/api/v1/sync-runs/{run.Id:D}",
                correlationId));
        }

        await database.SaveChangesAsync(cancellationToken);
        return new IdentityGovernanceSyncBatchDto(references, skipped);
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
                "Identity governance vereist Cloud Administrator, Security Administrator, Platform Administrator of Auditor.");
        }

        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "identity", "read");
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
                "Auditor mag governance-inventory lezen maar niet vernieuwen.");
        }
        TenantGrantAuthorization.Require(scope.Session, "identity", "execute");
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
        DateTimeOffset now)
    {
        if (items.Count > 0)
        {
            var collectedAt = items.Max(item => item.CollectedAt);
            var freshUntil = items.Min(item => item.FreshUntil);
            return new FreshnessDto(
                freshUntil > now ? "recent" : "stale",
                collectedAt,
                freshUntil,
                McopConstants.GraphProviderCode);
        }

        var latest = runs.OrderByDescending(item => item.StartedAt).FirstOrDefault();
        return new FreshnessDto(
            "unknown",
            latest?.CompletedAt,
            latest?.CompletedAt?.AddMinutes(30),
            McopConstants.GraphProviderCode);
    }

    private static IReadOnlyList<string> ProviderDiagnostics(string? json)
    {
        var value = Deserialize<ProviderHealthState>(json);
        return value?.Diagnostics ?? [];
    }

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
            PayloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant()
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
        string CapabilityCode,
        IReadOnlyList<string> InventoryScopes,
        IReadOnlyList<string> ObjectTypes);

    private sealed record RequestScope(ActorContext Actor, SessionData Session)
    {
        public Guid TenantId => Session.Tenant.Id;
    }
    private sealed record ProviderHealthState(IReadOnlyList<string> Diagnostics);
}
