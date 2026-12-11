namespace Mcop.Domain;

public sealed record CapabilityRule(
    string Code,
    string Provider,
    bool IsWrite,
    bool AllowCachedRead,
    IReadOnlyList<string> RequiredPermissions,
    IReadOnlyList<string> RequiredDirectoryRoles,
    IReadOnlyList<string> RequiredLicenses,
    IReadOnlyList<string> RequiredPlatformRoles,
    bool Experimental = false);

public sealed record CapabilityEvaluationInput(
    string ProviderStatus,
    IReadOnlySet<string> GrantedPermissions,
    IReadOnlySet<string> DirectoryRoles,
    IReadOnlySet<string> Licenses,
    IReadOnlySet<string> PlatformRoles,
    string Mode,
    bool HasCachedInventory,
    bool LiveWritesEnabled,
    bool TenantWriteAllowed = true);

public sealed record CapabilityEvaluationResult(
    string Availability,
    string? ReasonCode,
    string Explanation,
    IReadOnlyList<string> RequiredConditions,
    IReadOnlyList<string> ObservedConditions);

public static class CapabilityEvaluator
{
    public static CapabilityEvaluationResult Evaluate(
        CapabilityRule rule,
        CapabilityEvaluationInput input)
    {
        var required = BuildRequiredConditions(rule);
        var observed = BuildObservedConditions(input);

        if (rule.Experimental)
        {
            return Result(
                "experimental",
                "experimental",
                "Deze capability is experimenteel en niet releasekritiek beschikbaar.",
                required,
                observed);
        }

        if (input.ProviderStatus is "reauthenticationRequired")
        {
            return ReadFallbackOrUnavailable(
                rule,
                input,
                "tokenExpired",
                "De providersessie vereist opnieuw aanmelden.",
                required,
                observed);
        }

        if (input.ProviderStatus is not ("connected" or "degraded"))
        {
            var reason = input.ProviderStatus == "notConfigured"
                ? "providerNotConfigured"
                : "providerUnavailable";
            var explanation = input.ProviderStatus == "notConfigured"
                ? "De vereiste provider is niet geconfigureerd."
                : "De vereiste provider is niet beschikbaar.";
            return ReadFallbackOrUnavailable(rule, input, reason, explanation, required, observed);
        }

        if (!rule.IsWrite && input.ProviderStatus == "degraded")
        {
            return ReadFallbackOrUnavailable(
                rule,
                input,
                "providerDegraded",
                "De provider is degraded en kan geen volledige live readgarantie geven.",
                required,
                observed);
        }

        var missingPermission = rule.RequiredPermissions.FirstOrDefault(
            permission => !input.GrantedPermissions.Contains(permission));
        if (missingPermission is not null)
        {
            return ReadFallbackOrUnavailable(
                rule,
                input,
                "missingPermission",
                $"De Microsoftpermission {missingPermission} ontbreekt.",
                required,
                observed);
        }

        var missingDirectoryRole = rule.RequiredDirectoryRoles.FirstOrDefault(
            role => !input.DirectoryRoles.Contains(role));
        if (missingDirectoryRole is not null)
        {
            return Result(
                "unavailable",
                "missingRole",
                $"De Microsoftrol {missingDirectoryRole} ontbreekt.",
                required,
                observed);
        }

        var missingLicense = rule.RequiredLicenses.FirstOrDefault(
            license => !input.Licenses.Contains(license));
        if (missingLicense is not null)
        {
            return Result(
                "unavailable",
                "missingLicense",
                $"De vereiste licentie {missingLicense} ontbreekt.",
                required,
                observed);
        }

        var missingPlatformRole = rule.RequiredPlatformRoles.FirstOrDefault(
            role => !input.PlatformRoles.Contains(role));
        if (missingPlatformRole is not null)
        {
            return Result(
                "unavailable",
                "missingPlatformRole",
                $"De platformrol {missingPlatformRole} ontbreekt.",
                required,
                observed);
        }

        if (rule.IsWrite && !input.TenantWriteAllowed)
        {
            return Result(
                "unavailable",
                "tenantScopeDenied",
                "De actieve tenantgrant bevat geen execute-scope; een platformrol of providerlogin geeft die scope niet impliciet.",
                required,
                observed);
        }

        if (rule.IsWrite && !input.LiveWritesEnabled)
        {
            return Result(
                "unavailable",
                "liveWriteDisabled",
                "Live providerwrites zijn voor deze verbinding niet expliciet ingeschakeld.",
                required,
                observed);
        }

        if (rule.IsWrite && input.ProviderStatus == "degraded")
        {
            return Result(
                "unavailable",
                "providerDegraded",
                "De provider is degraded; writes zijn fail-closed geblokkeerd.",
                required,
                observed);
        }

        if (rule.IsWrite && input.Mode != "change")
        {
            var reason = input.Mode == "planning" ? "modePlanning" : "modeReadOnly";
            return Result(
                "readOnly",
                reason,
                input.Mode == "planning"
                    ? "Planningmodus staat preview toe, maar geen uitvoering."
                    : "Read-onlymodus staat geen wijziging toe.",
                required,
                observed);
        }

        return Result(
            "available",
            null,
            "Alle vereiste provider-, permission-, rol-, licentie- en modevoorwaarden zijn aanwezig.",
            required,
            observed);
    }

