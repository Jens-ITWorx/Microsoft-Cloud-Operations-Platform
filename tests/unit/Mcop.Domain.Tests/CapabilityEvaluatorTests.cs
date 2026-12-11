using Mcop.Domain;

namespace Mcop.Domain.Tests;

public sealed class CapabilityEvaluatorTests
{
    [Fact]
    public void Available_RequiresEveryPermissionRoleLicenseAndChangeMode()
    {
        var result = CapabilityEvaluator.Evaluate(WriteRule(), Input());

        Assert.Equal("available", result.Availability);
        Assert.Null(result.ReasonCode);
        Assert.Contains("permission:Permission.Write", result.RequiredConditions);
        Assert.Contains("directoryRole:Directory Operator", result.ObservedConditions);
    }

    [Fact]
    public void WriteCapability_RequiresExplicitTenantExecuteScope()
    {
        var result = CapabilityEvaluator.Evaluate(
            WriteRule(),
            Input(tenantWriteAllowed: false));

        Assert.Equal("unavailable", result.Availability);
        Assert.Equal("tenantScopeDenied", result.ReasonCode);
        Assert.Contains("tenantScope:execute", result.RequiredConditions);
        Assert.Contains("tenantWriteAllowed:false", result.ObservedConditions);
    }

    [Theory]
    [InlineData("permission", "missingPermission")]
    [InlineData("directoryRole", "missingRole")]
    [InlineData("license", "missingLicense")]
    [InlineData("platformRole", "missingPlatformRole")]
    public void MissingCondition_ReturnsExactPrimaryReason(string missing, string expectedReason)
    {
        var input = Input(
            permissions: missing == "permission" ? Set() : Set("Permission.Write"),
            directoryRoles: missing == "directoryRole" ? Set() : Set("Directory Operator"),
            licenses: missing == "license" ? Set() : Set("Required License"),
            platformRoles: missing == "platformRole" ? Set() : Set(McopConstants.CloudAdministratorRole));

        var result = CapabilityEvaluator.Evaluate(WriteRule(), input);

        Assert.Equal("unavailable", result.Availability);
        Assert.Equal(expectedReason, result.ReasonCode);
    }

    [Theory]
    [InlineData("read-only", "modeReadOnly")]
    [InlineData("planning", "modePlanning")]
    public void WriteOutsideChangeMode_IsReadOnly(string mode, string reason)
    {
        var result = CapabilityEvaluator.Evaluate(WriteRule(), Input(mode: mode));

        Assert.Equal("readOnly", result.Availability);
        Assert.Equal(reason, result.ReasonCode);
    }

    [Fact]
    public void ProviderOutage_PreservesOnlyCachedReadCapability()
    {
        var readRule = new CapabilityRule(
            "object.read",
            "graph",
            false,
            true,
            [],
            [],
            [],
            []);

        var cached = CapabilityEvaluator.Evaluate(
            readRule,
            Input(providerStatus: "unavailable", hasCachedInventory: true));
        var uncached = CapabilityEvaluator.Evaluate(
            readRule,
            Input(providerStatus: "unavailable", hasCachedInventory: false));

        Assert.Equal("readOnly", cached.Availability);
        Assert.Equal("providerUnavailable", cached.ReasonCode);
        Assert.Equal("unavailable", uncached.Availability);
    }

    [Fact]
    public void DegradedProvider_MakesCachedReadsReadOnlyAndWritesUnavailable()
    {
        var exchange = new CapabilityEvaluationInput(
            "degraded",
            Set(
                "Exchange.Manage",
                "cmdlet:Get-EXOMailbox",
                "cmdlet:Get-EXOMailboxStatistics",
                "cmdlet:Set-Mailbox:EmailAddresses"),
            Set(),
            Set("Exchange Online"),
            Set(McopConstants.CloudAdministratorRole),
            "change",
            true,
            true);
        var read = CapabilityEvaluator.Evaluate(
            M2CapabilityCatalog.Rules.Single(item => item.Code == McopConstants.MailboxReadCapability),
            exchange);
        Assert.Equal("readOnly", read.Availability);
        Assert.Equal("providerDegraded", read.ReasonCode);

        var write = CapabilityEvaluator.Evaluate(
            M2CapabilityCatalog.Rules.Single(item => item.Code == McopConstants.MailboxAliasManageCapability),
            exchange);
        Assert.Equal("unavailable", write.Availability);
        Assert.Equal("providerDegraded", write.ReasonCode);
    }

