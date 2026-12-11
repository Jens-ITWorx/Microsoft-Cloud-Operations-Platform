using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Mcop.Infrastructure;

public sealed class PlatformSetupService(
    McopDbContext database,
    IConfiguration configuration,
    IProviderRegistry providerRegistry,
    ICapabilityRefreshService capabilityRefresh,
    IClock clock)
{
    public static readonly Guid SetupStateId =
        DeterministicGuid.Create("mcop:platform:setup-state");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<SetupStatusDto> GetStatusAsync(CancellationToken cancellationToken)
    {
        var state = await GetRequiredStateAsync(cancellationToken);
        await EnsureLiveProviderFoundationAsync(state, cancellationToken);
        return await MapStatusAsync(state, cancellationToken);
    }

    public async Task<(SessionContextDto Session, Guid ActorId, Guid TenantId)> BootstrapAdminAsync(
        BootstrapAdminRequestDto request,
        string? suppliedBootstrapToken,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var state = await GetRequiredStateAsync(cancellationToken);
        if (state.State != "notBootstrapped")
        {
            throw Problem(
                409,
                "setup.alreadyBootstrapped",
                "Bootstrap is al voltooid",
                "De eenmalige bootstrapadministrator kan niet opnieuw worden aangemaakt.");
        }

        ValidateBootstrapToken(request.BootstrapToken ?? suppliedBootstrapToken);
        var email = NormalizeEmail(request.Email);
        var displayName = request.DisplayName?.Trim() ?? string.Empty;
        if (displayName.Length is < 2 or > 200)
        {
            throw Problem(400, "setup.displayNameInvalid", "Naam ongeldig", "Gebruik een naam van 2 tot 200 tekens.");
        }

        PlatformPasswordHasher.ValidateNewPassword(request.Password, email);
        var profile = NormalizeProfile(state.Profile);
        var tenantId = profile == "mock" ? McopConstants.MockTenantId : Guid.NewGuid();
        var actorId = profile == "mock" ? McopConstants.MockActorId : Guid.NewGuid();
        var now = clock.UtcNow;
        var tenant = new Tenant
        {
            Id = tenantId,
            ExternalTenantId = $"setup-pending-{tenantId:D}",
            DisplayName = "Configuratie wordt voltooid",
            PrimaryDomain = "setup.invalid",
            Environment = "sandbox",
            Mode = "read-only",
            Cloud = "public",
            CreatedAt = now,
            ConcurrencyVersion = 1
        };
        var roles = new[]
        {
            McopConstants.PlatformAdministratorRole,
            McopConstants.CloudAdministratorRole
        };
        var actor = new PlatformUser
        {
            Id = actorId,
            TenantId = tenantId,
            DisplayName = displayName,
            Email = email,
            DirectoryExternalId = profile == "mock"
                ? McopConstants.MockActorDirectoryExternalId
                : $"local-bootstrap:{actorId:D}",
            RolesJson = JsonSerializer.Serialize(roles, JsonOptions)
        };
        var credential = new LocalPlatformCredential
        {
            Id = Guid.NewGuid(),
            ActorId = actorId,
            NormalizedEmail = email.ToUpperInvariant(),
            PasswordHash = PlatformPasswordHasher.Hash(request.Password),
            FailedAttempts = 0,
            RecoveryOnly = true,
            CreatedAt = now,
            UpdatedAt = now
        };

        state.State = "adminCreated";
        state.AuthenticationMode = profile == "mock" ? "mock-local" : "local-recovery";
        state.TenantId = tenantId;
        state.BootstrapActorId = actorId;
        state.UpdatedAt = now;
        state.RowVersion++;

        database.Tenants.Add(tenant);
        database.PlatformUsers.Add(actor);
        database.TenantAccessGrants.Add(new TenantAccessGrant
        {
            Id = DeterministicGuid.Create($"mcop:tenant-grant:{actorId:D}:{tenantId:D}"),
            ActorId = actorId,
            TenantId = tenantId,
            Status = "active",
            DelegationModel = "direct",
            DomainScopesJson = JsonSerializer.Serialize(new[] { "tenant" }, JsonOptions),
            ActionScopesJson = JsonSerializer.Serialize(new[] { "read", "compare", "plan", "execute" }, JsonOptions),
            ResourceScopesJson = JsonSerializer.Serialize(new[] { "tenant" }, JsonOptions),
            RelationshipReference = $"direct:{tenantId:D}",
            CustomerApprovedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        });
        if (profile == "mock")
        {
            var waitingWorkers = await database.WorkerInstances
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            if (waitingWorkers.Count > 0
                && !await database.WorkerZones.AnyAsync(
                    item => item.Code == "public-control",
                    cancellationToken))
            {
                database.WorkerZones.Add(new WorkerZone
                {
                    Code = "public-control",
                    DisplayName = "Public cloud control plane",
                    ZoneType = "cloud",
                    Status = "healthy",
                    NetworkBoundary = "outbound-provider-api",
                    TrustPolicyJson = JsonSerializer.Serialize(
                        new
                        {
                            inboundDirectoryAccess = false,
                            workerChoosesTenant = false,
                            secretsInJobs = false,
                            verifiedAt = now
                        },
                        JsonOptions)
                });
            }
            foreach (var worker in waitingWorkers)
            {
                var operations = JsonSerializer.Deserialize<SupportedOperationDto[]>(
                        worker.OperationsJson,
                        JsonOptions)
                    ?? [];
                foreach (var provider in operations
                             .Select(item => item.Provider)
                             .Distinct(StringComparer.Ordinal))
                {
                    database.WorkerTenantAssignments.Add(new WorkerTenantAssignment
                    {
                        Id = DeterministicGuid.Create(
                            $"mcop:worker-assignment:{worker.WorkerId}:{tenantId:D}:{provider}"),
                        WorkerId = worker.WorkerId,
                        TenantId = tenantId,
                        ZoneCode = "public-control",
                        ProviderCode = provider,
                        OperationsJson = JsonSerializer.Serialize(
                            operations
                                .Where(item => item.Provider == provider)
                                .Select(item => item.Code)
                                .Distinct()
                                .ToArray(),
                            JsonOptions),
                        Active = true,
                        CreatedAt = now
                    });
                }
            }
        }
        database.LocalPlatformCredentials.Add(credential);
        database.AuditEvents.Add(Audit(
            tenantId,
            actorId,
            "SetupBootstrapAdministratorCreated",
            "platform.setup",
            SetupStateId.ToString("D"),
            correlationId,
            "De eenmalige bootstrapadministrator is aangemaakt.",
            new { authenticationMode = state.AuthenticationMode, profile },
            "high"));
        await database.SaveChangesAsync(cancellationToken);

        return (
            new SessionContextDto(
                new ActorDto(actor.Id, actor.DisplayName, actor.Email),
                MapTenant(tenant),
                roles,
                [],
                tenantId == McopConstants.MockTenantId),
            actorId,
            tenantId);
    }

    /// <summary>Leest de platformbrede instellingen uit de setupconfiguratie.</summary>
    public async Task<GeneralSettingsDto> GetGeneralSettingsAsync(
        ActorContext actor,
        CancellationToken cancellationToken)
    {
        EnsureSettingsReader(actor);
        var state = await RequiredConfiguredStateAsync(cancellationToken);
        return ReadGeneralSettings(state.ConfigurationJson);
    }

    /// <summary>
    /// Schrijft de platformbrede instellingen terug in dezelfde configuratie.
    /// <c>defaultMode</c> bepaalt uitsluitend waarmee een nieuwe sessie start; de
    /// actieve modus blijft de gecontroleerde keten via /context/mode, inclusief
    /// bevestiging en guardrails. Deze wijziging opent dus geen tweede pad naar
    /// een krachtigere modus.
    /// </summary>
    public async Task<GeneralSettingsDto> UpdateGeneralSettingsAsync(
        GeneralSettingsUpdateDto request,
        ActorContext actor,
        string correlationId,
        CancellationToken cancellationToken)
    {
        EnsurePlatformAdministrator(actor);
        var reason = (request.Reason ?? string.Empty).Trim();
        if (reason.Length is < 8 or > 500)
        {
            throw Problem(
                400,
                "settings.reasonRequired",
                "Reden vereist",
                "Een wijziging van platformbrede instellingen vereist een controleerbare reden van 8 tot 500 tekens.");
        }

        if (request.DefaultMode is not ("read-only" or "planning" or "change"))
        {
            throw Problem(
                400,
                "settings.defaultModeInvalid",
                "Ongeldige standaardmodus",
                "Gebruik read-only, planning of change.");
        }

        var locale = Requires(request.Locale, "settings.localeInvalid", "Ongeldige taalinstelling", 2, 35);
        var timezone = Requires(request.Timezone, "settings.timezoneInvalid", "Ongeldige tijdzone", 1, 100);
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timezone);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw Problem(
                400,
                "settings.timezoneInvalid",
                "Ongeldige tijdzone",
                "Gebruik een tijdzone-ID dat het platform kent.");
        }

        if (request.ExportRetentionMinutes is < 5 or > 1440)
        {
            throw Problem(
                400,
                "settings.exportRetentionInvalid",
                "Ongeldige exportbewaartijd",
                "Exportartefacten blijven tussen 5 en 1440 minuten beschikbaar.");
        }

        if (request.AuditRetentionDays is < 30 or > 3650)
        {
            throw Problem(
                400,
                "settings.auditRetentionInvalid",
                "Ongeldige auditbewaartijd",
                "Auditbewaring loopt van 30 tot 3650 dagen.");
        }

        var state = await RequiredConfiguredStateAsync(cancellationToken);
        var previous = ReadGeneralSettings(state.ConfigurationJson);
        var configuration = JsonNode.Parse(state.ConfigurationJson)?.AsObject()
            ?? new JsonObject();
        configuration["defaultMode"] = request.DefaultMode;
        configuration["language"] = locale;
        configuration["timeZone"] = timezone;
        configuration["exportRetentionMinutes"] = request.ExportRetentionMinutes;
        configuration["retentionDays"] = request.AuditRetentionDays;
        state.ConfigurationJson = configuration.ToJsonString(JsonOptions);
        state.UpdatedAt = clock.UtcNow;
        state.RowVersion++;
        database.AuditEvents.Add(Audit(
            state.TenantId!.Value,
            actor.PlatformUserId,
            "PlatformSettingsUpdated",
            "platform.settings",
            state.TenantId!.Value.ToString("D"),
            correlationId,
            "De platformbrede instellingen zijn gewijzigd; de actieve modus is hierdoor niet veranderd.",
            new
            {
                reason,
                previous,
                updated = new
                {
                    defaultMode = request.DefaultMode,
                    locale,
                    timezone,
                    exportRetentionMinutes = request.ExportRetentionMinutes,
                    auditRetentionDays = request.AuditRetentionDays
                }
            },
            "security"));
        await database.SaveChangesAsync(cancellationToken);
        return ReadGeneralSettings(state.ConfigurationJson);
    }

    /// <summary>
    /// Leest de synchronisatie-instellingen. De schedules komen rechtstreeks uit
    /// de operationele planning; deze endpoint dupliceert die niet.
    /// </summary>
    public async Task<SyncSettingsDto> GetSyncSettingsAsync(
        ActorContext actor,
        CancellationToken cancellationToken)
    {
        EnsureSettingsReader(actor);
        var state = await RequiredConfiguredStateAsync(cancellationToken);
        var schedules = await database.OperationalSchedules.AsNoTracking()
            .Where(item => item.TenantId == state.TenantId!.Value)
            .OrderBy(item => item.Name)
            .Select(item => new SyncScheduleSummaryDto(
                item.Id,
                item.Name,
                item.Status,
                item.Enabled,
                item.NextRunAt))
            .ToListAsync(cancellationToken);
        return new SyncSettingsDto(schedules, ReadFreshnessMinutes(state.ConfigurationJson));
    }

    /// <summary>
    /// Wijzigt het freshnessvenster. Schedules blijven bewust buiten deze
    /// endpoint: die hebben hun eigen keten met goedkeuring en onderhoudsvensters.
    /// </summary>
    public async Task<SyncSettingsDto> UpdateSyncSettingsAsync(
        SyncSettingsUpdateDto request,
        ActorContext actor,
        string correlationId,
        CancellationToken cancellationToken)
    {
        EnsurePlatformAdministrator(actor);
        var reason = (request.Reason ?? string.Empty).Trim();
        if (reason.Length is < 8 or > 500)
        {
            throw Problem(
                400,
                "settings.reasonRequired",
                "Reden vereist",
                "Een wijziging van synchronisatie-instellingen vereist een controleerbare reden van 8 tot 500 tekens.");
        }

        if (request.FreshnessMinutes is < 5 or > 1440)
        {
            throw Problem(
                400,
                "settings.freshnessInvalid",
                "Ongeldig freshnessvenster",
                "Een verzamelde projectie geldt tussen 5 en 1440 minuten als vers.");
        }

        var state = await RequiredConfiguredStateAsync(cancellationToken);
        var previous = ReadFreshnessMinutes(state.ConfigurationJson);
        var configuration = JsonNode.Parse(state.ConfigurationJson)?.AsObject() ?? new JsonObject();
        configuration["freshnessMinutes"] = request.FreshnessMinutes;
        state.ConfigurationJson = configuration.ToJsonString(JsonOptions);
        state.UpdatedAt = clock.UtcNow;
        state.RowVersion++;
        database.AuditEvents.Add(Audit(
            state.TenantId!.Value,
            actor.PlatformUserId,
            "SyncSettingsUpdated",
            "platform.settings",
            state.TenantId!.Value.ToString("D"),
            correlationId,
            "Het freshnessvenster is gewijzigd; bestaande projecties behouden hun vastgelegde geldigheid.",
            new { reason, previousFreshnessMinutes = previous, freshnessMinutes = request.FreshnessMinutes },
            "security"));
        await database.SaveChangesAsync(cancellationToken);
        return await GetSyncSettingsAsync(actor, cancellationToken);
    }

    private static int ReadFreshnessMinutes(string configurationJson) =>
        ReadInteger(SafeConfiguration(configurationJson), "freshnessMinutes")
            ?? EfMcopStore.DefaultFreshnessMinutes;

    private static JsonObject SafeConfiguration(string configurationJson)
    {
        try
        {
            return JsonNode.Parse(configurationJson)?.AsObject() ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private async Task<PlatformSetupState> RequiredConfiguredStateAsync(CancellationToken cancellationToken)
    {
        var state = await database.PlatformSetupStates.SingleOrDefaultAsync(cancellationToken);
        if (state?.TenantId is null)
        {
            throw Problem(
                409,
                "settings.notConfigured",
                "Platform nog niet geconfigureerd",
                "Rond eerst de tenantconfiguratie af.");
        }

        return state;
    }

    private static void EnsureSettingsReader(ActorContext actor)
    {
        if (!actor.Roles.Contains(McopConstants.PlatformAdministratorRole, StringComparer.Ordinal)
            && !actor.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal)
            && !actor.Roles.Contains(McopConstants.AuditorRole, StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "authorization.role",
                "Onvoldoende rechten",
                "Platformbrede instellingen zijn zichtbaar voor Platform Administrator, Cloud Administrator en Auditor.");
        }
    }

    private static GeneralSettingsDto ReadGeneralSettings(string configurationJson)
    {
        JsonObject configuration;
        try
        {
            configuration = JsonNode.Parse(configurationJson)?.AsObject() ?? new JsonObject();
        }
        catch (JsonException)
        {
            configuration = new JsonObject();
        }

        return new GeneralSettingsDto(
            ReadText(configuration, "defaultMode") ?? "read-only",
            ReadText(configuration, "language") ?? "nl-BE",
            ReadText(configuration, "timeZone") ?? "Europe/Brussels",
            ReadInteger(configuration, "exportRetentionMinutes") ?? DefaultExportRetentionMinutes,
            ReadInteger(configuration, "retentionDays") ?? 90);
    }

    /// <summary>
    /// Bewaartijd van exportartefacten wanneer niets is ingesteld. Bewust kort:
    /// een artefact bevat tenantgegevens en hoort niet langer te bestaan dan nodig.
    /// </summary>
    public const int DefaultExportRetentionMinutes = 15;

    private static string? ReadText(JsonObject configuration, string name) =>
        configuration.TryGetPropertyValue(name, out var node)
            && node is JsonValue value
            && value.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text)
                ? text
                : null;

    private static int? ReadInteger(JsonObject configuration, string name) =>
        configuration.TryGetPropertyValue(name, out var node)
            && node is JsonValue value
            && value.TryGetValue<int>(out var number)
                ? number
                : null;

    private static string Requires(string? value, string code, string title, int minimum, int maximum)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length < minimum || trimmed.Length > maximum)
        {
            throw Problem(400, code, title, $"Gebruik {minimum} tot {maximum} tekens.");
        }

        return trimmed;
    }

    public async Task<TenantContextDto> ConfigureTenantAsync(
        TenantProfileInputDto request,
        ActorContext actor,
        string correlationId,
        CancellationToken cancellationToken)
    {
        EnsurePlatformAdministrator(actor);
        var state = await GetRequiredStateAsync(cancellationToken);
        if (state.State is not ("adminCreated" or "tenantConfigured"))
        {
            throw Problem(
                409,
                "setup.tenantStepUnavailable",
                "Tenantstap niet beschikbaar",
                "Maak eerst de bootstrapadministrator aan of hervat de tenantstap.");
        }

        if (state.BootstrapActorId != actor.PlatformUserId || state.TenantId is null)
        {
            throw Problem(403, "setup.actorMismatch", "Setup geweigerd", "Alleen de bootstrapadministrator mag first-run voltooien.");
        }

        var externalTenantId = Required(request.ExternalTenantId, 3, 200, "tenant-ID");
        var displayName = Required(request.DisplayName, 2, 200, "tenantnaam");
        var primaryDomain = NormalizeDomain(request.PrimaryDomain);
        var environment = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (environment is not ("development" or "test" or "acceptance" or "sandbox" or "production"))
        {
            throw Problem(400, "setup.environmentInvalid", "Omgeving ongeldig", "Kies development, test, acceptance, sandbox of production.");
        }

        var cloud = string.IsNullOrWhiteSpace(request.Cloud) ? "public" : request.Cloud.Trim().ToLowerInvariant();
        if (cloud is not ("public" or "usgov" or "china"))
        {
            throw Problem(400, "setup.cloudInvalid", "Cloud ongeldig", "Kies public, usgov of china.");
        }

        var language = string.IsNullOrWhiteSpace(request.Language) ? "nl-BE" : request.Language.Trim();
        if (language is not ("nl-BE" or "nl-NL"))
        {
            throw Problem(400, "setup.languageInvalid", "Taal ongeldig", "De MVP ondersteunt Nederlands (België of Nederland).");
        }

        var timeZone = string.IsNullOrWhiteSpace(request.TimeZone) ? "Europe/Brussels" : request.TimeZone.Trim();
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        }
        catch (TimeZoneNotFoundException)
        {
            throw Problem(400, "setup.timeZoneInvalid", "Tijdzone ongeldig", "Gebruik een geldige IANA- of platformtijdzone.");
        }
        catch (InvalidTimeZoneException)
        {
            throw Problem(400, "setup.timeZoneInvalid", "Tijdzone ongeldig", "Gebruik een geldige IANA- of platformtijdzone.");
        }

        var publicUrl = NormalizePublicUrl(request.PublicUrl);
        var configuredPublicUrl = NormalizePublicUrl(null);
        if (!string.IsNullOrWhiteSpace(configuredPublicUrl)
            && !string.Equals(
                publicUrl,
                configuredPublicUrl,
                StringComparison.OrdinalIgnoreCase))
        {
            throw Problem(
                400,
                "setup.publicUrlMismatch",
                "Publieke URL wijkt af",
                "De first-run-URL moet exact overeenkomen met MCOP_PUBLIC_ORIGIN.");
        }
        var retentionDays = Math.Clamp(request.RetentionDays ?? 90, 30, 3650);
        var syncCadenceMinutes = Math.Clamp(request.SyncCadenceMinutes ?? 30, 5, 1440);
        if (!string.IsNullOrWhiteSpace(request.DefaultMode)
            && !string.Equals(request.DefaultMode, "read-only", StringComparison.Ordinal))
        {
            throw Problem(
                400,
                "setup.secureDefaultRequired",
                "Read-only is verplicht",
                "Een nieuwe installatie start altijd in read-onlymodus.");
        }

        var tenant = await database.Tenants.SingleAsync(
            item => item.Id == state.TenantId.Value,
            cancellationToken);
        tenant.ExternalTenantId = externalTenantId;
        tenant.DisplayName = displayName;
        tenant.PrimaryDomain = primaryDomain;
        tenant.Environment = environment;
        tenant.Mode = "read-only";
        tenant.Cloud = cloud;
        tenant.ConcurrencyVersion++;

        state.ConfigurationJson = JsonSerializer.Serialize(
            new
            {
                language,
                timeZone,
                publicUrl,
                defaultMode = "read-only",
                retentionDays,
                syncCadenceMinutes,
                guardrails = new
                {
                    currentAdministratorProtected = true,
                    breakGlassReviewRequired = true,
                    protectedProductionResources = true
                }
            },
            JsonOptions);
        state.State = "tenantConfigured";
        state.UpdatedAt = clock.UtcNow;
        state.RowVersion++;
        database.AuditEvents.Add(Audit(
            tenant.Id,
            actor.PlatformUserId,
            "SetupTenantConfigured",
            "platform.tenant",
            tenant.Id.ToString("D"),
            correlationId,
            "Het primaire tenantprofiel en de veilige defaults zijn geconfigureerd.",
            new
            {
                tenant.Environment,
                tenant.Cloud,
                mode = tenant.Mode,
                language,
                timeZone,
                retentionDays,
                syncCadenceMinutes
            },
            "high"));
        await EnsureLiveProviderFoundationAsync(state, cancellationToken);
        await database.SaveChangesAsync(cancellationToken);

        if (NormalizeProfile(state.Profile) == "mock")
        {
            await MockTenantSeeder.SeedAsync(
                database,
                configuration["MCOP_MOCK_SCENARIO"] ?? "healthy",
                cancellationToken);
            await capabilityRefresh.RefreshAsync(
                tenant.Id,
                actor.PlatformUserId,
                actor.Roles,
                tenant.Mode,
                cancellationToken);
        }

        return MapTenant(tenant);
    }

    private async Task EnsureLiveProviderFoundationAsync(
        PlatformSetupState state,
        CancellationToken cancellationToken)
    {
        if (NormalizeProfile(state.Profile) == "mock"
            || state.TenantId is null
            || state.State is not ("tenantConfigured" or "inventoryRunning" or "complete"))
        {
            return;
        }

        var tenantId = state.TenantId.Value;
        var existingProviderCodes = await database.ProviderConnections
            .Where(item => item.TenantId == tenantId)
            .Select(item => item.ProviderCode)
            .ToListAsync(cancellationToken);
        var existing = existingProviderCodes.ToHashSet(StringComparer.Ordinal);
        var now = clock.UtcNow;

        foreach (var definition in providerRegistry.Definitions.Where(item => !existing.Contains(item.Code)))
        {
            var authMode = definition.SupportsInteractiveConnect
                ? "delegated"
                : definition.Code == McopConstants.HybridAdProviderCode
                    ? "worker"
                    : "disabled";
            var diagnostic = definition.Code switch
            {
                McopConstants.MockProviderCode =>
                    "Mockprovider is uitgeschakeld in het live profiel.",
                McopConstants.HybridAdProviderCode =>
                    "Configureer een expliciet toegewezen read-only hybrid workerzone voor deze tenant.",
                _ =>
                    $"Start een expliciete delegated connectie voor {definition.DisplayName}."
            };
            database.ProviderConnections.Add(new ProviderConnection
            {
                Id = DeterministicGuid.Create(
                    $"mcop:provider-connection:{tenantId:D}:{definition.Code}"),
                TenantId = tenantId,
                ProviderCode = definition.Code,
                AuthMode = authMode,
                Status = "notConfigured",
                ConfigurationJson = JsonSerializer.Serialize(
                    new ProviderObservedState("not-configured", [], [], [], false),
                    JsonOptions),
                HealthJson = JsonSerializer.Serialize(
                    new { diagnostics = new[] { diagnostic } },
                    JsonOptions),
                ModuleOrApiVersionsJson = JsonSerializer.Serialize(
                    new { provider = definition.Version },
                    JsonOptions),
                LastHealthAt = now,
                LastSuccessAt = null,
                RowVersion = 1,
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        if (database.ChangeTracker.HasChanges())
        {
            await database.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<OperationReferenceDto> CompleteAsync(
        ActorContext actor,
        string correlationId,
        CancellationToken cancellationToken)
    {
        EnsurePlatformAdministrator(actor);
        var state = await GetRequiredStateAsync(cancellationToken);
        if (state.State == "complete" && state.InitialSyncRunId is { } completedRunId)
        {
            return new OperationReferenceDto(
                completedRunId,
                $"/api/v1/inventory/runs/{completedRunId:D}",
                correlationId);
        }

        if (state.State == "inventoryRunning" && state.InitialSyncRunId is { } activeRunId)
        {
            return new OperationReferenceDto(
                activeRunId,
                $"/api/v1/inventory/runs/{activeRunId:D}",
                correlationId);
        }

        if (state.State != "tenantConfigured"
            || state.TenantId is null
            || state.BootstrapActorId != actor.PlatformUserId)
        {
            throw Problem(409, "setup.notReady", "Setup niet gereed", "Voltooi eerst administrator, tenantprofiel en guardrails.");
        }

        var provider = NormalizeProfile(state.Profile) == "mock"
            ? McopConstants.GraphProviderCode
            : McopConstants.GraphProviderCode;
        var hasProvider = await database.ProviderConnections.AnyAsync(
            item => item.TenantId == state.TenantId.Value
                && item.ProviderCode == provider
                && item.Status != "notConfigured",
            cancellationToken);
        if (!hasProvider)
        {
            throw Problem(
                409,
                "setup.providerRequired",
                "Provider ontbreekt",
                "Configureer minimaal Microsoft Graph of kies Mock Lab voordat u first-run voltooit.");
        }

        var now = clock.UtcNow;
        var run = new InventorySyncRun
        {
            Id = Guid.NewGuid(),
            TenantId = state.TenantId.Value,
            ProviderCode = provider,
            Scope = McopConstants.DefaultInventoryScope,
            Mode = "full",
            Status = "queued",
            RequestedBy = actor.PlatformUserId,
            StartedAt = now,
            CountsJson = "{}",
            ErrorsJson = "[]",
            CorrelationId = correlationId,
            Attempt = 1
        };
        state.State = "inventoryRunning";
        state.InitialSyncRunId = run.Id;
        state.UpdatedAt = now;
        state.RowVersion++;
        database.InventorySyncRuns.Add(run);
        database.AuditEvents.Add(Audit(
            state.TenantId.Value,
            actor.PlatformUserId,
            "SetupInitialInventoryStarted",
            "inventory.syncRun",
            run.Id.ToString("D"),
            correlationId,
            "De first-run inventarisatie is gestart.",
            new { provider, scope = run.Scope, mode = run.Mode },
            "high"));
        await database.SaveChangesAsync(cancellationToken);
        return new OperationReferenceDto(run.Id, $"/api/v1/inventory/runs/{run.Id:D}", correlationId);
    }

    public async Task<PlatformUser?> ValidateLocalCredentialAsync(
        RecoveryLoginRequestDto request,
        CancellationToken cancellationToken)
    {
        var email = NormalizeEmail(request.Email);
        var credential = await database.LocalPlatformCredentials
            .AsNoTracking()
            .SingleOrDefaultAsync(
            item => item.NormalizedEmail == email.ToUpperInvariant(),
            cancellationToken);
        var now = clock.UtcNow;
        if (credential is null)
        {
            _ = PlatformPasswordHasher.Verify(
                request.Password,
                PlatformPasswordHasher.DummyHash);
            return null;
        }

        var passwordValid = PlatformPasswordHasher.Verify(
            request.Password,
            credential.PasswordHash);
        // Verifieer altijd de PBKDF om een timing-orakel tussen fout/juist te
        // vermijden, maar een actieve lockout blijft onvoorwaardelijk gelden.
        // Een juist geraden wachtwoord mag de 15-minutenbeveiliging niet
        // omzeilen of voortijdig wissen.
        if (credential.LockedUntil > now)
        {
            return null;
        }

        // De exact gelezen lockwaarde vormt een compare-and-swap-grens. Een
        // request dat de rij vóór een gelijktijdig ingestelde lock las, kan
        // die nieuwe lock daardoor nooit alsnog verhogen of wissen. Equality
        // is bovendien identiek vertaalbaar voor PostgreSQL en SQLite.
        var unlockedCredential = credential.LockedUntil is null
            ? database.LocalPlatformCredentials.Where(item =>
                item.Id == credential.Id && item.LockedUntil == null)
            : database.LocalPlatformCredentials.Where(item =>
                item.Id == credential.Id && item.LockedUntil == credential.LockedUntil);
        if (!passwordValid)
        {
            var lockUntil = now.AddMinutes(15);
            // Eén conditionele UPDATE laat de database iedere gelijktijdige
            // poging op dezelfde rij serialiseren. Daardoor kan geen enkele
            // read-modify-write een reeds vastgelegde mislukking overschrijven.
            // De expressies worden tegen de vóór-updatewaarde van de rij
            // geëvalueerd, zowel door PostgreSQL als door SQLite.
            await unlockedCredential.ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(
                        item => item.FailedAttempts,
                        item => item.FailedAttempts >= 4
                            ? 0
                            : item.FailedAttempts + 1)
                    .SetProperty(
                        item => item.LockedUntil,
                        item => item.FailedAttempts >= 4
                            ? lockUntil
                            : item.LockedUntil)
                    .SetProperty(item => item.UpdatedAt, now),
                cancellationToken);
            return null;
        }

        var authenticated = await unlockedCredential.ExecuteUpdateAsync(
            setters => setters
                .SetProperty(item => item.FailedAttempts, 0)
                .SetProperty(item => item.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(item => item.LastUsedAt, now)
                .SetProperty(item => item.UpdatedAt, now),
            cancellationToken);
        if (authenticated != 1)
        {
            return null;
        }

        return await database.PlatformUsers.AsNoTracking().SingleAsync(
            item => item.Id == credential.ActorId,
            cancellationToken);
    }

    public async Task<PlatformUser> ResolveOidcUserAsync(
        string tenantClaim,
        string objectClaim,
        string email,
        CancellationToken cancellationToken)
    {
        var state = await GetRequiredStateAsync(cancellationToken);
        if (state.State != "complete" || state.TenantId is null)
        {
            throw Problem(403, "auth.setupIncomplete", "Aanmelding geweigerd", "Voltooi first-run via de beveiligde bootstraproute.");
        }

        var tenant = await database.Tenants.AsNoTracking().SingleAsync(
            item => item.Id == state.TenantId.Value,
            cancellationToken);
        if (!string.Equals(tenant.ExternalTenantId, tenantClaim, StringComparison.OrdinalIgnoreCase))
        {
            throw Problem(403, "auth.wrongTenant", "Verkeerde tenant", "Het OIDC-token hoort niet bij de geconfigureerde tenant.");
        }

        var normalizedObjectId = NormalizeEntraObjectId(objectClaim);
        var normalizedEmail = NormalizeEmail(email);
        var now = clock.UtcNow;
        var configuredOperatorEmail = configuration[
            "MCOP_PLATFORM_OIDC_INITIAL_OPERATOR_EMAIL"];
        var user = await database.PlatformUsers.SingleOrDefaultAsync(
            item => item.TenantId == tenant.Id
                && item.DirectoryExternalId == normalizedObjectId,
            cancellationToken);
        if (user is null)
        {
            var emailAlreadyBound = await database.PlatformUsers.AsNoTracking().AnyAsync(
                item => item.TenantId == tenant.Id
                    && item.Email.ToUpper() == normalizedEmail.ToUpper(),
                cancellationToken);
            if (emailAlreadyBound)
            {
                throw Problem(
                    403,
                    "auth.identityMismatch",
                    "Entra-identiteit gewijzigd",
                    "Deze aanmelding komt niet overeen met de immutable Entra-objectidentiteit van de geprovisioneerde platformuser.");
            }

            if (string.IsNullOrWhiteSpace(configuredOperatorEmail)
                || !string.Equals(
                    NormalizeEmail(configuredOperatorEmail),
                    normalizedEmail,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw Problem(
                    403,
                    "auth.userNotProvisioned",
                    "Geen platformtoegang",
                    "Deze identiteit heeft geen expliciete platformrol.");
            }

            var displayName = Required(
                configuration["MCOP_PLATFORM_OIDC_INITIAL_OPERATOR_DISPLAY_NAME"],
                2,
                200,
                "OIDC-operatornaam");
            var roles = new[]
            {
                McopConstants.PlatformAdministratorRole,
                McopConstants.CloudAdministratorRole
            };
            user = new PlatformUser
            {
                Id = DeterministicGuid.Create(
                    $"mcop:platform-user:entra:{tenant.Id:D}:{normalizedObjectId}"),
                TenantId = tenant.Id,
                DisplayName = displayName,
                Email = normalizedEmail,
                DirectoryExternalId = normalizedObjectId,
                RolesJson = JsonSerializer.Serialize(roles, JsonOptions)
            };
            database.PlatformUsers.Add(user);
            database.TenantAccessGrants.Add(new TenantAccessGrant
            {
                Id = DeterministicGuid.Create(
                    $"mcop:tenant-grant:{user.Id:D}:{tenant.Id:D}"),
                ActorId = user.Id,
                TenantId = tenant.Id,
                Status = "active",
                DelegationModel = "direct",
                DomainScopesJson = JsonSerializer.Serialize(new[] { "tenant" }, JsonOptions),
                ActionScopesJson = JsonSerializer.Serialize(
                    new[] { "read", "compare", "plan", "execute" },
                    JsonOptions),
                ResourceScopesJson = JsonSerializer.Serialize(new[] { "tenant" }, JsonOptions),
                RelationshipReference = $"oidc-initial:{tenant.Id:D}",
                CustomerApprovedAt = now,
                CreatedAt = now,
                UpdatedAt = now
            });
            database.AuditEvents.Add(Audit(
                tenant.Id,
                state.BootstrapActorId,
                "PlatformOidcOperatorProvisioned",
                "platform.user",
                user.Id.ToString("D"),
                $"oidc-provision-{Guid.NewGuid():N}",
                "De expliciet geconfigureerde initiële OIDC-operator is tenantgebonden aangemaakt.",
                new
                {
                    authenticationMethod = "entra-oidc",
                    roles,
                    delegationModel = "direct"
                },
                "high"));
        }

        var legacyInitialOperatorRoles = new[] { McopConstants.CloudAdministratorRole };
        var legacyInitialOperator = RolesMatch(user.RolesJson, legacyInitialOperatorRoles)
            && !string.IsNullOrWhiteSpace(configuredOperatorEmail)
            && string.Equals(
                NormalizeEmail(configuredOperatorEmail),
                user.Email,
                StringComparison.OrdinalIgnoreCase);
        var initialOperatorGrant = legacyInitialOperator
            ? await database.TenantAccessGrants.AsNoTracking().SingleOrDefaultAsync(
                item => item.ActorId == user.Id
                    && item.TenantId == tenant.Id
                    && item.RelationshipReference == $"oidc-initial:{tenant.Id:D}",
                cancellationToken)
            : null;
        if (initialOperatorGrant is not null
            && string.Equals(initialOperatorGrant.Status, "active", StringComparison.Ordinal)
            && initialOperatorGrant.CustomerApprovedAt is not null
            && (initialOperatorGrant.ExpiresAt is null || initialOperatorGrant.ExpiresAt > now))
        {
            var upgradedRoles = new[]
            {
                McopConstants.PlatformAdministratorRole,
                McopConstants.CloudAdministratorRole
            };
            user.RolesJson = JsonSerializer.Serialize(upgradedRoles, JsonOptions);
            database.AuditEvents.Add(Audit(
                tenant.Id,
                user.Id,
                "PlatformOidcOperatorRolesUpgraded",
                "platform.user",
                user.Id.ToString("D"),
                $"oidc-role-compatibility-{Guid.NewGuid():N}",
                "De legacy initiële OIDC-operator is eenmalig naar de actuele beheerrollen gemigreerd.",
                new
                {
                    previousRoles = legacyInitialOperatorRoles,
                    roles = upgradedRoles,
                    reason = "initial-operator-upgrade-compatibility"
                },
                "high"));
        }

        if (!string.Equals(state.AuthenticationMode, "entra-oidc", StringComparison.Ordinal))
        {
            var previousAuthenticationMode = state.AuthenticationMode;
            state.AuthenticationMode = "entra-oidc";
            state.UpdatedAt = now;
            state.RowVersion++;
            database.AuditEvents.Add(Audit(
                tenant.Id,
                user.Id,
                "PlatformAuthenticationModeChanged",
                "platform.setup",
                state.Id.ToString("D"),
                $"oidc-activation-{Guid.NewGuid():N}",
                "Entra OIDC is na een geslaagde tenantgebonden login als dagelijkse platformauthenticatie geactiveerd.",
                new
                {
                    previousAuthenticationMode,
                    authenticationMode = state.AuthenticationMode
                },
                "high"));
        }
        await database.SaveChangesAsync(cancellationToken);
        return user;
    }

    public async Task<PlatformSessionRecord> CreateSessionAsync(
        PlatformUser user,
        string authenticationMethod,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        if (string.Equals(authenticationMethod, "demo", StringComparison.OrdinalIgnoreCase))
        {
            // Public demo sessions are intentionally short-lived and have no historical
            // compliance value. Opportunistic cleanup bounds the session table without a
            // separate maintenance dependency; active sessions are never removed.
            if (database.Database.ProviderName?.Contains(
                    "Sqlite",
                    StringComparison.OrdinalIgnoreCase) is true)
            {
                var demoSessions = await database.PlatformSessions
                    .Where(item => item.AuthenticationMethod == "demo")
                    .ToListAsync(cancellationToken);
                database.PlatformSessions.RemoveRange(demoSessions.Where(
                    item => item.RevokedAt is not null
                        || item.IdleExpiresAt <= now
                        || item.AbsoluteExpiresAt <= now));
            }
            else
            {
                await database.PlatformSessions
                    .Where(item => item.AuthenticationMethod == "demo"
                        && (item.RevokedAt != null
                            || item.IdleExpiresAt <= now
                            || item.AbsoluteExpiresAt <= now))
                    .ExecuteDeleteAsync(cancellationToken);
            }
        }
        var sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var session = new PlatformSessionRecord
        {
            Id = Guid.NewGuid(),
            ActorId = user.Id,
            TenantId = user.TenantId,
            AuthenticationMethod = authenticationMethod,
            SessionHash = Hash(sessionToken),
            CreatedAt = now,
            LastSeenAt = now,
            IdleExpiresAt = now.AddMinutes(30),
            AbsoluteExpiresAt = now.AddHours(12),
            TenantContextVersion = 1
        };
        database.PlatformSessions.Add(session);
        await database.SaveChangesAsync(cancellationToken);
        return session;
    }

    public async Task<bool> ValidateSessionAsync(
        Guid sessionId,
        Guid actorId,
        IReadOnlyCollection<string> claimedRoles,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var authorization = await (
                from session in database.PlatformSessions
                join user in database.PlatformUsers on session.ActorId equals user.Id
                join tenant in database.Tenants on session.TenantId equals tenant.Id
                join grant in database.TenantAccessGrants
                    on new { session.ActorId, session.TenantId }
                    equals new { grant.ActorId, grant.TenantId }
                where session.Id == sessionId && session.ActorId == actorId
                select new
                {
                    Session = session,
                    user.RolesJson,
                    TenantStatus = tenant.Status,
                    GrantStatus = grant.Status,
                    grant.CustomerApprovedAt,
                    GrantExpiresAt = grant.ExpiresAt
                })
            .SingleOrDefaultAsync(cancellationToken);
        if (authorization is null)
        {
            return false;
        }

        var valid = authorization.Session.RevokedAt is null
            && authorization.Session.IdleExpiresAt > now
            && authorization.Session.AbsoluteExpiresAt > now
            && string.Equals(authorization.TenantStatus, "active", StringComparison.Ordinal)
            && string.Equals(authorization.GrantStatus, "active", StringComparison.Ordinal)
            && authorization.CustomerApprovedAt is not null
            && (authorization.GrantExpiresAt is null || authorization.GrantExpiresAt > now)
            && RolesMatch(authorization.RolesJson, claimedRoles);
        if (!valid)
        {
            if (authorization.Session.RevokedAt is null)
            {
                authorization.Session.RevokedAt = now;
                await database.SaveChangesAsync(cancellationToken);
            }

            return false;
        }

        if (authorization.Session.LastSeenAt <= now.AddMinutes(-1))
        {
            authorization.Session.LastSeenAt = now;
            authorization.Session.IdleExpiresAt = now.AddMinutes(30);
            await database.SaveChangesAsync(cancellationToken);
        }

        return true;
    }

    public async Task RevokeSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var session = await database.PlatformSessions.SingleOrDefaultAsync(
            item => item.Id == sessionId,
            cancellationToken);
        if (session is not null && session.RevokedAt is null)
        {
            session.RevokedAt = clock.UtcNow;
            await database.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task TryFinalizeInitialSyncAsync(CancellationToken cancellationToken)
    {
        var state = await database.PlatformSetupStates.SingleOrDefaultAsync(
            item => item.Id == SetupStateId && item.State == "inventoryRunning",
            cancellationToken);
        if (state?.InitialSyncRunId is not { } runId || state.TenantId is null)
        {
            return;
        }

        var run = await database.InventorySyncRuns.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == runId && item.TenantId == state.TenantId.Value,
            cancellationToken);
        if (run?.Status is not ("succeeded" or "partiallySucceeded" or "failed" or "cancelled"))
        {
            return;
        }

        if (run.Status is "failed" or "cancelled")
        {
            state.State = "tenantConfigured";
            state.InitialSyncRunId = null;
            state.UpdatedAt = clock.UtcNow;
            state.RowVersion++;
            await database.SaveChangesAsync(cancellationToken);
            return;
        }

        state.State = "complete";
        state.CompletedAt = clock.UtcNow;
        state.UpdatedAt = state.CompletedAt.Value;
        state.RowVersion++;
        database.AuditEvents.Add(Audit(
            state.TenantId.Value,
            state.BootstrapActorId,
            "SetupCompleted",
            "platform.setup",
            state.Id.ToString("D"),
            run.CorrelationId,
            "First-run is voltooid en de installatie blijft standaard read-only.",
            new { initialSyncRunId = run.Id, result = run.Status, mode = "read-only" },
            "high"));
        await database.SaveChangesAsync(cancellationToken);
    }

    public static async Task EnsureSetupStateAsync(
        McopDbContext database,
        string profile,
        bool autoBootstrapMock,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var normalizedProfile = NormalizeProfile(profile);
        var existingState = await database.PlatformSetupStates.SingleOrDefaultAsync(
            cancellationToken);
        if (existingState is not null)
        {
            var stateTargetsDemo = existingState.TenantId == McopConstants.MockTenantId
                || existingState.TenantId == McopConstants.MockCustomerTenantId;
            var realTenantExists = normalizedProfile != "mock"
                && await database.Tenants.AsNoTracking().AnyAsync(
                    item => item.Id != McopConstants.MockTenantId
                        && item.Id != McopConstants.MockCustomerTenantId,
                    cancellationToken);
            if (normalizedProfile != "mock" && stateTargetsDemo && !realTenantExists)
            {
                // Older live builds could create setup_state after demo seeding and
                // accidentally mark the fictive tenant as a completed installation.
                // Recover only that unambiguous state; never rewrite a real tenant setup.
                existingState.State = "notBootstrapped";
                existingState.Profile = normalizedProfile;
                existingState.AuthenticationMode = "unconfigured";
                existingState.ConfigurationJson = "{}";
                existingState.TenantId = null;
                existingState.BootstrapActorId = null;
                existingState.InitialSyncRunId = null;
                existingState.CompletedAt = null;
                existingState.UpdatedAt = now;
                existingState.RowVersion++;
                await database.SaveChangesAsync(cancellationToken);
            }
            return;
        }

        var existingTenants = database.Tenants.AsNoTracking();
        if (normalizedProfile != "mock")
        {
            // De optionele publieke gastdemo is een zelfstandige, fictieve
            // leesomgeving en nooit bewijs dat de echte platform-first-run is
            // voltooid. Alleen een niet-demo tenant mag een bestaande live
            // installatie reconstrueren na een upgrade of state-recovery.
            existingTenants = existingTenants.Where(item =>
                item.Id != McopConstants.MockTenantId
                && item.Id != McopConstants.MockCustomerTenantId);
        }
        var existingTenant = (await existingTenants
                .ToListAsync(cancellationToken))
            .OrderBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .FirstOrDefault();
        var existingActor = existingTenant is null
            ? null
            : await database.PlatformUsers.AsNoTracking()
                .Where(item => item.TenantId == existingTenant.Id)
                .OrderBy(item => item.Id)
                .FirstOrDefaultAsync(cancellationToken);
        var completed = existingTenant is not null
            || (normalizedProfile == "mock" && autoBootstrapMock);
        database.PlatformSetupStates.Add(new PlatformSetupState
        {
            Id = SetupStateId,
            State = completed ? "complete" : "notBootstrapped",
            Profile = normalizedProfile,
            AuthenticationMode = completed && normalizedProfile == "mock"
                ? "mock-session"
                : completed
                    ? "configured"
                    : "unconfigured",
            ConfigurationJson = "{}",
            TenantId = existingTenant?.Id,
            BootstrapActorId = existingActor?.Id,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = completed ? now : null,
            RowVersion = 1
        });
        await database.SaveChangesAsync(cancellationToken);
    }

    private async Task<SetupStatusDto> MapStatusAsync(
        PlatformSetupState state,
        CancellationToken cancellationToken)
    {
        var completed = state.State switch
        {
            "notBootstrapped" => Array.Empty<string>(),
            "adminCreated" => ["deployment", "administrator"],
            "tenantConfigured" => ["deployment", "administrator", "tenant", "guardrails", "secure-defaults", "providers"],
            "inventoryRunning" => ["deployment", "administrator", "tenant", "guardrails", "secure-defaults", "providers"],
            "complete" => ["deployment", "administrator", "tenant", "guardrails", "secure-defaults", "providers", "inventory", "review"],
            _ => Array.Empty<string>()
        };
        var warnings = new List<string>();
        if (state.AuthenticationMode == "local-recovery")
        {
            warnings.Add("Tijdelijke lokale recovery-authenticatie is actief. Configureer Entra OIDC voor dagelijks gebruik.");
        }
        if (NormalizeProfile(state.Profile) == "mock")
        {
            warnings.Add("Mock Lab gebruikt uitsluitend fictieve data en voert geen live Microsoftwrites uit.");
        }

        if (state.State == "inventoryRunning" && state.InitialSyncRunId is { } runId)
        {
            var status = await database.InventorySyncRuns.AsNoTracking()
                .Where(item => item.Id == runId)
                .Select(item => item.Status)
                .SingleOrDefaultAsync(cancellationToken);
            if (status == "partiallySucceeded")
            {
                warnings.Add("De initiële inventarisatie is gedeeltelijk geslaagd; providerdiagnose blijft beschikbaar.");
            }
        }

        return new SetupStatusDto(
            state.State,
            state.State switch
            {
                "notBootstrapped" => "bootstrap-admin",
                "adminCreated" => "tenant",
                "tenantConfigured" => "review",
                "inventoryRunning" => "inventory",
                _ => null
            },
            state.Profile,
            state.AuthenticationMode,
            BootstrapTokenRequired(),
            PlatformOidcConfigured(),
            completed,
            warnings,
            state.State is "tenantConfigured" or "inventoryRunning" or "complete",
            state.InitialSyncRunId,
            DemoAvailable(configuration));
    }

    private async Task<PlatformSetupState> GetRequiredStateAsync(CancellationToken cancellationToken) =>
        await database.PlatformSetupStates.SingleAsync(
            item => item.Id == SetupStateId,
            cancellationToken);

    private void ValidateBootstrapToken(string? supplied)
    {
        if (!BootstrapTokenRequired())
        {
            return;
        }

        var path = configuration["MCOP_BOOTSTRAP_TOKEN_FILE"];
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw Problem(
                503,
                "setup.bootstrapTokenUnavailable",
                "Bootstrap is vergrendeld",
                "Mount een eenmalig bootstrap-tokenbestand voordat u een productieadministrator aanmaakt.");
        }

        var expected = File.ReadAllText(path).Trim();
        if (expected.Length < 32
            || string.IsNullOrWhiteSpace(supplied)
            || !FixedEquals(expected, supplied.Trim()))
        {
            throw Problem(403, "setup.bootstrapTokenInvalid", "Bootstrap geweigerd", "Het eenmalige bootstrap-token is ongeldig.");
        }
    }

    private bool BootstrapTokenRequired() =>
        NormalizeProfile(configuration["MCOP_PROFILE"] ?? "mock") != "mock"
        || (bool.TryParse(
                configuration["MCOP_REQUIRE_BOOTSTRAP_TOKEN"],
                out var configured)
            && configured);

    // Demo-toegang is beschikbaar op mock-profielinstanties, of expliciet ingeschakeld
    // op andere instanties via MCOP_ENABLE_DEMO. De demo draait uitsluitend op de
    // gesimuleerde Northwind-tenant en is losgekoppeld van echte tenantdata.
    public static bool DemoAvailable(IConfiguration configuration) =>
        NormalizeProfile(configuration["MCOP_PROFILE"] ?? "mock") == "mock"
        || (bool.TryParse(configuration["MCOP_ENABLE_DEMO"], out var enabled) && enabled);

    private bool PlatformOidcConfigured()
    {
        var tenantId = configuration["MCOP_PLATFORM_OIDC_TENANT_ID"];
        var clientId = configuration["MCOP_PLATFORM_OIDC_CLIENT_ID"];
        var secretFile = configuration["MCOP_PLATFORM_OIDC_CLIENT_SECRET_FILE"];
        return !string.IsNullOrWhiteSpace(tenantId)
            && !string.IsNullOrWhiteSpace(clientId)
            && !string.IsNullOrWhiteSpace(secretFile)
            && File.Exists(secretFile)
            && new FileInfo(secretFile).Length > 0;
    }

    private string? NormalizePublicUrl(string? value)
    {
        var configured = string.IsNullOrWhiteSpace(value)
            ? configuration["MCOP_PUBLIC_ORIGIN"]
            : value;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        if (!Uri.TryCreate(configured.Trim(), UriKind.Absolute, out var uri)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0)
        {
            throw Problem(400, "setup.publicUrlInvalid", "Publieke URL ongeldig", "Gebruik een absolute URL zonder credentials, query of fragment.");
        }

        var isMockLocal = NormalizeProfile(configuration["MCOP_PROFILE"] ?? "mock") == "mock"
            && uri.Scheme == Uri.UriSchemeHttp
            && (uri.Host is "localhost" or "127.0.0.1" or "::1");
        if (uri.Scheme != Uri.UriSchemeHttps && !isMockLocal)
        {
            throw Problem(400, "setup.httpsRequired", "HTTPS vereist", "Gebruik HTTPS buiten een lokale mockinstallatie.");
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static string NormalizeEmail(string value)
    {
        var normalized = value?.Trim() ?? string.Empty;
        try
        {
            var address = new MailAddress(normalized);
            if (!string.Equals(address.Address, normalized, StringComparison.OrdinalIgnoreCase)
                || normalized.Length > 320)
            {
                throw new FormatException();
            }
        }
        catch (FormatException)
        {
            throw Problem(400, "setup.emailInvalid", "E-mailadres ongeldig", "Gebruik een geldig e-mailadres.");
        }

        return normalized.ToLowerInvariant();
    }

    private static string NormalizeEntraObjectId(string value)
    {
        if (!Guid.TryParse(value?.Trim(), out var objectId) || objectId == Guid.Empty)
        {
            throw Problem(
                403,
                "auth.objectIdInvalid",
                "Entra-identiteit ongeldig",
                "De OIDC-token bevat geen geldige immutable Entra-objectidentiteit.");
        }

        return objectId.ToString("D");
    }

    private static bool RolesMatch(
        string rolesJson,
        IReadOnlyCollection<string> claimedRoles)
    {
        try
        {
            var persistedRoles = JsonSerializer.Deserialize<string[]>(rolesJson, JsonOptions);
            if (persistedRoles is null
                || persistedRoles.Any(string.IsNullOrWhiteSpace)
                || claimedRoles.Any(string.IsNullOrWhiteSpace))
            {
                return false;
            }

            var persisted = persistedRoles.ToHashSet(StringComparer.Ordinal);
            var claimed = claimedRoles.ToHashSet(StringComparer.Ordinal);
            return persisted.Count == persistedRoles.Length
                && claimed.Count == claimedRoles.Count
                && persisted.SetEquals(claimed);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string NormalizeDomain(string value)
    {
        var normalized = Required(value, 3, 253, "primair domein").ToLowerInvariant();
        if (normalized.Contains('/')
            || normalized.Contains(':')
            || normalized.StartsWith('.')
            || normalized.EndsWith('.')
            || !normalized.Contains('.'))
        {
            throw Problem(400, "setup.domainInvalid", "Domein ongeldig", "Gebruik een geldige DNS-domeinnaam.");
        }

        return normalized;
    }

    private static string Required(string? value, int minimum, int maximum, string label)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length < minimum || normalized.Length > maximum)
        {
            throw Problem(400, "setup.valueInvalid", "Configuratiewaarde ongeldig", $"{label} moet {minimum} tot {maximum} tekens bevatten.");
        }

        return normalized;
    }

    private static void EnsurePlatformAdministrator(ActorContext actor)
    {
        if (!actor.Roles.Contains(McopConstants.PlatformAdministratorRole, StringComparer.Ordinal))
        {
            throw Problem(403, "authorization.denied", "Geen toegang", "Alleen een Platform Administrator mag first-run configureren.");
        }
    }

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

    private static AuditEvent Audit(
        Guid tenantId,
        Guid? actorId,
        string eventType,
        string targetType,
        string targetId,
        string correlationId,
        string summary,
        object payload,
        string classification)
    {
        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = actorId,
            OccurredAt = DateTimeOffset.UtcNow,
            EventType = eventType,
            TargetType = targetType,
            TargetId = targetId,
            CorrelationId = correlationId,
            Classification = classification,
            Summary = summary,
            PayloadJson = payloadJson,
            PayloadHash = Hash(payloadJson)
        };
    }

    private static string NormalizeProfile(string value) =>
        string.Equals(value?.Trim(), "mock", StringComparison.OrdinalIgnoreCase) ? "mock" : "live";

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool FixedEquals(string left, string right) =>
        left.Length == right.Length
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(left),
            Encoding.UTF8.GetBytes(right));

    private static McopProblemException Problem(int status, string code, string title, string detail) =>
        new(status, code, title, detail);
}

public static class PlatformPasswordHasher
{
    private const int Iterations = 600_000;
    private const int SaltLength = 32;
    private const int HashLength = 64;
    public static readonly string DummyHash = Hash("not-a-real-password-value");

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            Iterations,
            HashAlgorithmName.SHA512,
            HashLength);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"pbkdf2-sha512${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    public static bool Verify(string password, string encoded)
    {
        var parts = encoded.Split('$');
        if (parts.Length != 4
            || parts[0] != "pbkdf2-sha512"
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations)
            || iterations < 100_000)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt,
                iterations,
                HashAlgorithmName.SHA512,
                expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static void ValidateNewPassword(string password, string email)
    {
        if (password is null
            || password.Length < 16
            || password.Length > 256
            || !password.Any(char.IsUpper)
            || !password.Any(char.IsLower)
            || !password.Any(char.IsDigit)
            || !password.Any(character => !char.IsLetterOrDigit(character))
            || password.Contains(email.Split('@')[0], StringComparison.OrdinalIgnoreCase))
        {
            throw new McopProblemException(
                400,
                "setup.passwordWeak",
                "Wachtwoord voldoet niet",
                "Gebruik 16 tot 256 tekens met hoofdletter, kleine letter, cijfer en symbool; neem de accountnaam niet op.");
        }
    }
}

public sealed class SetupCompletionWorker(
    IServiceScopeFactory scopeFactory,
    IHostedLoopLivenessRegistry liveness) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        liveness.Heartbeat(PlatformHostedLoops.SetupCompletion);
        while (!stoppingToken.IsCancellationRequested)
        {
            liveness.Heartbeat(PlatformHostedLoops.SetupCompletion);
            await using var scope = scopeFactory.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<PlatformSetupService>();
            await service.TryFinalizeInitialSyncAsync(stoppingToken);
            liveness.Heartbeat(PlatformHostedLoops.SetupCompletion);
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }
}
