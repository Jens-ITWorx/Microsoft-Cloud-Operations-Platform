using Mcop.Domain;

namespace Mcop.ProviderContract.Tests;

public sealed class ConfigurationRecoveryProviderBoundaryTests
{
    [Fact]
    public void SnapshotProfiles_ReuseExactReadContractsAndDoNotRegisterProviderRestoreWrites()
    {
        var conditionalAccess = Rule("entra.conditionalAccess.read");
        Assert.Equal(McopConstants.GraphProviderCode, conditionalAccess.Provider);
        Assert.Equal(["Policy.Read.All"], conditionalAccess.RequiredPermissions);

        var exchangeMailFlow = Rule(McopConstants.MailFlowReadCapability);
        Assert.Equal(McopConstants.ExchangeProviderCode, exchangeMailFlow.Provider);
        Assert.Equal(
            [
                "Exchange.Manage",
                "cmdlet:Get-TransportRule",
                "cmdlet:Get-InboundConnector",
                "cmdlet:Get-OutboundConnector"
            ],
            exchangeMailFlow.RequiredPermissions);

        var intuneConfiguration = Rule(McopConstants.DeviceConfigurationReadCapability);
        Assert.Equal(McopConstants.GraphProviderCode, intuneConfiguration.Provider);
        Assert.Equal(
            ["DeviceManagementConfiguration.Read.All"],
            intuneConfiguration.RequiredPermissions);

        var azurePolicy = Rule(McopConstants.AzurePolicyReadCapability);
        Assert.Equal(McopConstants.AzureProviderCode, azurePolicy.Provider);
        Assert.Equal(
            [
                "Microsoft.Authorization/policyAssignments/read",
                "Microsoft.PolicyInsights/policyStates/queryResults/action"
            ],
            azurePolicy.RequiredPermissions);

        var restore = Rule(McopConstants.ConfigurationRestoreExecuteCapability);
        Assert.Equal("platform", restore.Provider);
        Assert.True(restore.IsWrite);
        Assert.Empty(restore.RequiredPermissions);
        Assert.Equal([McopConstants.CloudAdministratorRole], restore.RequiredPlatformRoles);
        Assert.DoesNotContain(
            M2CapabilityCatalog.Rules,
            rule => rule.Code.StartsWith("configuration.restore.", StringComparison.Ordinal)
                && rule.Provider is McopConstants.GraphProviderCode
                    or McopConstants.ExchangeProviderCode
                    or McopConstants.AzureProviderCode);
    }

    private static CapabilityRule Rule(string code) =>
        M2CapabilityCatalog.Rules.Single(item => item.Code == code);
}
