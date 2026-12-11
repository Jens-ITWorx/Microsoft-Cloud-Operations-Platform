using Mcop.Domain;

namespace Mcop.ProviderContract.Tests;

public sealed class IntelligenceProviderBoundaryTests
{
    [Fact]
    public void IntelligenceCapabilities_ArePlatformReadOnlyAndRequireNoExternalProviderPermission()
    {
        var expectedCodes = new[]
        {
            McopConstants.IntelligenceSearchCapability,
            McopConstants.IntelligenceSummaryCapability,
            McopConstants.IntelligenceDiagnosticsCapability,
            McopConstants.IntelligenceReportCapability
        };
        var rules = M2CapabilityCatalog.Rules
            .Where(item => expectedCodes.Contains(item.Code, StringComparer.Ordinal))
            .ToArray();

        Assert.Equal(expectedCodes.Length, rules.Length);
        Assert.All(rules, rule =>
        {
            Assert.Equal("platform", rule.Provider);
            Assert.False(rule.IsWrite);
            Assert.False(rule.Experimental);
            Assert.Empty(rule.RequiredPermissions);
            Assert.Empty(rule.RequiredDirectoryRoles);
            Assert.Empty(rule.RequiredLicenses);
            Assert.Empty(rule.RequiredPlatformRoles);
        });
    }

    [Fact]
    public void IntelligenceCatalog_DoesNotIntroduceAnExecutorOrExternalModelProvider()
    {
        Assert.DoesNotContain(
            M2CapabilityCatalog.Rules,
            rule => rule.Code.StartsWith("intelligence.", StringComparison.Ordinal)
                && (rule.Provider != "platform" || rule.IsWrite));
        Assert.DoesNotContain(
            M2CapabilityCatalog.Rules,
            rule => rule.Code.Contains("execute", StringComparison.OrdinalIgnoreCase)
                && rule.Code.StartsWith("intelligence.", StringComparison.Ordinal));
    }
}
