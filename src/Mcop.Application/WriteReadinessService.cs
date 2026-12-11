using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class WriteReadinessService(
    IMcopStore coreStore,
    IProviderFoundationStore providerStore,
    ILiveWriteControlReader controlReader,
    IActorContextAccessor actorAccessor,
    IClock clock) : IWriteReadinessService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly IReadOnlyDictionary<string, ActionRequirement> Requirements =
        new Dictionary<string, ActionRequirement>(StringComparer.Ordinal)
        {
            [McopConstants.DisableUserActionCode] = new(McopConstants.GraphProviderCode, McopConstants.DisableUserCapability),
            [McopConstants.EnableUserActionCode] = new(McopConstants.GraphProviderCode, "user.enable"),
            [McopConstants.RevokeSessionsActionCode] = new(McopConstants.GraphProviderCode, "user.revokeSessions"),
            [McopConstants.SetUsageLocationActionCode] = new(McopConstants.GraphProviderCode, "user.profile.manage"),
            [McopConstants.AddGroupMemberActionCode] = new(McopConstants.GraphProviderCode, "group.member.manage"),
            [McopConstants.RemoveGroupMemberActionCode] = new(McopConstants.GraphProviderCode, "group.member.manage"),
            [McopConstants.AssignLicenseActionCode] = new(McopConstants.GraphProviderCode, McopConstants.LicenseAssignCapability),
            [McopConstants.RemoveLicenseActionCode] = new(McopConstants.GraphProviderCode, McopConstants.LicenseAssignCapability),
            ["ACT-MBX-001"] = new(McopConstants.ExchangeProviderCode, McopConstants.MailboxDelegationManageCapability),
            ["ACT-MBX-002"] = new(McopConstants.ExchangeProviderCode, McopConstants.MailboxDelegationManageCapability),
            ["ACT-MBX-003"] = new(McopConstants.ExchangeProviderCode, McopConstants.MailboxDelegationManageCapability),
            ["ACT-MBX-004"] = new(McopConstants.ExchangeProviderCode, McopConstants.MailboxDelegationManageCapability),
            ["ACT-MBX-005"] = new(McopConstants.ExchangeProviderCode, McopConstants.MailboxDelegationManageCapability),
            ["ACT-MBX-006"] = new(McopConstants.ExchangeProviderCode, McopConstants.MailboxDelegationManageCapability),
            ["ACT-MBX-007"] = new(McopConstants.ExchangeProviderCode, McopConstants.MailboxAliasManageCapability),
            ["ACT-MBX-008"] = new(McopConstants.ExchangeProviderCode, McopConstants.MailboxAliasManageCapability),
            ["ACT-MBX-009"] = new(McopConstants.ExchangeProviderCode, McopConstants.MailboxForwardingManageCapability),
            [McopConstants.StartAzureVmActionCode] = new(McopConstants.AzureProviderCode, McopConstants.AzureVmOperateCapability),
            [McopConstants.DeallocateAzureVmActionCode] = new(McopConstants.AzureProviderCode, McopConstants.AzureVmOperateCapability),
            [McopConstants.RestartAzureVmActionCode] = new(McopConstants.AzureProviderCode, McopConstants.AzureVmOperateCapability)
        };

    public async Task<WriteReadinessDto> GetAsync(CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        EnsureAdministrator(actor);
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var control = await controlReader.ReadAsync(cancellationToken);
        var actionScopes = await providerStore.GetTenantActionScopesAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            cancellationToken);
        var executeScope = actionScopes.Contains("execute", StringComparer.Ordinal);
        var tenantMatches = TenantMatches(control, session.Tenant);
        var windowStatus = WindowStatus(control);
        var authorizations = control.Allowlist
            .Select(item => MapAuthorization(item, session.Capabilities))
            .OrderBy(item => item.ActionCode, StringComparer.Ordinal)
            .ThenBy(item => item.TargetName, StringComparer.Ordinal)
            .ToArray();
        var checks = BuildChecks(
            control,
            session.Tenant,
            executeScope,
            tenantMatches,
            windowStatus,
            authorizations);
        var executionReady = control.EnforcementEnabled
            && control.Configured
            && control.Status == "approved"
            && tenantMatches
            && !control.ReadOnly
            && control.WritesAuthorized
            && executeScope
            && session.Tenant.Mode == "change"
            && windowStatus == "active"
            && authorizations.Length > 0
            && authorizations.All(item =>
                item.CapabilityAvailability == "available"
                && item.BeforeStateHashConfigured);
        var planningReady = control.EnforcementEnabled
            && control.Configured
            && tenantMatches
            && control.Allowlist.Count > 0;

        return new WriteReadinessDto(
            control.EnforcementEnabled
                ? executionReady
                    ? "ready"
                    : planningReady
                        ? "planning"
                        : "blocked"
                : "mock",
            control.EnforcementEnabled ? "live" : "mock",
            session.Tenant.Mode,
            executeScope,
            control.Configured,
            control.Status,
            tenantMatches,
            control.ReadOnly,
            control.WritesAuthorized,
            windowStatus,
            control.WindowStartsAt,
            control.WindowEndsAt,
            control.Allowlist.Count,
            checks,
            authorizations);
    }

    public async Task EnsurePreviewAllowedAsync(
        ActionPreviewRequest request,
        CancellationToken cancellationToken)
    {
        EnsureAdministrator(actorAccessor.Current);
        var control = await controlReader.ReadAsync(cancellationToken);
        if (!control.EnforcementEnabled)
        {
            return;
        }

        var session = await CurrentSessionAsync(cancellationToken);
        EnsureControlForPlanning(control, session.Tenant);
        foreach (var targetId in request.TargetIds)
        {
            var target = await RequiredTargetAsync(session.Tenant.Id, targetId, cancellationToken);
            EnsureAllowlisted(control, request.ActionCode, target, requireBeforeHash: false, null);
        }
    }

    public async Task EnsureExecutionAllowedAsync(
        ActionPreview preview,
        CancellationToken cancellationToken)
    {
        EnsureAdministrator(actorAccessor.Current);
        var control = await controlReader.ReadAsync(cancellationToken);
        if (!control.EnforcementEnabled)
        {
            return;
        }

        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        EnsureControlForPlanning(control, session.Tenant);
        if (control.Status != "approved"
            || control.ReadOnly
            || !control.WritesAuthorized)
        {
            throw Problem(
                403,
                "liveWrite.ownerAuthorizationRequired",
                "Live-write niet geautoriseerd",
                "Een approved controlbestand met readOnly=false en writesAuthorized=true is vereist.");
        }

        if (WindowStatus(control) != "active")
        {
            throw Problem(
                403,
                "liveWrite.windowInactive",
                "Live-writewindow niet actief",
                "Voer de actie alleen binnen het exact begrensde UTC-writewindow uit.");
        }

        if (session.Tenant.Mode != "change")
        {
            throw Problem(
                403,
                "mode.changeRequired",
                "Change-modus vereist",
                "Zet de actieve tenant expliciet in change-modus.");
        }

        var actionScopes = await providerStore.GetTenantActionScopesAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            cancellationToken);
        if (!actionScopes.Contains("execute", StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "tenancy.executeScopeRequired",
                "Execute-scope vereist",
                "De actieve tenantgrant moet een geldige, niet-verlopen execute-scope bevatten.");
        }

        var requirement = RequiredRequirement(preview.ActionCode);
        var capability = session.Capabilities.SingleOrDefault(
            item => item.Code == requirement.CapabilityCode);
        if (capability?.Availability != "available")
        {
            throw Problem(
                403,
                "liveWrite.capabilityUnavailable",
                "Write-capability niet beschikbaar",
                capability?.Explanation
                    ?? $"Capability {requirement.CapabilityCode} ontbreekt.");
        }

        var target = await RequiredTargetAsync(
            session.Tenant.Id,
            preview.TargetId,
            cancellationToken);
        EnsureAllowlisted(
            control,
            preview.ActionCode,
            target,
            requireBeforeHash: true,
            ActionStateHash.Create(preview.CurrentStateJson));
    }

    private async Task<SessionData> CurrentSessionAsync(CancellationToken cancellationToken) =>
        await coreStore.GetSessionAsync(
            actorAccessor.Current.PlatformUserId,
            cancellationToken);

    private async Task<ManagedObject> RequiredTargetAsync(
        Guid tenantId,
        Guid targetId,
        CancellationToken cancellationToken) =>
        await coreStore.GetObjectAsync(tenantId, targetId, cancellationToken)
        ?? throw Problem(
            404,
            "object.notFound",
            "Doelobject niet gevonden",
            "Het doelobject bestaat niet in de actieve tenant.");

    private static void EnsureControlForPlanning(
        LiveWriteControlSnapshot control,
        Tenant tenant)
    {
        if (!control.Configured || control.Status is not ("staged" or "approved"))
        {
            throw Problem(
                403,
                "liveWrite.controlRequired",
                "Live-writecontrol ontbreekt",
                "Configureer een gevalideerd staged of approved ownerbestand voordat een live preview wordt gemaakt.");
        }

        if (!TenantMatches(control, tenant))
        {
            throw Problem(
                403,
                "liveWrite.tenantMismatch",
                "Tenantbinding komt niet overeen",
                "Het controlbestand moet exact aan de actieve Microsofttenant zijn gebonden.");
        }
    }

    private static void EnsureAllowlisted(
        LiveWriteControlSnapshot control,
        string actionCode,
        ManagedObject target,
        bool requireBeforeHash,
        string? actualBeforeHash)
    {
        _ = RequiredRequirement(actionCode);
        var entry = control.Allowlist.SingleOrDefault(item =>
            item.ActionCode == actionCode
            && item.TargetType == target.ObjectType
            && string.Equals(item.TargetId, target.ExternalId, StringComparison.OrdinalIgnoreCase));
        if (entry is null
            || !entry.TargetName.StartsWith(control.TestObjectPrefix, StringComparison.Ordinal)
            || !MatchesTargetName(entry.TargetName, target))
        {
            throw Problem(
                403,
                "liveWrite.targetNotAllowlisted",
                "Doelobject niet allowlisted",
                "Actiecode, objecttype, immutable provider-ID en MCOP-E2E-naam moeten exact overeenkomen.");
        }

        if (requireBeforeHash
            && (string.IsNullOrWhiteSpace(entry.ExpectedBeforeHash)
                || !string.Equals(
                    entry.ExpectedBeforeHash,
                    actualBeforeHash,
                    StringComparison.OrdinalIgnoreCase)))
        {
            throw Problem(
                409,
                "liveWrite.beforeStateMismatch",
                "Before-state komt niet overeen",
                "Neem de beforeStateHash uit de actuele preview op in de ownerallowlist en maak daarna een nieuwe preview.");
        }
    }

    private static bool MatchesTargetName(string configuredName, ManagedObject target) =>
        string.Equals(configuredName, target.DisplayName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(configuredName, target.CanonicalName, StringComparison.OrdinalIgnoreCase);

    private static bool TenantMatches(LiveWriteControlSnapshot control, Tenant tenant) =>
        control.Configured
        && !string.IsNullOrWhiteSpace(control.TenantId)
        && string.Equals(control.TenantId, tenant.ExternalTenantId, StringComparison.OrdinalIgnoreCase);

    private string WindowStatus(LiveWriteControlSnapshot control)
    {
        if (control.WindowStartsAt is null || control.WindowEndsAt is null)
        {
            return "notConfigured";
        }

        return clock.UtcNow < control.WindowStartsAt
            ? "upcoming"
            : clock.UtcNow >= control.WindowEndsAt
                ? "expired"
                : "active";
    }

    private static IReadOnlyList<WriteReadinessCheckDto> BuildChecks(
        LiveWriteControlSnapshot control,
        Tenant tenant,
        bool executeScope,
        bool tenantMatches,
        string windowStatus,
        IReadOnlyList<WriteAuthorizationDto> authorizations)
    {
        var checks = new List<WriteReadinessCheckDto>
        {
            Check(
                "control",
                !control.EnforcementEnabled ? "notApplicable" : control.Configured ? "pass" : "blocked",
                control.EnforcementEnabled
                    ? $"Ownercontrolstatus: {control.Status}."
                    : "Mockmode vereist geen live ownercontrolbestand.",
                "Plaats uitsluitend een staged of approved bestand via MCOP_LIVE_WRITE_CONTROL_FILE."),
            Check(
                "tenant",
                !control.EnforcementEnabled ? "notApplicable" : tenantMatches ? "pass" : "blocked",
                tenantMatches
                    ? "Controlbestand en actieve tenant komen exact overeen."
                    : "De tenantbinding is niet bewezen.",
                "Gebruik exact de Microsofttenant-ID uit de actieve tenantcontext."),
            Check(
                "executeScope",
                executeScope ? "pass" : "blocked",
                executeScope
                    ? "De actieve tenantgrant bevat execute."
                    : "Een platformrol alleen verleent geen execute-scope.",
                "Laat de eigenaar een begrensde, niet-verlopen tenantgrant goedkeuren."),
            Check(
                "mode",
                !control.EnforcementEnabled
                    ? "notApplicable"
                    : tenant.Mode == "change"
                        ? "pass"
                        : "blocked",
                $"Actieve server-side mode: {tenant.Mode}.",
                "Gebruik planning voor previews en change uitsluitend binnen het writewindow."),
            Check(
                "window",
                !control.EnforcementEnabled
                    ? "notApplicable"
                    : windowStatus == "active"
                        ? "pass"
                        : "blocked",
                $"UTC-writewindow: {windowStatus}.",
                "Configureer een korte start- en eindtijd; verlopen windows worden niet hergebruikt."),
            Check(
                "ownerAuthorization",
                !control.EnforcementEnabled
                    ? "notApplicable"
                    : control.Status == "approved" && !control.ReadOnly && control.WritesAuthorized
                    ? "pass"
                    : "blocked",
                control.WritesAuthorized && !control.ReadOnly
                    ? "De owner heeft live writes expliciet vrijgegeven."
                    : "readOnly of writesAuthorized blokkeert uitvoering.",
                "Zet dit alleen in een approved bestand na read-onlyacceptatie."),
            Check(
                "allowlist",
                !control.EnforcementEnabled
                    ? "notApplicable"
                    : control.Allowlist.Count > 0
                        ? "pass"
                        : "blocked",
                $"{control.Allowlist.Count} exacte actie/targetcombinaties gevalideerd.",
                "Gebruik immutable provider-ID, objecttype, MCOP-E2E-naam en preview-beforeStateHash."),
            Check(
                "providerAuthorization",
                !control.EnforcementEnabled
                    ? "notApplicable"
                    : authorizations.Count > 0
                    && authorizations.All(item => item.CapabilityAvailability == "available")
                    ? "pass"
                    : "blocked",
                "Permissions, Microsoftrollen, licenties en provider-RBAC worden per actie geëvalueerd.",
                "Verleen alleen de required conditions van de afzonderlijke allowlisted actie.")
        };
        checks.AddRange(control.Diagnostics.Select((diagnostic, index) =>
            Check(
                $"controlDiagnostic{index + 1}",
                "blocked",
                diagnostic,
                "Herstel het ownerbestand buiten Git; MCOP verhoogt geen permissions.")));
        return checks;
    }

    private static WriteAuthorizationDto MapAuthorization(
        LiveWriteAllowlistEntry entry,
        IReadOnlyList<CapabilityEvidence> capabilities)
    {
        var requirement = RequiredRequirement(entry.ActionCode);
        var capability = capabilities.SingleOrDefault(
            item => item.Code == requirement.CapabilityCode);
        return new WriteAuthorizationDto(
            entry.ActionCode,
            requirement.Provider,
            entry.TargetType,
            entry.TargetName,
            Suffix(entry.TargetId),
            requirement.CapabilityCode,
            capability?.Availability ?? "unavailable",
            capability?.ReasonCode ?? "capabilityMissing",
            Deserialize(capability?.RequiredConditionsJson),
            Deserialize(capability?.ObservedConditionsJson),
            !string.IsNullOrWhiteSpace(entry.ExpectedBeforeHash));
    }

    private static ActionRequirement RequiredRequirement(string actionCode) =>
        Requirements.TryGetValue(actionCode, out var requirement)
            ? requirement
            : throw Problem(
                403,
                "liveWrite.actionNotAllowlisted",
                "Actie niet toegestaan voor live pilot",
                "Alleen de versioned directe acties uit de gecontroleerde live-writeallowlist zijn toegestaan.");

    private static string[] Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Suffix(string targetId) =>
        targetId.Length <= 8 ? targetId : $"…{targetId[^8..]}";

    private static WriteReadinessCheckDto Check(
        string code,
        string status,
        string explanation,
        string recoveryAction) =>
        new(code, status, explanation, recoveryAction);

    private static McopProblemException Problem(
        int status,
        string code,
        string title,
        string detail) =>
        new(status, code, title, detail);

    private static void EnsureAdministrator(ActorContext actor)
    {
        if (!actor.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal)
            && !actor.Roles.Contains(McopConstants.PlatformAdministratorRole, StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "authorization.role",
                "Onvoldoende rechten",
                "Cloud Administrator of Platform Administrator is vereist voor write-readiness.");
        }
    }

    private sealed record ActionRequirement(string Provider, string CapabilityCode);
}