    [Fact]
    public void ExpiredTokenAndDisabledLiveWrites_FailClosedWithoutIdentityFallback()
    {
        var expired = CapabilityEvaluator.Evaluate(
            WriteRule(),
            Input(providerStatus: "reauthenticationRequired"));
        var noLiveWrite = CapabilityEvaluator.Evaluate(
            WriteRule(),
            Input(liveWritesEnabled: false));

        Assert.Equal("tokenExpired", expired.ReasonCode);
        Assert.Equal("unavailable", expired.Availability);
        Assert.Equal("liveWriteDisabled", noLiveWrite.ReasonCode);
        Assert.Equal("unavailable", noLiveWrite.Availability);
    }

    [Fact]
    public void ExperimentalRule_IsNeverReportedAsAvailable()
    {
        var result = CapabilityEvaluator.Evaluate(
            WriteRule() with { Experimental = true },
            Input());

        Assert.Equal("experimental", result.Availability);
        Assert.Equal("experimental", result.ReasonCode);
    }

    [Fact]
    public void LicensingWriteCapability_ExplainsReadGrantWriteGrantRoleAndModeSeparately()
    {
        var rule = M2CapabilityCatalog.Rules.Single(
            item => item.Code == McopConstants.LicenseAssignCapability);
        var baseline = new CapabilityEvaluationInput(
            "connected",
            Set("LicenseAssignment.Read.All", "LicenseAssignment.ReadWrite.All"),
            Set("License Administrator"),
            Set(),
            Set(McopConstants.CloudAdministratorRole),
            "change",
            true,
            true);

        var missingRead = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { GrantedPermissions = Set("LicenseAssignment.ReadWrite.All") });
        var missingWrite = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { GrantedPermissions = Set("LicenseAssignment.Read.All") });
        var missingRole = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { DirectoryRoles = Set() });
        var planning = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { Mode = "planning" });
        var available = CapabilityEvaluator.Evaluate(rule, baseline);

        Assert.Equal("missingPermission", missingRead.ReasonCode);
        Assert.Contains("LicenseAssignment.Read.All", missingRead.Explanation);
        Assert.Equal("missingPermission", missingWrite.ReasonCode);
        Assert.Contains("LicenseAssignment.ReadWrite.All", missingWrite.Explanation);
        Assert.Equal("missingRole", missingRole.ReasonCode);
        Assert.Contains("License Administrator", missingRole.Explanation);
        Assert.Equal("readOnly", planning.Availability);
        Assert.Equal("modePlanning", planning.ReasonCode);
        Assert.Equal("available", available.Availability);
    }

    [Fact]
    public void AzureVmCapability_RequiresExactEffectiveArmActionsAndMode()
    {
        var rule = M2CapabilityCatalog.Rules.Single(
            item => item.Code == McopConstants.AzureVmOperateCapability);
        var permissions = Set(
            "Microsoft.Compute/virtualMachines/read",
            "Microsoft.Compute/virtualMachines/instanceView/read",
            "Microsoft.Compute/virtualMachines/start/action",
            "Microsoft.Compute/virtualMachines/deallocate/action",
            "Microsoft.Compute/virtualMachines/restart/action");
        var baseline = new CapabilityEvaluationInput(
            "connected",
            permissions,
            Set(),
            Set(),
            Set(McopConstants.CloudAdministratorRole),
            "change",
            true,
            true);

        var missingInstanceView = CapabilityEvaluator.Evaluate(
            rule,
            baseline with
            {
                GrantedPermissions = Set(
                    "Microsoft.Compute/virtualMachines/read",
                    "Microsoft.Compute/virtualMachines/start/action",
                    "Microsoft.Compute/virtualMachines/deallocate/action",
                    "Microsoft.Compute/virtualMachines/restart/action")
            });
        var planning = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { Mode = "planning" });
        var available = CapabilityEvaluator.Evaluate(rule, baseline);

        Assert.Equal("unavailable", missingInstanceView.Availability);
        Assert.Equal("missingPermission", missingInstanceView.ReasonCode);
        Assert.Contains("instanceView/read", missingInstanceView.Explanation);
        Assert.Equal("readOnly", planning.Availability);
        Assert.Equal("modePlanning", planning.ReasonCode);
        Assert.Equal("available", available.Availability);
        Assert.DoesNotContain("application", available.ObservedConditions);
    }

    [Fact]
    public void AzureGovernanceCapabilities_ExplainExactReadPermissionAndCachedFallback()
    {
        var rule = M2CapabilityCatalog.Rules.Single(
            item => item.Code == McopConstants.AzureOptimizationReadCapability);
        var permissions = Set(
            "Microsoft.Advisor/recommendations/read",
            "Microsoft.CostManagement/query/action",
            "Microsoft.ResourceGraph/resources/read");
        var baseline = new CapabilityEvaluationInput(
            "connected",
            permissions,
            Set(),
            Set(),
            Set(McopConstants.AuditorRole),
            "read-only",
            true,
            false);

        var available = CapabilityEvaluator.Evaluate(rule, baseline);
        var missingCost = CapabilityEvaluator.Evaluate(
            rule,
            baseline with
            {
                GrantedPermissions = Set(
                    "Microsoft.Advisor/recommendations/read",
                    "Microsoft.ResourceGraph/resources/read"),
                HasCachedInventory = false
            });
        var degradedCached = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { ProviderStatus = "degraded" });

        Assert.Equal("available", available.Availability);
        Assert.Equal("unavailable", missingCost.Availability);
        Assert.Equal("missingPermission", missingCost.ReasonCode);
        Assert.Contains("Microsoft.CostManagement/query/action", missingCost.Explanation);
        Assert.Equal("readOnly", degradedCached.Availability);
        Assert.Equal("providerDegraded", degradedCached.ReasonCode);
    }

    [Fact]
    public void PimReadCapability_ExplainsAssignmentEligibilityAndLicenseSeparately()
    {
        var rule = M2CapabilityCatalog.Rules.Single(item => item.Code == "entra.pim.read");
        var baseline = new CapabilityEvaluationInput(
            "connected",
            Set("RoleAssignmentSchedule.Read.Directory", "RoleEligibilitySchedule.Read.Directory"),
            Set(),
            Set("Microsoft Entra ID P2"),
            Set(McopConstants.AuditorRole),
            "read-only",
            false,
            false);

        var missingEligibility = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { GrantedPermissions = Set("RoleAssignmentSchedule.Read.Directory") });
        var missingLicense = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { Licenses = Set() });
        var available = CapabilityEvaluator.Evaluate(rule, baseline);

        Assert.Equal("missingPermission", missingEligibility.ReasonCode);
        Assert.Contains("RoleEligibilitySchedule.Read.Directory", missingEligibility.Explanation);
        Assert.Equal("missingLicense", missingLicense.ReasonCode);
        Assert.Contains("Microsoft Entra ID P2", missingLicense.Explanation);
        Assert.Equal("available", available.Availability);
        Assert.DoesNotContain("mode:change", available.RequiredConditions);
    }

    [Fact]
    public void AuthenticationMethodsReadCapability_RequiresObservedEntraPremiumLicense()
    {
        var rule = M2CapabilityCatalog.Rules.Single(item => item.Code == "entra.authMethods.read");
        var baseline = new CapabilityEvaluationInput(
            "connected",
            Set("AuditLog.Read.All"),
            Set(),
            Set("Microsoft Entra ID P1"),
            Set(McopConstants.AuditorRole),
            "read-only",
            false,
            false);

        var missingLicense = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { Licenses = Set() });
        var available = CapabilityEvaluator.Evaluate(rule, baseline);

        Assert.Equal("unavailable", missingLicense.Availability);
        Assert.Equal("missingLicense", missingLicense.ReasonCode);
        Assert.Contains("Microsoft Entra ID P1", missingLicense.Explanation);
        Assert.Equal("available", available.Availability);
    }

    [Fact]
    public void CollaborationReadCapabilities_ExplainGraphPermissionExchangeCmdletLicenseAndCachedOutage()
    {
        var teamsRule = M2CapabilityCatalog.Rules.Single(
            item => item.Code == McopConstants.TeamsReadCapability);
        var teamsInput = new CapabilityEvaluationInput(
            "connected",
            Set("Group.Read.All"),
            Set(),
            Set("Microsoft 365"),
            Set(McopConstants.AuditorRole),
            "read-only",
            true,
            false);
        var missingTeamRead = CapabilityEvaluator.Evaluate(teamsRule, teamsInput);
        var teamsAvailable = CapabilityEvaluator.Evaluate(
            teamsRule,
            teamsInput with
            {
                GrantedPermissions = Set(
                    "Group.Read.All",
                    "Team.ReadBasic.All",
                    "Sites.Read.All")
            });
        var cachedOutage = CapabilityEvaluator.Evaluate(
            teamsRule,
            teamsInput with
            {
                ProviderStatus = "unavailable",
                GrantedPermissions = Set(
                    "Group.Read.All",
                    "Team.ReadBasic.All",
                    "Sites.Read.All")
            });

        var dnsRule = M2CapabilityCatalog.Rules.Single(
            item => item.Code == McopConstants.DnsHealthReadCapability);
        var dnsInput = new CapabilityEvaluationInput(
            "connected",
            Set("Exchange.Manage", "cmdlet:Get-AcceptedDomain"),
            Set(),
            Set("Exchange Online"),
            Set(McopConstants.CloudAdministratorRole),
            "read-only",
            true,
            false);
        var missingDkimCmdlet = CapabilityEvaluator.Evaluate(dnsRule, dnsInput);
        var dnsAvailable = CapabilityEvaluator.Evaluate(
            dnsRule,
            dnsInput with
            {
                GrantedPermissions = Set(
                    "Exchange.Manage",
                    "cmdlet:Get-AcceptedDomain",
                    "cmdlet:Get-DkimSigningConfig")
            });

        Assert.Equal("missingPermission", missingTeamRead.ReasonCode);
        Assert.Contains("Team.ReadBasic.All", missingTeamRead.Explanation);
        Assert.Equal("available", teamsAvailable.Availability);
        Assert.Equal("readOnly", cachedOutage.Availability);
        Assert.Equal("providerUnavailable", cachedOutage.ReasonCode);
        Assert.Equal("missingPermission", missingDkimCmdlet.ReasonCode);
        Assert.Contains("Get-DkimSigningConfig", missingDkimCmdlet.Explanation);
        Assert.Equal("available", dnsAvailable.Availability);
    }

    [Fact]
    public void DeviceReadCapability_ExplainsPermissionRoleLicenseAndCachedOutageSeparately()
    {
        var rule = M2CapabilityCatalog.Rules.Single(
            item => item.Code == McopConstants.ManagedDeviceReadCapability);
        var baseline = new CapabilityEvaluationInput(
            "connected",
            Set("DeviceManagementManagedDevices.Read.All"),
            Set("Intune Administrator"),
            Set("Microsoft Intune"),
            Set(McopConstants.AuditorRole),
            "read-only",
            true,
            false);

        var missingPermission = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { GrantedPermissions = Set() });
        var missingRole = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { DirectoryRoles = Set() });
        var missingLicense = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { Licenses = Set() });
        var cachedOutage = CapabilityEvaluator.Evaluate(
            rule,
            baseline with { ProviderStatus = "unavailable" });
        var available = CapabilityEvaluator.Evaluate(rule, baseline);

        Assert.Equal("missingPermission", missingPermission.ReasonCode);
        Assert.Equal("missingRole", missingRole.ReasonCode);
        Assert.Equal("missingLicense", missingLicense.ReasonCode);
        Assert.Equal("readOnly", cachedOutage.Availability);
        Assert.Equal("providerUnavailable", cachedOutage.ReasonCode);
        Assert.Equal("available", available.Availability);
    }

    [Fact]
    public void DeviceRemoteAction_RequiresReadOperateRoleLicenseModeAndLiveWriteEvidence()
    {
        var rule = M2CapabilityCatalog.Rules.Single(
            item => item.Code == McopConstants.DeviceRestartCapability);
        var baseline = new CapabilityEvaluationInput(
            "connected",
            Set(
                "DeviceManagementManagedDevices.Read.All",
                "DeviceManagementManagedDevices.PrivilegedOperations.All"),
            Set("Intune Administrator"),
            Set("Microsoft Intune"),
            Set(McopConstants.CloudAdministratorRole),
            "change",
            true,
            true);

        Assert.Equal(
            "missingPermission",
            CapabilityEvaluator.Evaluate(
                rule,
                baseline with
                {
                    GrantedPermissions = Set("DeviceManagementManagedDevices.Read.All")
                }).ReasonCode);
        Assert.Equal(
            "missingRole",
            CapabilityEvaluator.Evaluate(rule, baseline with { DirectoryRoles = Set() }).ReasonCode);
        Assert.Equal(
            "missingLicense",
            CapabilityEvaluator.Evaluate(rule, baseline with { Licenses = Set() }).ReasonCode);
        Assert.Equal(
            "missingPlatformRole",
            CapabilityEvaluator.Evaluate(rule, baseline with { PlatformRoles = Set() }).ReasonCode);
        Assert.Equal(
            "modePlanning",
            CapabilityEvaluator.Evaluate(rule, baseline with { Mode = "planning" }).ReasonCode);
        Assert.Equal(
            "liveWriteDisabled",
            CapabilityEvaluator.Evaluate(rule, baseline with { LiveWritesEnabled = false }).ReasonCode);
        Assert.Equal("available", CapabilityEvaluator.Evaluate(rule, baseline).Availability);
    }

    [Fact]
    public void SecurityOperationsReadCapabilities_ExplainGraphAndAzureRequirementsAndCachedOutage()
    {
        var defenderRule = M2CapabilityCatalog.Rules.Single(
            item => item.Code == McopConstants.DefenderIncidentsReadCapability);
        var defender = new CapabilityEvaluationInput(
            "connected",
            Set("SecurityIncident.Read.All"),
            Set("Security Reader"),
            Set("Microsoft Defender XDR"),
            Set(McopConstants.AuditorRole),
            "read-only",
            true,
            false);

        Assert.Equal("available", CapabilityEvaluator.Evaluate(defenderRule, defender).Availability);
        Assert.Equal(
            "missingPermission",
            CapabilityEvaluator.Evaluate(
                defenderRule,
                defender with { GrantedPermissions = Set() }).ReasonCode);
        Assert.Equal(
            "missingRole",
            CapabilityEvaluator.Evaluate(
                defenderRule,
                defender with { DirectoryRoles = Set() }).ReasonCode);
        Assert.Equal(
            "missingLicense",
            CapabilityEvaluator.Evaluate(
                defenderRule,
                defender with { Licenses = Set() }).ReasonCode);
        var defenderOutage = CapabilityEvaluator.Evaluate(
            defenderRule,
            defender with { ProviderStatus = "unavailable" });
        Assert.Equal("readOnly", defenderOutage.Availability);
        Assert.Equal("providerUnavailable", defenderOutage.ReasonCode);

        var sentinelRule = M2CapabilityCatalog.Rules.Single(
            item => item.Code == McopConstants.SentinelIncidentsReadCapability);
        var sentinel = new CapabilityEvaluationInput(
            "connected",
            Set(
                "Microsoft.OperationalInsights/workspaces/read",
                "Microsoft.SecurityInsights/incidents/read"),
            Set(),
            Set(),
            Set(McopConstants.AuditorRole),
            "read-only",
            true,
            false);
        Assert.Equal("available", CapabilityEvaluator.Evaluate(sentinelRule, sentinel).Availability);
        var missingWorkspace = CapabilityEvaluator.Evaluate(
            sentinelRule,
            sentinel with
            {
                GrantedPermissions = Set("Microsoft.SecurityInsights/incidents/read")
            });
        Assert.Equal("missingPermission", missingWorkspace.ReasonCode);
        Assert.Contains(
            "Microsoft.OperationalInsights/workspaces/read",
            missingWorkspace.Explanation);
    }

    [Fact]
    public void ConfigurationRecoveryCapabilities_SeparateReadAnalysisAndControlledWrite()
    {
        var expectedCodes = new[]
        {
            McopConstants.ConfigurationReadCapability,
            McopConstants.ConfigurationSnapshotCaptureCapability,
            McopConstants.ConfigurationBaselineManageCapability,
            McopConstants.ConfigurationDriftEvaluateCapability,
            McopConstants.ConfigurationRestoreExecuteCapability,
            McopConstants.RecoveryPlaybookRunCapability
        };
        var rules = M2CapabilityCatalog.Rules
            .Where(item => expectedCodes.Contains(item.Code, StringComparer.Ordinal))
            .ToArray();

        Assert.Equal(expectedCodes.Length, rules.Length);
        Assert.All(rules, rule => Assert.Equal("platform", rule.Provider));
        Assert.All(
            rules.Where(rule => rule.Code is McopConstants.ConfigurationReadCapability
                or McopConstants.ConfigurationSnapshotCaptureCapability
                or McopConstants.ConfigurationDriftEvaluateCapability),
            rule => Assert.False(rule.IsWrite));

        var writeInput = new CapabilityEvaluationInput(
            "connected",
            Set(),
            Set(),
            Set(),
            Set(McopConstants.CloudAdministratorRole),
            "change",
            true,
            true);
        var restoreRule = rules.Single(
            item => item.Code == McopConstants.ConfigurationRestoreExecuteCapability);
        Assert.Equal("available", CapabilityEvaluator.Evaluate(restoreRule, writeInput).Availability);
        Assert.Equal(
            "missingPlatformRole",
            CapabilityEvaluator.Evaluate(
                restoreRule,
                writeInput with { PlatformRoles = Set() }).ReasonCode);
        Assert.Equal(
            "modePlanning",
            CapabilityEvaluator.Evaluate(
                restoreRule,
                writeInput with { Mode = "planning" }).ReasonCode);
        Assert.Equal(
            "liveWriteDisabled",
            CapabilityEvaluator.Evaluate(
                restoreRule,
                writeInput with { LiveWritesEnabled = false }).ReasonCode);
    }

    private static CapabilityRule WriteRule() =>
        new(
            "test.write",
            "graph",
            true,
            false,
            ["Permission.Write"],
            ["Directory Operator"],
            ["Required License"],
            [McopConstants.CloudAdministratorRole]);

    private static CapabilityEvaluationInput Input(
        string providerStatus = "connected",
        IReadOnlySet<string>? permissions = null,
        IReadOnlySet<string>? directoryRoles = null,
        IReadOnlySet<string>? licenses = null,
        IReadOnlySet<string>? platformRoles = null,
        string mode = "change",
        bool hasCachedInventory = true,
        bool liveWritesEnabled = true,
        bool tenantWriteAllowed = true) =>
        new(
            providerStatus,
            permissions ?? Set("Permission.Write"),
            directoryRoles ?? Set("Directory Operator"),
            licenses ?? Set("Required License"),
            platformRoles ?? Set(McopConstants.CloudAdministratorRole),
            mode,
            hasCachedInventory,
            liveWritesEnabled,
            tenantWriteAllowed);

    private static IReadOnlySet<string> Set(params string[] values) =>
        new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
}
