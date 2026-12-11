using System.Security.Cryptography;
using System.Text;

namespace Mcop.Domain;

public static class McopConstants
{
    public const string DisableUserActionCode = "ACT-USER-001";
    public const int DisableUserActionVersion = 1;
    public const string DisableUserCapability = "user.disable";
    public const string MockDisableUserOperationCode = "Mock.Identity.DisableUser";
    public const int MockDisableUserOperationVersion = 1;
    public const string CloudAdministratorRole = "Cloud Administrator";
    public const string AuditorRole = "Auditor";
    public const string PlatformAdministratorRole = "Platform Administrator";
    public const string SecurityAdministratorRole = "Security Administrator";
    public const string MockProviderCode = "mock";
    public const string GraphProviderCode = "graph";
    public const string ExchangeProviderCode = "exchange";
    public const string AzureProviderCode = "azure";
    public const string HybridAdProviderCode = "hybridad";
    public const string GraphAudience = "https://graph.microsoft.com";
    public const string DefaultInventoryScope = "users";
    public const string GroupInventoryScope = "groups";
    public const string RelationshipInventoryScope = "identity-relations";
    public const string LicenseInventoryScope = "licenses";
    public const string MailboxInventoryScope = "mailboxes";
    public const string ExchangeAudience = "https://outlook.office365.com";
    public const string AzureInventoryScope = "resources";
    public const string AzureRbacInventoryScope = "azure-governance-rbac";
    public const string AzurePolicyInventoryScope = "azure-governance-policy";
    public const string AzureLocksInventoryScope = "azure-governance-locks";
    public const string AzureNetworkExposureInventoryScope = "azure-governance-network";
    public const string AzureAdvisorInventoryScope = "azure-governance-advisor";
    public const string AzureBackupInventoryScope = "azure-governance-backup";
    public const string AzureHygieneInventoryScope = "azure-governance-hygiene";
    public const string AzureBudgetsInventoryScope = "azure-finops-budgets";
    public const string AzureCostAllocationInventoryScope = "azure-finops-cost-allocation";
    public const string AzureOptimizationInventoryScope = "azure-finops-optimization";
    public const string M365ServiceHealthInventoryScope = "security-m365-service-health";
    public const string DefenderIncidentsInventoryScope = "security-defender-incidents";
    public const string DefenderAlertsInventoryScope = "security-defender-alerts";
    public const string PurviewCasesInventoryScope = "security-purview-cases";
    public const string PurviewRetentionInventoryScope = "security-purview-retention";
    public const string AzureServiceHealthInventoryScope = "security-azure-service-health";
    public const string SentinelIncidentsInventoryScope = "security-sentinel-incidents";
    public const string AzureAudience = "https://management.azure.com/";
    public const string AzureDelegatedScope = "https://management.azure.com/user_impersonation";
    public const string HybridDirectoryInventoryScope = "hybrid-directory";
    public const string TenantSwitchCapability = "tenancy.switch";
    public const string TenantCompareCapability = "tenancy.compare";
    public const string MspDelegatedReadCapability = "msp.delegated.read";
    public const string HybridDirectoryReadCapability = "hybrid.directory.read";
    public const string WorkerAssignmentReadCapability = "worker.assignment.read";
    public const string SovereignCloudReadCapability = "sovereign.cloud.read";
    public const string DirectoryRoleDefinitionsInventoryScope = "entra-role-definitions";
    public const string DirectoryRoleAssignmentsInventoryScope = "entra-role-assignments";
    public const string DirectoryRoleEligibilitiesInventoryScope = "entra-role-eligibilities";
    public const string AuthenticationMethodsInventoryScope = "entra-auth-methods";
    public const string GuestsInventoryScope = "entra-guests";
    public const string ConditionalAccessInventoryScope = "entra-conditional-access";
    public const string AccessReviewsInventoryScope = "entra-access-reviews";
    public const string ApplicationsInventoryScope = "entra-applications";
    public const string ServicePrincipalsInventoryScope = "entra-service-principals";
    public const string ConsentGrantsInventoryScope = "entra-consent-grants";
    public const string TeamsInventoryScope = "collaboration-teams";
    public const string ChannelsInventoryScope = "collaboration-channels";
    public const string SharePointInventoryScope = "collaboration-sharepoint";
    public const string OneDriveInventoryScope = "collaboration-onedrive";
    public const string ExchangeMailFlowInventoryScope = "exchange-mailflow";
    public const string ExchangeDomainHealthInventoryScope = "exchange-domain-health";
    public const string ManagedDevicesInventoryScope = "devices-managed";
    public const string DirectoryDevicesInventoryScope = "devices-directory";
    public const string AutopilotDevicesInventoryScope = "devices-autopilot";
    public const string DeviceComplianceInventoryScope = "devices-compliance";
    public const string DeviceConfigurationsInventoryScope = "devices-configurations";
    public const string DeviceApplicationsInventoryScope = "devices-applications";
    public const string TeamsReadCapability = "collaboration.teams.read";
    public const string ChannelsReadCapability = "collaboration.channels.read";
    public const string TeamsPolicyReadCapability = "collaboration.teamPolicies.read";
    public const string SharePointReadCapability = "collaboration.sharepoint.read";
    public const string OneDriveReadCapability = "collaboration.onedrive.read";
    public const string MailFlowReadCapability = "exchange.mailflow.read";
    public const string AcceptedDomainReadCapability = "exchange.acceptedDomains.read";
    public const string EmailAuthenticationReadCapability = "exchange.emailAuthentication.read";
    public const string DnsHealthReadCapability = "collaboration.dnsHealth.read";
    public const string CertificateHealthReadCapability = "collaboration.certificateHealth.read";
    public const string ExchangeCollaborationInventoryOperationCode = "ExchangeOnline.Collaboration.Inventory.V1";
    public const string ManagedDeviceReadCapability = "intune.managedDevices.read";
    public const string DirectoryDeviceReadCapability = "entra.devices.read";
    public const string AutopilotDeviceReadCapability = "intune.autopilot.read";
    public const string DeviceComplianceReadCapability = "intune.compliance.read";
    public const string DeviceConfigurationReadCapability = "intune.configuration.read";
    public const string DeviceApplicationReadCapability = "intune.applications.read";
    public const string DeviceSyncCapability = "intune.device.sync";
    public const string DeviceRestartCapability = "intune.device.restart";
    public const string SyncDeviceActionCode = "ACT-DEVICE-001";
    public const string RestartDeviceActionCode = "ACT-DEVICE-002";
    public const int DeviceActionVersion = 1;