    private static CapabilityEvaluationResult ReadFallbackOrUnavailable(
        CapabilityRule rule,
        CapabilityEvaluationInput input,
        string reasonCode,
        string explanation,
        IReadOnlyList<string> required,
        IReadOnlyList<string> observed)
    {
        if (!rule.IsWrite && rule.AllowCachedRead && input.HasCachedInventory)
        {
            return Result(
                "readOnly",
                reasonCode,
                $"{explanation} Recente of verouderde gecachete inventaris blijft alleen-lezen beschikbaar.",
                required,
                observed);
        }

        return Result("unavailable", reasonCode, explanation, required, observed);
    }

    private static CapabilityEvaluationResult Result(
        string availability,
        string? reasonCode,
        string explanation,
        IReadOnlyList<string> required,
        IReadOnlyList<string> observed) =>
        new(availability, reasonCode, explanation, required, observed);

    private static IReadOnlyList<string> BuildRequiredConditions(CapabilityRule rule) =>
        rule.RequiredPermissions.Select(item => $"permission:{item}")
            .Concat(rule.RequiredDirectoryRoles.Select(item => $"directoryRole:{item}"))
            .Concat(rule.RequiredLicenses.Select(item => $"license:{item}"))
            .Concat(rule.RequiredPlatformRoles.Select(item => $"platformRole:{item}"))
            .Concat(rule.IsWrite ? ["tenantScope:execute", "mode:change"] : Array.Empty<string>())
            .ToArray();

    private static IReadOnlyList<string> BuildObservedConditions(CapabilityEvaluationInput input) =>
        new[]
        {
            $"providerStatus:{input.ProviderStatus}",
            $"mode:{input.Mode}",
            $"tenantWriteAllowed:{input.TenantWriteAllowed.ToString().ToLowerInvariant()}"
        }
            .Concat(input.GrantedPermissions.Select(item => $"permission:{item}"))
            .Concat(input.DirectoryRoles.Select(item => $"directoryRole:{item}"))
            .Concat(input.Licenses.Select(item => $"license:{item}"))
            .Concat(input.PlatformRoles.Select(item => $"platformRole:{item}"))
            .ToArray();
}

