using Mcop.Domain;

namespace Mcop.Application;

internal static class ObjectReadAuthorization
{
    private const string HelpdeskOperatorRole = "Helpdesk Operator";

    private static readonly string[] UserReaders =
    [
        HelpdeskOperatorRole,
        McopConstants.CloudAdministratorRole,
        McopConstants.SecurityAdministratorRole,
        McopConstants.AuditorRole,
        McopConstants.PlatformAdministratorRole
    ];

    private static readonly string[] BusinessReaders =
    [
        HelpdeskOperatorRole,
        McopConstants.CloudAdministratorRole,
        McopConstants.SecurityAdministratorRole,
        McopConstants.AuditorRole
    ];

    private static readonly string[] AdministrativeReaders =
    [
        McopConstants.CloudAdministratorRole,
        McopConstants.SecurityAdministratorRole,
        McopConstants.AuditorRole
    ];

    private static readonly string[] GovernanceReaders =
    [
        McopConstants.CloudAdministratorRole,
        McopConstants.SecurityAdministratorRole,
        McopConstants.AuditorRole,
        McopConstants.PlatformAdministratorRole
    ];

    private static readonly IReadOnlyDictionary<string, ObjectReadRule> Rules =
        new Dictionary<string, ObjectReadRule>(StringComparer.Ordinal)
        {
            ["identity.user"] = Rule("user.read", UserReaders),
            ["identity.group"] = Rule("group.members.read", BusinessReaders),
            ["licensing.sku"] = Rule(McopConstants.LicenseReadCapability, BusinessReaders),
            ["licensing.assignment"] = Rule(McopConstants.LicenseReadCapability, BusinessReaders),
            ["exchange.mailbox"] = Rule(McopConstants.MailboxReadCapability, BusinessReaders),

            ["azure.subscription"] = Rule(McopConstants.AzureResourceReadCapability, AdministrativeReaders),
            ["azure.resourceGroup"] = Rule(McopConstants.AzureResourceReadCapability, AdministrativeReaders),
            ["azure.resource"] = Rule(McopConstants.AzureResourceReadCapability, AdministrativeReaders),
            ["azure.virtualMachine"] = Rule(McopConstants.AzureResourceReadCapability, AdministrativeReaders),

            ["identity.directoryRole"] = Rule("entra.roles.read", GovernanceReaders),
            ["identity.roleAssignment"] = Rule("entra.pim.read", GovernanceReaders),
            ["identity.roleEligibility"] = Rule("entra.pim.read", GovernanceReaders),
            ["identity.authenticationRegistration"] = Rule("entra.authMethods.read", GovernanceReaders),
            ["identity.guest"] = Rule("entra.guests.read", GovernanceReaders),
            ["identity.conditionalAccessPolicy"] = Rule("entra.conditionalAccess.read", GovernanceReaders),
            ["identity.accessReview"] = Rule("entra.accessReviews.read", GovernanceReaders),
            ["identity.application"] = Rule("application.read", GovernanceReaders),
            ["identity.servicePrincipal"] = Rule("application.read", GovernanceReaders),
            ["identity.delegatedConsentGrant"] = Rule("application.consent.read", GovernanceReaders),
            ["identity.applicationConsentGrant"] = Rule("application.consent.read", GovernanceReaders),
            ["identity.applicationCredential"] = Rule("application.credentials.read", GovernanceReaders),

            ["hybrid.user"] = Rule(McopConstants.HybridDirectoryReadCapability, GovernanceReaders),
            ["hybrid.group"] = Rule(McopConstants.HybridDirectoryReadCapability, GovernanceReaders),
            ["hybrid.computer"] = Rule(McopConstants.HybridDirectoryReadCapability, GovernanceReaders),
            ["hybrid.syncConnector"] = Rule(McopConstants.HybridDirectoryReadCapability, GovernanceReaders),

            ["collaboration.team"] = Rule(McopConstants.TeamsReadCapability, AdministrativeReaders),
            ["collaboration.channel"] = Rule(McopConstants.ChannelsReadCapability, AdministrativeReaders),
            ["collaboration.channelMembership"] = Rule(McopConstants.ChannelsReadCapability, AdministrativeReaders),
            ["collaboration.teamPolicy"] = Rule(McopConstants.TeamsPolicyReadCapability, AdministrativeReaders),
            ["collaboration.sharePointSite"] = Rule(McopConstants.SharePointReadCapability, AdministrativeReaders),
            ["collaboration.oneDriveAccount"] = Rule(McopConstants.OneDriveReadCapability, AdministrativeReaders),
            ["exchange.transportRule"] = Rule(McopConstants.MailFlowReadCapability, AdministrativeReaders),
            ["exchange.inboundConnector"] = Rule(McopConstants.MailFlowReadCapability, AdministrativeReaders),
            ["exchange.outboundConnector"] = Rule(McopConstants.MailFlowReadCapability, AdministrativeReaders),
            ["exchange.acceptedDomain"] = Rule(McopConstants.AcceptedDomainReadCapability, AdministrativeReaders),
            ["exchange.dkimConfig"] = Rule(McopConstants.EmailAuthenticationReadCapability, AdministrativeReaders),
            ["exchange.emailAuthentication"] = Rule(McopConstants.EmailAuthenticationReadCapability, AdministrativeReaders),
            ["collaboration.dnsHealth"] = Rule(McopConstants.DnsHealthReadCapability, AdministrativeReaders),
            ["collaboration.certificateHealth"] = Rule(McopConstants.CertificateHealthReadCapability, AdministrativeReaders),

            ["device.managed"] = Rule(McopConstants.ManagedDeviceReadCapability, AdministrativeReaders),
            ["device.directory"] = Rule(McopConstants.DirectoryDeviceReadCapability, AdministrativeReaders),
            ["device.autopilotIdentity"] = Rule(McopConstants.AutopilotDeviceReadCapability, AdministrativeReaders),
            ["device.compliancePolicy"] = Rule(McopConstants.DeviceComplianceReadCapability, AdministrativeReaders),
            ["device.configurationProfile"] = Rule(McopConstants.DeviceConfigurationReadCapability, AdministrativeReaders),
            ["device.application"] = Rule(McopConstants.DeviceApplicationReadCapability, AdministrativeReaders),

            ["azure.roleAssignment"] = Rule(McopConstants.AzureRbacReadCapability, AdministrativeReaders),
            ["azure.policyAssignment"] = Rule(McopConstants.AzurePolicyReadCapability, AdministrativeReaders),
            ["azure.resourceLock"] = Rule(McopConstants.AzureLocksReadCapability, AdministrativeReaders),
            ["azure.networkExposure"] = Rule(McopConstants.AzureNetworkExposureReadCapability, AdministrativeReaders),
            ["azure.advisorRecommendation"] = Rule(McopConstants.AzureAdvisorReadCapability, AdministrativeReaders),
            ["azure.backupProtection"] = Rule(McopConstants.AzureBackupReadCapability, AdministrativeReaders),
            ["azure.hygieneCandidate"] = Rule(McopConstants.AzureHygieneReadCapability, AdministrativeReaders),
            ["azure.budget"] = Rule(McopConstants.AzureBudgetsReadCapability, AdministrativeReaders),
            ["azure.costAllocation"] = Rule(McopConstants.AzureCostReadCapability, AdministrativeReaders),
            ["azure.optimizationProposal"] = Rule(McopConstants.AzureOptimizationReadCapability, AdministrativeReaders),

            ["service.m365Health"] = Rule(McopConstants.M365ServiceHealthReadCapability, AdministrativeReaders),
            ["service.azureHealth"] = Rule(McopConstants.AzureServiceHealthReadCapability, AdministrativeReaders),
            ["security.defenderIncident"] = Rule(McopConstants.DefenderIncidentsReadCapability, AdministrativeReaders),
            ["security.defenderAlert"] = Rule(McopConstants.DefenderAlertsReadCapability, AdministrativeReaders),
            ["security.purviewCase"] = Rule(McopConstants.PurviewCasesReadCapability, AdministrativeReaders),
            ["security.purviewRetentionLabel"] = Rule(McopConstants.PurviewRetentionReadCapability, AdministrativeReaders),
            ["security.sentinelIncident"] = Rule(McopConstants.SentinelIncidentsReadCapability, AdministrativeReaders)
        };