    public const string EnableUserActionCode = "ACT-USER-002";
    public const string RevokeSessionsActionCode = "ACT-USER-003";
    public const string SetUsageLocationActionCode = "ACT-USER-004";
    public const string UpdateUserProfileActionCode = "ACT-USER-005";
    public const string CreateUserActionCode = "ACT-USER-006";
    public const string AddGroupMemberActionCode = "ACT-GROUP-001";
    public const string RemoveGroupMemberActionCode = "ACT-GROUP-002";
    public const string RefreshObjectActionCode = "ACT-SYNC-001";
    public const string AssignLicenseActionCode = "ACT-LIC-001";
    public const string RemoveLicenseActionCode = "ACT-LIC-002";
    public const int LicenseActionVersion = 1;
    public const string LicenseReadCapability = "license.read";
    public const string LicenseAssignCapability = "license.assign";
    public const string LicenseProviderOperationCode = "MicrosoftGraph.Licensing.AssignLicense";
    public const int LicenseProviderOperationVersion = 1;
    public const int MailboxActionVersion = 1;
    public const string MailboxReadCapability = "mailbox.read";
    public const string MailboxDelegationReadCapability = "mailbox.delegation.read";
    public const string MailboxDelegationManageCapability = "mailbox.delegation.manage";
    public const string MailboxAliasManageCapability = "mailbox.alias.manage";
    public const string MailboxForwardingReadCapability = "mailbox.forwarding.read";
    public const string MailboxForwardingManageCapability = "mailbox.forwarding.manage";
    public const string MailboxAutoReplyManageCapability = "mailbox.autoReply.manage";
    public const string MailboxTypeManageCapability = "mailbox.type.manage";
    public const string ExchangeMailboxOperationCode = "ExchangeOnline.Mailbox.Execute";
    public const int ExchangeMailboxOperationVersion = 1;
    public const string ConfigureMailboxForwardingActionCode = "ACT-MBX-011";
    public const string ConfigureMailboxAutoReplyActionCode = "ACT-MBX-012";
    public const string AzureResourceReadCapability = "azure.resource.read";
    public const string AzureVmOperateCapability = "azure.vm.operate";
    public const string AzureRbacReadCapability = "azure.rbac.read";
    public const string AzurePolicyReadCapability = "azure.policy.read";
    public const string AzureLocksReadCapability = "azure.locks.read";
    public const string AzureNetworkExposureReadCapability = "azure.networkExposure.read";
    public const string AzureAdvisorReadCapability = "azure.advisor.read";
    public const string AzureBackupReadCapability = "azure.backup.read";
    public const string AzureHygieneReadCapability = "azure.hygiene.read";
    public const string AzureBudgetsReadCapability = "azure.budgets.read";
    public const string AzureCostReadCapability = "azure.cost.read";
    public const string AzureOptimizationReadCapability = "azure.optimization.read";
    public const string M365ServiceHealthReadCapability = "serviceHealth.m365.read";
    public const string AzureServiceHealthReadCapability = "serviceHealth.azure.read";
    public const string DefenderIncidentsReadCapability = "security.defender.incidents.read";
    public const string DefenderAlertsReadCapability = "security.defender.alerts.read";
    public const string PurviewCasesReadCapability = "security.purview.cases.read";
    public const string PurviewRetentionReadCapability = "security.purview.retention.read";
    public const string SentinelIncidentsReadCapability = "security.sentinel.incidents.read";
    public const string SecurityIncidentReadCapability = "security.incident.read";
    public const string SecurityIncidentManageCapability = "security.incident.manage";
    public const string SecurityEvidenceReadCapability = "security.evidence.read";
    public const string SecurityEvidenceCaptureCapability = "security.evidence.capture";
    public const string SecurityContainmentCapability = "security.containment.execute";
    public const string StartContainmentActionCode = "ACT-INC-003";
    public const int SecurityOperationsVersion = 1;
    public const string ConfigurationReadCapability = "configuration.read";
    public const string ConfigurationSnapshotCaptureCapability = "configuration.snapshot.capture";
    public const string ConfigurationBaselineManageCapability = "configuration.baseline.manage";
    public const string ConfigurationDriftEvaluateCapability = "configuration.drift.evaluate";
    public const string ConfigurationRestoreExecuteCapability = "configuration.restore.execute";
    public const string RecoveryPlaybookRunCapability = "recovery.playbook.run";
    public const string IntelligenceSearchCapability = "intelligence.search.read";
    public const string IntelligenceSummaryCapability = "intelligence.summary.read";
    public const string IntelligenceDiagnosticsCapability = "intelligence.diagnostics.read";
    public const string IntelligenceReportCapability = "intelligence.report.generate";
    public const int IntelligenceVersion = 1;
    public const string ConfigurationChangeWorkflowCode = "WF-CFG-001";
    public const string ConfigurationDriftWorkflowCode = "WF-CFG-002";
    public const string TenantLockoutPlaybookCode = "WF-DR-001";
    public const string PlatformRestorePlaybookCode = "WF-DR-002";
    public const int ConfigurationRecoveryVersion = 1;
    public const string StartAzureVmActionCode = "ACT-AZVM-001";
    public const string DeallocateAzureVmActionCode = "ACT-AZVM-002";
    public const string RestartAzureVmActionCode = "ACT-AZVM-003";
    public const int AzureVmActionVersion = 1;
    public const string AzureVmOperationCode = "Azure.VirtualMachine.Execute";
    public const int AzureVmOperationVersion = 1;
    public const string OnboardingWorkflowCode = "WF-ONB-001";
    public const string OffboardingWorkflowCode = "WF-OFF-001";
    public const string BulkLicensingWorkflowCode = "WF-BULK-LIC-001";
    public const string HealthWorkflowCode = "WF-HEALTH-001";
    public const int WorkflowVersion = 1;
    public const int HealthWorkflowVersion = 2;
    public const string ScheduleActionCode = "ACT-SCHED-001";
    public const int ScheduleActionVersion = 1;
    public const string NotificationActionCode = "ACT-NOTIFY-001";
    public const int NotificationActionVersion = 1;

