using System.Text.Json;
using Mcop.Domain;

namespace Mcop.Domain.Tests;

public sealed class WorkflowCatalogTests
{
    [Fact]
    public void WorkflowDefinitions_AreVersionedImmutableAndReferenceAllowlistedActions()
    {
        Assert.Equal(5, M7WorkflowCatalog.Definitions.Count);
        Assert.Equal(
            M7WorkflowCatalog.Definitions.Count,
            M7WorkflowCatalog.Definitions.Select(item => (item.Code, item.Version)).Distinct().Count());
        Assert.All(M7WorkflowCatalog.Definitions, definition =>
        {
            Assert.True(definition.Version >= 1);
            Assert.Equal(64, M7WorkflowCatalog.Hash(definition).Length);
            Assert.NotEmpty(definition.Steps);
            Assert.Equal(
                definition.Steps.Count,
                definition.Steps.Select(step => step.Id).Distinct(StringComparer.Ordinal).Count());
            Assert.All(
                definition.Steps.Where(step => step.Mutating),
                step => Assert.StartsWith("ACT-", step.ActionCode, StringComparison.Ordinal));
            _ = JsonDocument.Parse(M7WorkflowCatalog.Serialize(definition));
        });
    }

    [Fact]
    public void HealthV1_RemainsImmutableWhileV2ActivatesSafeReconciliation()
    {
        var baseline = M7WorkflowCatalog.Required(McopConstants.HealthWorkflowCode, 1);
        var active = M7WorkflowCatalog.Required(
            McopConstants.HealthWorkflowCode,
            McopConstants.HealthWorkflowVersion);

        Assert.Equal("unavailable", baseline.Availability);
        Assert.Equal("available", active.Availability);
        Assert.Equal(McopConstants.HealthWorkflowVersion, active.Version);
        Assert.Contains(active.Steps, step =>
            step.Id == "reconcile-findings"
            && step.ActionCode == "ACT-FND-003"
            && step.Mutating);
        Assert.DoesNotContain(active.Steps, step =>
            step.ActionCode?.Contains("remediat", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public void OnboardingAndOffboarding_ContainDurabilitySafetyAndReportSteps()
    {
        var onboarding = M7WorkflowCatalog.Required(McopConstants.OnboardingWorkflowCode, 1);
        var offboarding = M7WorkflowCatalog.Required(McopConstants.OffboardingWorkflowCode, 1);

        Assert.Contains(onboarding.Steps, step => step.Id == "wait-user" && step.Retryable);
        Assert.Contains(onboarding.Steps, step => step.Id == "wait-mailbox" && step.Retryable);
        Assert.Contains(onboarding.Steps, step =>
            step.Id == "create-user"
            && step.ActionCode == McopConstants.CreateUserActionCode
            && step.Compensatable);
        Assert.Contains(offboarding.Steps, step => step.Id == "protected-check");
        Assert.Contains(offboarding.Steps, step =>
            step.Id == "revoke-sessions"
            && !step.Compensatable);
        Assert.Equal("export", onboarding.Steps[^1].Type);
        Assert.Equal("export", offboarding.Steps[^1].Type);
        Assert.DoesNotContain(
            onboarding.Steps.Concat(offboarding.Steps),
            step => step.ActionCode?.Contains("DELETE", StringComparison.OrdinalIgnoreCase) == true);
    }
}
