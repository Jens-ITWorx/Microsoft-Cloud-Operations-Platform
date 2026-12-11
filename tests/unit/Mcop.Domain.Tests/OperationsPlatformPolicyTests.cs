using Mcop.Domain;

namespace Mcop.Domain.Tests;

public sealed class OperationsPlatformPolicyTests
{
    [Theory]
    [InlineData("low", false, false)]
    [InlineData("medium", true, true)]
    [InlineData("high", false, true)]
    [InlineData("critical", false, true)]
    public void HighRiskOrExplicitRequest_RequiresIndependentApproval(
        string risk,
        bool requested,
        bool expected) =>
        Assert.Equal(
            expected,
            OperationsPlatformPolicy.RequiresIndependentApproval(risk, requested));

    [Fact]
    public void ApprovalDecision_BindsActorExpiryStatusAndExactIntent()
    {
        var requester = Guid.NewGuid();
        var approver = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        Assert.True(OperationsPlatformPolicy.EvaluateApprovalDecision(
            requester,
            approver,
            "pending",
            now.AddMinutes(5),
            "intent-a",
            "intent-a",
            now).Allowed);
        Assert.Equal(
            "approval.separationRequired",
            OperationsPlatformPolicy.EvaluateApprovalDecision(
                requester,
                requester,
                "pending",
                now.AddMinutes(5),
                "intent-a",
                "intent-a",
                now).Code);
        Assert.Equal(
            "approval.expired",
            OperationsPlatformPolicy.EvaluateApprovalDecision(
                requester,
                approver,
                "pending",
                now,
                "intent-a",
                "intent-a",
                now).Code);
        Assert.Equal(
            "approval.intentChanged",
            OperationsPlatformPolicy.EvaluateApprovalDecision(
                requester,
                approver,
                "pending",
                now.AddMinutes(5),
                "intent-a",
                "intent-b",
                now).Code);
    }

    [Theory]
    [InlineData(true, "read-only", false, true)]
    [InlineData(false, "planning", true, false)]
    [InlineData(false, "change", false, false)]
    [InlineData(false, "change", true, true)]
    public void ScheduledExecution_IsReadbackOnlyOrMockChange(
        bool readbackOnly,
        string mode,
        bool mockProfile,
        bool expected) =>
        Assert.Equal(
            expected,
            OperationsPlatformPolicy.MayExecuteScheduledTarget(readbackOnly, mode, mockProfile));
}