public static class M2CapabilityCatalog
{
    public static readonly IReadOnlyList<CapabilityRule> Rules =
    [
        new(
            "user.read",
            McopConstants.GraphProviderCode,
            false,
            true,
            ["User.Read.All"],
            [],
            [],
            []),
        new(
            "user.create",
            McopConstants.GraphProviderCode,
            true,
            false,
            ["User.Create"],
            ["User Administrator"],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.DisableUserCapability,
            McopConstants.GraphProviderCode,
            true,
            false,
            ["User.Read.All", "User.EnableDisableAccount.All"],
            ["User Administrator"],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            "user.enable",
            McopConstants.GraphProviderCode,
            true,
            false,
            ["User.Read.All", "User.EnableDisableAccount.All"],
            ["User Administrator"],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            "user.revokeSessions",
            McopConstants.GraphProviderCode,
            true,
            false,
            ["User.RevokeSessions.All"],
            ["User Administrator"],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            "user.profile.manage",
            McopConstants.GraphProviderCode,
            true,
            false,
            ["User.ReadUpdate.All"],
            ["User Administrator"],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            "user.manager.manage",
            McopConstants.GraphProviderCode,
            true,
            false,
            ["User.ReadWrite.All"],
            ["User Administrator"],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            "group.members.read",
            McopConstants.GraphProviderCode,
            false,
            true,
            ["GroupMember.Read.All"],
            [],
            [],
            []),
        new(
            "group.member.manage",
            McopConstants.GraphProviderCode,
            true,
            false,
            ["GroupMember.ReadWrite.All"],
            ["Groups Administrator"],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            "object.refresh",
            McopConstants.GraphProviderCode,
            false,
            false,
            ["User.Read.All"],
            [],
            [],
            []),
        new(
            McopConstants.LicenseReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["LicenseAssignment.Read.All"],
            [],
            [],
            []),
        new(
            McopConstants.LicenseAssignCapability,
            McopConstants.GraphProviderCode,
            true,
            false,
            ["LicenseAssignment.Read.All", "LicenseAssignment.ReadWrite.All"],
            ["License Administrator"],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.MailboxReadCapability,
            McopConstants.ExchangeProviderCode,
            false,
            true,
            ["Exchange.Manage", "cmdlet:Get-EXOMailbox", "cmdlet:Get-EXOMailboxStatistics"],
            [],
            ["Exchange Online"],
            []),
        new(
            McopConstants.MailboxDelegationReadCapability,
            McopConstants.ExchangeProviderCode,
            false,
            true,
            ["Exchange.Manage", "cmdlet:Get-EXOMailboxPermission", "cmdlet:Get-RecipientPermission"],
            [],
            ["Exchange Online"],
            []),
        new(
            McopConstants.MailboxDelegationManageCapability,
            McopConstants.ExchangeProviderCode,
            true,
            false,
            [
                "Exchange.Manage",
                "cmdlet:Add-MailboxPermission",
                "cmdlet:Remove-MailboxPermission",
                "cmdlet:Add-RecipientPermission",
                "cmdlet:Remove-RecipientPermission",
                "cmdlet:Set-Mailbox:GrantSendOnBehalfTo"
            ],
            [],
            ["Exchange Online"],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.MailboxAliasManageCapability,
            McopConstants.ExchangeProviderCode,
            true,
            false,
            ["Exchange.Manage", "cmdlet:Set-Mailbox:EmailAddresses"],
            [],
            ["Exchange Online"],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.MailboxForwardingReadCapability,
            McopConstants.ExchangeProviderCode,
            false,
            true,
            ["Exchange.Manage", "cmdlet:Get-EXOMailbox"],
            [],
            ["Exchange Online"],
            []),
        new(
            McopConstants.MailboxForwardingManageCapability,
            McopConstants.ExchangeProviderCode,
            true,
            false,
            ["Exchange.Manage", "cmdlet:Set-Mailbox:Forwarding"],
            [],
            ["Exchange Online"],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.MailboxAutoReplyManageCapability,
            McopConstants.ExchangeProviderCode,
            true,
            false,
            ["Exchange.Manage", "cmdlet:Set-MailboxAutoReplyConfiguration"],
            [],
            ["Exchange Online"],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.MailboxTypeManageCapability,
            McopConstants.ExchangeProviderCode,
            true,
            false,
            ["Exchange.Manage", "cmdlet:Set-Mailbox:Type"],
            [],
            ["Exchange Online"],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.AzureResourceReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            ["Azure.RBAC.Reader"],
            [],
            [],
            []),
        new(
            McopConstants.AzureVmOperateCapability,
            McopConstants.AzureProviderCode,
            true,
            false,
            [
                "Microsoft.Compute/virtualMachines/read",
                "Microsoft.Compute/virtualMachines/instanceView/read",
                "Microsoft.Compute/virtualMachines/start/action",
                "Microsoft.Compute/virtualMachines/deallocate/action",
                "Microsoft.Compute/virtualMachines/restart/action"
            ],
            [],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.AzureRbacReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            ["Microsoft.Authorization/roleAssignments/read", "Microsoft.Authorization/roleDefinitions/read"],
            [],
            [],
            []),
        new(
            McopConstants.AzurePolicyReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            ["Microsoft.Authorization/policyAssignments/read", "Microsoft.PolicyInsights/policyStates/queryResults/action"],
            [],
            [],
            []),
        new(
            McopConstants.AzureLocksReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            ["Microsoft.Authorization/locks/read"],
            [],
            [],
            []),
        new(
            McopConstants.AzureNetworkExposureReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            ["Microsoft.ResourceGraph/resources/read", "Microsoft.Network/*/read"],
            [],
            [],
            []),
        new(
            McopConstants.AzureAdvisorReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            ["Microsoft.Advisor/recommendations/read"],
            [],
            [],
            []),
        new(
            McopConstants.AzureBackupReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            ["Microsoft.ResourceGraph/resources/read", "Microsoft.RecoveryServices/*/read"],
            [],
            [],
            []),
        new(
            McopConstants.AzureHygieneReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            ["Microsoft.ResourceGraph/resources/read"],
            [],
            [],
            []),
        new(
            McopConstants.AzureBudgetsReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            ["Microsoft.Consumption/budgets/read"],
            [],
            [],
            []),
        new(
            McopConstants.AzureCostReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            ["Microsoft.CostManagement/query/action"],
            [],
            [],
            []),
        new(
            McopConstants.AzureOptimizationReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            [
                "Microsoft.Advisor/recommendations/read",
                "Microsoft.CostManagement/query/action",
                "Microsoft.ResourceGraph/resources/read"
            ],
            [],
            [],
            []),
        new(
            "entra.roles.read",
            McopConstants.GraphProviderCode,
            false,
            true,
            ["RoleManagement.Read.Directory"],
            [],
            [],
            []),
        new(
            "entra.pim.read",
            McopConstants.GraphProviderCode,
            false,
            true,
            ["RoleAssignmentSchedule.Read.Directory", "RoleEligibilitySchedule.Read.Directory"],
            [],
            ["Microsoft Entra ID P2"],
            []),
        new(
            "entra.authMethods.read",
            McopConstants.GraphProviderCode,
            false,
            true,
            ["AuditLog.Read.All"],
            [],
            ["Microsoft Entra ID P1"],
            []),
        new(
            "entra.guests.read",
            McopConstants.GraphProviderCode,
            false,
            true,
            ["User.Read.All"],
            [],
            [],
            []),
        new(
            "entra.conditionalAccess.read",
            McopConstants.GraphProviderCode,
            false,
            true,
            ["Policy.Read.All"],
            [],
            ["Microsoft Entra ID P1"],
            []),
        new(
            "entra.accessReviews.read",
            McopConstants.GraphProviderCode,
            false,
            true,
            ["AccessReview.Read.All"],
            [],
            ["Microsoft Entra ID Governance"],
            []),
        new(
            "application.read",
            McopConstants.GraphProviderCode,
            false,
            true,
            ["Application.Read.All"],
            [],
            [],
            []),
        new(
            "application.consent.read",
            McopConstants.GraphProviderCode,
            false,
            true,
            ["Directory.Read.All"],
            [],
            [],
            []),
        new(
            "application.credentials.read",
            McopConstants.GraphProviderCode,
            false,
            true,
            ["Application.Read.All"],
            [],
            [],
            []),
        new(
            McopConstants.TeamsReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["Group.Read.All", "Team.ReadBasic.All", "Sites.Read.All"],
            [],
            ["Microsoft 365"],
            []),
        new(
            McopConstants.ChannelsReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["Group.Read.All", "Channel.ReadBasic.All", "ChannelMember.Read.All"],
            [],
            ["Microsoft 365"],
            []),
        new(
            McopConstants.TeamsPolicyReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["Group.Read.All", "Team.ReadBasic.All"],
            [],
            ["Microsoft 365"],
            []),
        new(
            McopConstants.SharePointReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["Sites.Read.All", "Reports.Read.All"],
            [],
            ["Microsoft 365"],
            []),
        new(
            McopConstants.OneDriveReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["Reports.Read.All"],
            [],
            ["Microsoft 365"],
            []),
        new(
            McopConstants.ManagedDeviceReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["DeviceManagementManagedDevices.Read.All"],
            ["Intune Administrator"],
            ["Microsoft Intune"],
            []),
        new(
            McopConstants.DirectoryDeviceReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["Device.Read.All"],
            [],
            [],
            []),
        new(
            McopConstants.AutopilotDeviceReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["DeviceManagementServiceConfig.Read.All"],
            ["Intune Administrator"],
            ["Microsoft Intune"],
            []),
        new(
            McopConstants.DeviceComplianceReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["DeviceManagementConfiguration.Read.All"],
            ["Intune Administrator"],
            ["Microsoft Intune"],
            []),
        new(
            McopConstants.DeviceConfigurationReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["DeviceManagementConfiguration.Read.All"],
            ["Intune Administrator"],
            ["Microsoft Intune"],
            []),
        new(
            McopConstants.DeviceApplicationReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["DeviceManagementApps.Read.All"],
            ["Intune Administrator"],
            ["Microsoft Intune"],
            []),
        new(
            McopConstants.DeviceSyncCapability,
            McopConstants.GraphProviderCode,
            true,
            false,
            [
                "DeviceManagementManagedDevices.Read.All",
                "DeviceManagementManagedDevices.PrivilegedOperations.All"
            ],
            ["Intune Administrator"],
            ["Microsoft Intune"],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.DeviceRestartCapability,
            McopConstants.GraphProviderCode,
            true,
            false,
            [
                "DeviceManagementManagedDevices.Read.All",
                "DeviceManagementManagedDevices.PrivilegedOperations.All"
            ],
            ["Intune Administrator"],
            ["Microsoft Intune"],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.MailFlowReadCapability,
            McopConstants.ExchangeProviderCode,
            false,
            true,
            [
                "Exchange.Manage",
                "cmdlet:Get-TransportRule",
                "cmdlet:Get-InboundConnector",
                "cmdlet:Get-OutboundConnector"
            ],
            [],
            ["Exchange Online"],
            []),
        new(
            McopConstants.AcceptedDomainReadCapability,
            McopConstants.ExchangeProviderCode,
            false,
            true,
            ["Exchange.Manage", "cmdlet:Get-AcceptedDomain"],
            [],
            ["Exchange Online"],
            []),
        new(
            McopConstants.EmailAuthenticationReadCapability,
            McopConstants.ExchangeProviderCode,
            false,
            true,
            ["Exchange.Manage", "cmdlet:Get-AcceptedDomain", "cmdlet:Get-DkimSigningConfig"],
            [],
            ["Exchange Online"],
            []),
        new(
            McopConstants.DnsHealthReadCapability,
            McopConstants.ExchangeProviderCode,
            false,
            true,
            ["Exchange.Manage", "cmdlet:Get-AcceptedDomain", "cmdlet:Get-DkimSigningConfig"],
            [],
            ["Exchange Online"],
            []),
        new(
            McopConstants.CertificateHealthReadCapability,
            McopConstants.ExchangeProviderCode,
            false,
            true,
            ["Exchange.Manage", "cmdlet:Get-AcceptedDomain"],
            [],
            ["Exchange Online"],
            []),
        new(
            McopConstants.M365ServiceHealthReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["ServiceHealth.Read.All"],
            [],
            ["Microsoft 365"],
            []),
        new(
            McopConstants.DefenderIncidentsReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["SecurityIncident.Read.All"],
            ["Security Reader"],
            ["Microsoft Defender XDR"],
            []),
        new(
            McopConstants.DefenderAlertsReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["SecurityAlert.Read.All"],
            ["Security Reader"],
            ["Microsoft Defender XDR"],
            []),
        new(
            McopConstants.PurviewCasesReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["eDiscovery.Read.All"],
            ["eDiscovery Manager"],
            ["Microsoft Purview eDiscovery"],
            []),
        new(
            McopConstants.PurviewRetentionReadCapability,
            McopConstants.GraphProviderCode,
            false,
            true,
            ["RecordsManagement.Read.All"],
            ["Records Management"],
            ["Microsoft Purview Records Management"],
            []),
        new(
            McopConstants.AzureServiceHealthReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            ["Microsoft.ResourceHealth/events/read"],
            [],
            [],
            []),
        new(
            McopConstants.SentinelIncidentsReadCapability,
            McopConstants.AzureProviderCode,
            false,
            true,
            [
                "Microsoft.OperationalInsights/workspaces/read",
                "Microsoft.SecurityInsights/incidents/read"
            ],
            [],
            [],
            []),
        new(
            McopConstants.SecurityIncidentReadCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.SecurityIncidentManageCapability,
            "platform",
            true,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.SecurityEvidenceReadCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.SecurityEvidenceCaptureCapability,
            "platform",
            true,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.SecurityContainmentCapability,
            "platform",
            true,
            false,
            [],
            [],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.ConfigurationReadCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.ConfigurationSnapshotCaptureCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.ConfigurationBaselineManageCapability,
            "platform",
            true,
            false,
            [],
            [],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.ConfigurationDriftEvaluateCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.ConfigurationRestoreExecuteCapability,
            "platform",
            true,
            false,
            [],
            [],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.RecoveryPlaybookRunCapability,
            "platform",
            true,
            false,
            [],
            [],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.IntelligenceSearchCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.IntelligenceSummaryCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.IntelligenceDiagnosticsCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.IntelligenceReportCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.TenantSwitchCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.TenantCompareCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.MspDelegatedReadCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            []),
        new(
            McopConstants.HybridDirectoryReadCapability,
            McopConstants.HybridAdProviderCode,
            false,
            true,
            [],
            [],
            [],
            []),
        new(
            McopConstants.WorkerAssignmentReadCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            [McopConstants.CloudAdministratorRole]),
        new(
            McopConstants.SovereignCloudReadCapability,
            "platform",
            false,
            false,
            [],
            [],
            [],
            [])
    ];
}
