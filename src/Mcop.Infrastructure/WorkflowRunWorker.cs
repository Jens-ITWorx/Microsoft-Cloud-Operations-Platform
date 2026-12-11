using Mcop.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mcop.Infrastructure;

public sealed class WorkflowRunWorker(
    IServiceScopeFactory scopeFactory,
    IClock clock,
    IHostedLoopLivenessRegistry liveness,
    ILogger<WorkflowRunWorker> logger) : BackgroundService
{
    private readonly string workerId = $"workflow-{Guid.NewGuid():N}";
    private readonly IdleBackoff backoff = new(
        TimeSpan.FromMilliseconds(150),
        HostedLoopPolicy.MaximumIdleDelay);
    private DateTimeOffset nextReconcileAt = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        liveness.Heartbeat(PlatformHostedLoops.Workflow);
        while (!stoppingToken.IsCancellationRequested)
        {
            liveness.Heartbeat(PlatformHostedLoops.Workflow);
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<IWorkflowStore>();
                var now = clock.UtcNow;
                if (now >= nextReconcileAt)
                {
                    await store.ReconcileExpiredStepLeasesAsync(now, stoppingToken);
                    nextReconcileAt = now.Add(WorkflowStepDurabilityPolicy.ReconcileInterval);
                }

                await store.HandlePendingCancellationAsync(clock.UtcNow, stoppingToken);
                var claim = await store.ClaimNextStepAsync(workerId, clock.UtcNow, stoppingToken);
                if (claim is null)
                {
                    await Task.Delay(backoff.Next(), stoppingToken);
                    continue;
                }

                backoff.Reset();

                var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
                using var actor = actorScope.Push(claim.Actor);
                var executor = scope.ServiceProvider.GetRequiredService<IWorkflowOperationExecutor>();
                WorkflowStepOutcome outcome;
                try
                {
                    liveness.Heartbeat(PlatformHostedLoops.Workflow);
                    if (claim.Step.Mutating)
                    {
                        await store.MarkStepEffectStartedAsync(claim, clock.UtcNow, stoppingToken);
                    }

                    outcome = await RunWithHeartbeatAsync(
                        claim,
                        cancellationToken => executor.ExecuteAsync(claim, cancellationToken),
                        stoppingToken);
                    liveness.Heartbeat(PlatformHostedLoops.Workflow);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (WorkflowStepCancellationSignalException)
                {
                    outcome = new WorkflowStepOutcome(
                        claim.Step.Mutating ? "needsManualIntervention" : "cancelled",
                        new Dictionary<string, object?>(),
                        new Dictionary<string, object?>(),
                        claim.Step.Mutating
                            ? "Cancellation werd tijdens een mogelijk muterend effect aangevraagd; handmatige validatie is vereist."
                            : "De niet-muterende workflowstap stopte op het veilige cancellationpunt.",
                        "workflow.cancellationRequested",
                        false);
                }
                catch (McopProblemException exception) when (exception.Code == "workflow.cancellationRequested")
                {
                    outcome = new WorkflowStepOutcome(
                        "cancelled",
                        new Dictionary<string, object?>(),
                        new Dictionary<string, object?>(),
                        "De workflowstap stopte vóór een muterend effect kon starten.",
                        exception.Code,
                        false);
                }
                catch (McopProblemException exception)
                {
                    outcome = new WorkflowStepOutcome(
                        claim.Step.Mutating ? "needsManualIntervention" : "failed",
                        new Dictionary<string, object?>(),
                        new Dictionary<string, object?>(),
                        claim.Step.Mutating
                            ? "De muterende executor stopte zonder betrouwbare terminale uitkomst; handmatige validatie is vereist."
                            : exception.Detail,
                        exception.Code,
                        false);
                }
                catch (Exception exception)
                {
                    logger.LogError(
                        exception,
                        "Workflow step {WorkflowRunId}/{StepId} failed without input or provider payload logging.",
                        claim.Run.Id,
                        claim.Step.StepId);
                    outcome = new WorkflowStepOutcome(
                        claim.Step.Mutating ? "needsManualIntervention" : "failed",
                        new Dictionary<string, object?>(),
                        new Dictionary<string, object?>(),
                        claim.Step.Mutating
                            ? "Een muterend effect kan niet worden uitgesloten; handmatige validatie is vereist."
                            : "De workflowstap faalde veilig; raadpleeg de gecorreleerde serverdiagnostiek.",
                        claim.Step.Mutating
                            ? "workflow.mutatingOutcomeUnknown"
                            : "workflow.internalFailure",
                        !claim.Step.Mutating,
                        claim.Step.Mutating ? null : TimeSpan.FromSeconds(1));
                }

                await store.CompleteStepAsync(claim, outcome, clock.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Workflow worker loop failed without workflowinput logging.");
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }

    private async Task<WorkflowStepOutcome> RunWithHeartbeatAsync(
        WorkflowStepClaimData claim,
        Func<CancellationToken, Task<WorkflowStepOutcome>> operation,
        CancellationToken stoppingToken)
    {
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var heartbeat = HeartbeatLoopAsync(claim, operationCancellation, stoppingToken);
        try
        {
            var execution = operation(operationCancellation.Token);
            var completed = await Task.WhenAny(execution, heartbeat);
            if (completed == heartbeat)
            {
                await heartbeat;
            }

            return await execution;
        }
        finally
        {
            operationCancellation.Cancel();
            try
            {
                await heartbeat;
            }
            catch (OperationCanceledException) when (operationCancellation.IsCancellationRequested)
            {
                // Expected when execution completes before the next heartbeat.
            }
        }
    }

    private async Task HeartbeatLoopAsync(
        WorkflowStepClaimData claim,
        CancellationTokenSource operationCancellation,
        CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            operationCancellation.Token,
            stoppingToken);
        while (!linked.IsCancellationRequested)
        {
            await Task.Delay(WorkflowStepDurabilityPolicy.HeartbeatInterval, linked.Token);
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IWorkflowStore>()
                    .HeartbeatStepLeaseAsync(claim, clock.UtcNow, linked.Token);
                liveness.Heartbeat(PlatformHostedLoops.Workflow);
            }
            catch (McopProblemException error) when (error.Code == "workflow.cancellationRequested")
            {
                operationCancellation.Cancel();
                throw new WorkflowStepCancellationSignalException(error);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                operationCancellation.Cancel();
                throw new InvalidOperationException(
                    "De durable workflowlease kon niet worden verlengd; uitvoering wordt fail-closed gestopt.",
                    error);
            }
        }
    }

    private sealed class WorkflowStepCancellationSignalException(Exception innerException)
        : Exception("Workflowcancellation werd door de durable leaseheartbeat gesignaleerd.", innerException)
    {
    }
}