    /// <summary>
    /// Beperkt relaties tot de exemplaren waarvan de actor het doelobject ook
    /// rechtstreeks mag opvragen. Uitsluitend voor projecties naar de client:
    /// fingerprints, impactanalyse en veiligheidswaarschuwingen moeten op de
    /// volledige set blijven werken.
    /// </summary>
    public static IReadOnlyList<IdentityRelationshipData> ReadableRelationships(
        ActorContext actor,
        SessionData session,
        IReadOnlyList<IdentityRelationshipData> relationships) =>
        relationships.Where(item => CanRead(actor, session, item.Target)).ToArray();

    public static bool CanRead(ActorContext actor, SessionData session, ManagedObject item)
    {
        if (item.DeletedAt is not null || !Rules.TryGetValue(item.ObjectType, out var rule))
        {
            return false;
        }

        return TenantGrantAuthorization.AllowsObject(session, item.ObjectType)
            && rule.Roles.Any(role => actor.Roles.Contains(role, StringComparer.Ordinal))
            && session.Capabilities.Any(capability =>
                capability.Code == rule.CapabilityCode
                && capability.Availability is "available" or "readOnly");
    }

    private static ObjectReadRule Rule(string capabilityCode, params string[] roles) =>
        new(capabilityCode, roles);

    private sealed record ObjectReadRule(string CapabilityCode, IReadOnlyList<string> Roles);
}