    public static readonly IReadOnlySet<string> ProviderCodes = new HashSet<string>(
        [MockProviderCode, GraphProviderCode, ExchangeProviderCode, AzureProviderCode],
        StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> IdentityGovernanceInventoryScopes =
        new HashSet<string>(
            [
                DirectoryRoleDefinitionsInventoryScope,
                DirectoryRoleAssignmentsInventoryScope,
                DirectoryRoleEligibilitiesInventoryScope,
                AuthenticationMethodsInventoryScope,
                GuestsInventoryScope,
                ConditionalAccessInventoryScope,
                AccessReviewsInventoryScope,
                ApplicationsInventoryScope,
                ServicePrincipalsInventoryScope,
                ConsentGrantsInventoryScope
            ],
            StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> GraphCollaborationInventoryScopes =
        new HashSet<string>(
            [
                TeamsInventoryScope,
                ChannelsInventoryScope,
                SharePointInventoryScope,
                OneDriveInventoryScope
            ],
            StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> ExchangeCollaborationInventoryScopes =
        new HashSet<string>(
            [
                ExchangeMailFlowInventoryScope,
                ExchangeDomainHealthInventoryScope
            ],
            StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> DeviceInventoryScopes =
        new HashSet<string>(
            [
                ManagedDevicesInventoryScope,
                DirectoryDevicesInventoryScope,
                AutopilotDevicesInventoryScope,
                DeviceComplianceInventoryScope,
                DeviceConfigurationsInventoryScope,
                DeviceApplicationsInventoryScope
            ],
            StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> AzureGovernanceInventoryScopes =
        new HashSet<string>(
            [
                AzureRbacInventoryScope,
                AzurePolicyInventoryScope,
                AzureLocksInventoryScope,
                AzureNetworkExposureInventoryScope,
                AzureAdvisorInventoryScope,
                AzureBackupInventoryScope,
                AzureHygieneInventoryScope,
                AzureBudgetsInventoryScope,
                AzureCostAllocationInventoryScope,
                AzureOptimizationInventoryScope
            ],
            StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> GraphSecurityOperationsInventoryScopes =
        new HashSet<string>(
            [
                M365ServiceHealthInventoryScope,
                DefenderIncidentsInventoryScope,
                DefenderAlertsInventoryScope,
                PurviewCasesInventoryScope,
                PurviewRetentionInventoryScope
            ],
            StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> AzureSecurityOperationsInventoryScopes =
        new HashSet<string>(
            [
                AzureServiceHealthInventoryScope,
                SentinelIncidentsInventoryScope
            ],
            StringComparer.Ordinal);

    public static readonly Guid MockTenantId = DeterministicGuid.Create("mcop:tenant:northwind-cloud-lab");
    public static readonly Guid MockCustomerTenantId = DeterministicGuid.Create("mcop:tenant:fabrikam-customer-lab");
    public static readonly Guid MockActorId = DeterministicGuid.Create("mcop:actor:alex-admin");
    public static readonly Guid MockPlatformSessionId = DeterministicGuid.Create("mcop:platform-session:alex-admin");
    public const string MockActorDirectoryExternalId = "mock-directory-alex-admin";
}

public static class DeterministicGuid
{
    public static Guid Create(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        Span<byte> guidBytes = stackalloc byte[16];
        bytes.AsSpan(0, 16).CopyTo(guidBytes);
        guidBytes[7] = (byte)((guidBytes[7] & 0x0F) | 0x40);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        return new Guid(guidBytes);
    }
}
