using Mcop.Domain;

namespace Mcop.Domain.Tests;

public sealed class IntelligenceQueryPolicyTests
{
    [Fact]
    public void Plan_ProducesDeterministicAllowlistedReadPlan()
    {
        var first = IntelligenceQueryPolicy.Plan(
            "Zoek alle uitgeschakelde gebruikers met naam 'Mila Jansen'");
        var second = IntelligenceQueryPolicy.Plan(
            "  Zoek   alle uitgeschakelde gebruikers met naam 'Mila Jansen' ");

        Assert.True(first.IsValid);
        Assert.True(second.IsValid);
        Assert.Equal("objects", first.Plan!.IntentCode);
        Assert.Equal(["identity.user"], first.Plan.ObjectTypes);
        Assert.Equal(["disabled"], first.Plan.Statuses);
        Assert.Equal("Mila Jansen", first.Plan.SearchText);
        Assert.Equal(25, first.Plan.MaxResults);
        Assert.Equal(first.Plan.Fingerprint, second.Plan!.Fingerprint);
    }

    [Fact]
    public void Plan_MapsFindingSeverityWithoutProducingAnExecutableLanguage()
    {
        var result = IntelligenceQueryPolicy.Plan("Toon open kritieke findings");

        Assert.True(result.IsValid);
        Assert.Equal("findings", result.Plan!.IntentCode);
        Assert.Equal(["open"], result.Plan.Statuses);
        Assert.Equal(["critical"], result.Plan.Severities);
        Assert.Empty(result.Plan.ObjectTypes);
    }

    [Theory]
    [InlineData("access_token=fictional-value")]
    [InlineData("Authorization: Bearer fictional-value")]
    [InlineData("client_secret: fictional-value")]
    public void Plan_RejectsSecretLikeMaterial(string input)
    {
        var result = IntelligenceQueryPolicy.Plan(input);

        Assert.False(result.IsValid);
        Assert.Equal("intelligence.sensitiveInputRejected", result.ErrorCode);
        Assert.Null(result.Plan);
    }

    [Fact]
    public void Plan_RejectsPrivateKeyHeaderMaterial()
    {
        var result = IntelligenceQueryPolicy.Plan(
            string.Concat("-----BEGIN ", "PRIVATE KEY-----"));

        Assert.False(result.IsValid);
        Assert.Equal("intelligence.sensitiveInputRejected", result.ErrorCode);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("")]
    public void Plan_RejectsUnsafeLengths(string input)
    {
        var result = IntelligenceQueryPolicy.Plan(input);

        Assert.False(result.IsValid);
        Assert.Equal("intelligence.queryLength", result.ErrorCode);
    }
}
