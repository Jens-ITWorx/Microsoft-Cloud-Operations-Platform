using Mcop.Domain;

namespace Mcop.Domain.Tests;

public sealed class DisableUserPolicyTests
{
    private static readonly UserStateSnapshot NormalUser = new(
        Guid.NewGuid(),
        McopConstants.MockTenantId,
        "mock-user-001",
        "Mila Jansen",
        "cloud",
        true,
        1,
        false,
        null);

    [Fact]
    public void Fingerprint_changes_when_provider_version_changes()
    {
        var first = DisableUserFingerprint.Create(NormalUser, "Servicedeskcontrole");
        var changed = DisableUserFingerprint.Create(
            NormalUser with { ProviderVersion = 2 },
            "Servicedeskcontrole");

        Assert.NotEqual(first, changed);
    }

    [Fact]
    public void Fingerprint_is_stable_for_equal_intent()
    {
        var first = DisableUserFingerprint.Create(NormalUser, "  Servicedeskcontrole  ");
        var second = DisableUserFingerprint.Create(NormalUser, "Servicedeskcontrole");

        Assert.Equal(first, second);
    }

    [Fact]
    public void Current_actor_is_blocked()
    {
        var target = NormalUser with { ExternalId = McopConstants.MockActorDirectoryExternalId };

        var result = DisableUserPolicy.Evaluate(
            target,
            McopConstants.MockActorDirectoryExternalId,
            capabilityAvailable: true,
            actorRoleAllowed: true);

        Assert.True(result.Blocked);
        Assert.Equal("protected.currentActor", result.BlockCode);
    }

    [Theory]
    [InlineData("BlockWrite")]
    [InlineData("Immutable")]
    public void Protected_object_is_blocked(string level)
    {
        var result = DisableUserPolicy.Evaluate(
            NormalUser with { ProtectionLevel = level },
            "different-actor",
            capabilityAvailable: true,
            actorRoleAllowed: true);

        Assert.True(result.Blocked);
        Assert.Equal("protected.object", result.BlockCode);
    }

    [Fact]
    public void Hybrid_source_is_read_only()
    {
        var result = DisableUserPolicy.Evaluate(
            NormalUser with { SourceOfAuthority = "hybrid" },
            "different-actor",
            capabilityAvailable: true,
            actorRoleAllowed: true);

        Assert.True(result.Blocked);
        Assert.Equal("sourceOfAuthority.readOnly", result.BlockCode);
    }

    [Fact]
    public void Missing_capability_is_blocked()
    {
        var result = DisableUserPolicy.Evaluate(
            NormalUser,
            "different-actor",
            capabilityAvailable: false,
            actorRoleAllowed: true);

        Assert.True(result.Blocked);
        Assert.Equal("capability.unavailable", result.BlockCode);
    }

    [Fact]
    public void Privileged_user_is_allowed_with_warning_when_not_protected()
    {
        var result = DisableUserPolicy.Evaluate(
            NormalUser with { IsPrivileged = true },
            "different-actor",
            capabilityAvailable: true,
            actorRoleAllowed: true);

        Assert.False(result.Blocked);
        Assert.Single(result.Warnings);
    }
}
