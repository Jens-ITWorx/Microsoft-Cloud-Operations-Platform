using Mcop.Domain;

namespace Mcop.Domain.Tests;

public sealed class ProtectedObjectPolicyTests
{
    [Theory]
    [InlineData(null, false, false, false)]
    [InlineData("Observe", false, false, false)]
    [InlineData("StrongConfirm", false, false, true)]
    [InlineData("BlockBulk", false, false, false)]
    [InlineData("BlockBulk", true, true, false)]
    [InlineData("BlockWrite", false, true, false)]
    [InlineData("Immutable", false, true, false)]
    [InlineData("Unknown", false, true, false)]
    public void ProtectionLevels_FailClosedAndDifferentiateBulk(
        string? level,
        bool bulk,
        bool blocked,
        bool requiresStrongConfirmation)
    {
        var decision = ProtectedObjectPolicy.Evaluate(level, bulk);

        Assert.Equal(blocked, decision.Blocked);
        Assert.Equal(requiresStrongConfirmation, decision.RequiresStrongConfirmation);
    }
}
