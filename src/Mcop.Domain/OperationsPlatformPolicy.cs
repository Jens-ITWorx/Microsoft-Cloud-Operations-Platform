namespace Mcop.Domain;

public sealed record ApprovalPolicyResult(bool Allowed, string? Code);

public static class OperationsPlatformPolicy
{
    public static bool RequiresIndependentApproval(string risk, bool requested) =>
        requested || risk is "high" or "critical";

    public static ApprovalPolicyResult EvaluateApprovalDecision(
        Guid requesterId,
        Guid approverId,
        string status,
        DateTimeOffset expiresAt,
        string approvalIntentHash,
        string currentIntentHash,
        DateTimeOffset now)
    {
        if (status != "pending")
        {
            return new ApprovalPolicyResult(false, "approval.notPending");
        }
        if (expiresAt <= now)
        {
            return new ApprovalPolicyResult(false, "approval.expired");
        }
        if (requesterId == approverId)
        {
            return new ApprovalPolicyResult(false, "approval.separationRequired");
        }
        if (!string.Equals(approvalIntentHash, currentIntentHash, StringComparison.Ordinal))
        {
            return new ApprovalPolicyResult(false, "approval.intentChanged");
        }
        return new ApprovalPolicyResult(true, null);
    }

    public static bool MayExecuteScheduledTarget(
        bool isReadbackOnly,
        string tenantMode,
        bool isMockProfile) =>
        isReadbackOnly || tenantMode == "change" && isMockProfile;
}
