using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mcop.Infrastructure;

public sealed class IdentityActionWorker(
    IServiceScopeFactory scopeFactory,
    IClock clock,
    IHostedLoopLivenessRegistry liveness,
    ILogger<IdentityActionWorker> logger) : BackgroundService
{
    private readonly string workerId = $"dotnet-provider-{Guid.NewGuid():N}";
    private readonly IdleBackoff backoff = new(
        TimeSpan.FromMilliseconds(200),
        HostedLoopPolicy.MaximumIdleDelay);
    private DateTimeOffset nextRecoveryAt = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        liveness.Heartbeat(PlatformHostedLoops.IdentityAction);
        while (!stoppingToken.IsCancellationRequested)
        {
            liveness.Heartbeat(PlatformHostedLoops.IdentityAction);
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<IIdentityStore>();
                var now = clock.UtcNow;
                if (now >= nextRecoveryAt)
                {
                    await store.RecoverInterruptedIdentityActionJobsAsync(now, stoppingToken);
                    nextRecoveryAt = now.AddSeconds(30);
                }

                var job = await store.ClaimNextIdentityActionJobAsync(
                    workerId,
                    clock.UtcNow,
                    stoppingToken);
                if (job is null)
                {
                    await Task.Delay(backoff.Next(), stoppingToken);
                    continue;
                }

                backoff.Reset();
                await ProcessAsync(scope.ServiceProvider, store, job, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Identity action worker loop failed without provider payload logging.");
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }

    private async Task ProcessAsync(
        IServiceProvider services,
        IIdentityStore identityStore,
        IdentityActionJobData data,
        CancellationToken stoppingToken)
    {
        var leaseId = data.Job.LeaseId
            ?? throw new InvalidOperationException("A claimed identity action job must have a lease ID.");
        var validationOnly = data.Job.Status == "validating";
        var providerCallStarted = false;
        try
        {
            var request = ParseRequest(data.Job.ParametersJson, data.Job.IdempotencyKey);
            var capabilityCode = RequiredCapability(request);
            var mutating = request.ActionCode != McopConstants.RefreshObjectActionCode;
            var actor = MapActor(data.Actor);
            using var actorLease = services.GetRequiredService<IActorContextScope>().Push(actor);
            if (validationOnly)
            {
                await ValidatePendingExternalAsync(
                    services,
                    identityStore,
                    data,
                    request,
                    leaseId,
                    stoppingToken);
                return;
            }

            if (mutating)
            {
                await services.GetRequiredService<IWriteReadinessService>()
                    .EnsureExecutionAllowedAsync(data.Preview, stoppingToken);
            }

            var providerStore = services.GetRequiredService<IProviderFoundationStore>();
            var registry = services.GetRequiredService<IProviderRegistry>();
            var connection = await providerStore.GetProviderConnectionAsync(
                data.Job.TenantId,
                data.Job.Provider,
                stoppingToken)
                ?? throw new ProviderIdentityActionException(
                    "providerNotConfigured",
                    "De providerverbinding ontbreekt.");
            if (connection.Status != "connected")
            {
                throw new ProviderIdentityActionException(
                    "providerUnavailable",
                    "De provider is niet volledig gezond; writes zijn fail-closed geblokkeerd.",
                    connection.Status == "degraded",
                    connection.Status == "degraded" ? 1 : null);
            }

            var providerSession = await providerStore.GetProviderSessionAsync(
                data.Job.TenantId,
                connection.Id,
                data.Run.ActorId,
                stoppingToken);
            var adapter = registry.GetRequired(data.Job.Provider) as IIdentityProviderAdapter
                ?? throw new ProviderIdentityActionException(
                    "providerUnsupported",
                    "De provider ondersteunt geen identityoperations.");
            var providerContext = new ProviderAdapterContext(
                data.Job.TenantId,
                data.Run.ActorId,
                data.Tenant.ExternalTenantId,
                connection,
                providerSession);
            var liveTarget = await adapter.RefreshObjectAsync(
                providerContext,
                request.TargetExternalId,
                request.TargetObjectType,
                stoppingToken)
                ?? throw new ProviderIdentityActionException(
                    "objectNotFound",
                    "Het providerobject bestaat niet meer; de write is niet gestart.");

            await identityStore.MarkIdentityActionProviderCallStartedAsync(
                data.Job.Id,
                leaseId,
                capabilityCode,
                mutating,
                liveTarget.ProviderVersion,
                clock.UtcNow,
                stoppingToken);
            providerCallStarted = true;

            var result = await RunWithHeartbeatAsync(
                data.Job.Id,
                leaseId,
                cancellationToken => adapter.ExecuteIdentityActionAsync(
                    providerContext,
                    request,
                    cancellationToken),
                stoppingToken);
            await identityStore.CompleteIdentityActionJobAsync(
                data.Job.Id,
                leaseId,
                result,
                clock.UtcNow,
                stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            if (providerCallStarted)
            {
                await TryMarkOutcomeUnknownAsync(
                    data.Job.Id,
                    leaseId,
                    "workerStoppedAfterProviderCallStarted",
                    "De worker stopte nadat een provider-effect mogelijk was; de actie wordt niet automatisch herhaald.");
            }

            throw;
        }
        catch (ProviderIdentityActionException error) when (validationOnly)
        {
            await HandleValidationFailureAsync(
                identityStore,
                data,
                leaseId,
                error,
                stoppingToken);
        }
        catch (McopProblemException error) when (validationOnly)
        {
            await HandleValidationFailureAsync(
                identityStore,
                data,
                leaseId,
                new ProviderIdentityActionException(error.Code, error.Detail),
                stoppingToken);
        }
        catch (Exception error) when (validationOnly)
        {
            logger.LogWarning(
                error,
                "Pending external validation readback failed for job {JobId}; no providerwrite is replayed.",
                data.Job.Id);
            await HandleValidationFailureAsync(
                identityStore,
                data,
                leaseId,
                new ProviderIdentityActionException(
                    "validationReadbackFailed",
                    "De read-only providerreadback is tijdelijk mislukt; de mutatie wordt niet herhaald.",
                    true,
                    2),
                stoppingToken);
        }
        catch (ProviderIdentityActionException error) when (!providerCallStarted)
        {
            await HandlePreProviderFailureAsync(identityStore, data, leaseId, error, stoppingToken);
        }
        catch (McopProblemException error) when (!providerCallStarted)
        {
            await HandlePreProviderFailureAsync(
                identityStore,
                data,
                leaseId,
                new ProviderIdentityActionException(error.Code, error.Detail),
                stoppingToken);
        }
        catch (Exception error) when (providerCallStarted)
        {
            logger.LogWarning(
                error,
                "Identity provider outcome for job {JobId} is uncertain; automatic replay is blocked.",
                data.Job.Id);
            await TryMarkOutcomeUnknownAsync(
                data.Job.Id,
                leaseId,
                error is ProviderIdentityActionException providerError
                    ? providerError.Code
                    : "providerOutcomePersistenceUnknown",
                "Een provider-effect is mogelijk, maar het platform kon de uitkomst niet betrouwbaar bevestigen.");
        }
        catch (Exception error)
        {
            await HandlePreProviderFailureAsync(
                identityStore,
                data,
                leaseId,
                new ProviderIdentityActionException(
                    error is McopProblemException problem ? problem.Code : "providerPreExecutionFailed",
                    "De typed provideroperation werd vóór de muterende call fail-closed gestopt."),
                stoppingToken);
        }
    }

    private async Task ValidatePendingExternalAsync(
        IServiceProvider services,
        IIdentityStore identityStore,
        IdentityActionJobData data,
        ProviderIdentityActionRequest request,
        string leaseId,
        CancellationToken stoppingToken)
    {
        var now = clock.UtcNow;
        if (PendingExternalValidationPolicy.IsExhausted(data.Job, now))
        {
            var manual = PendingExternalValidationPolicy.RequiresManualIntervention(
                request.ActionCode,
                "validationDeadlineExceeded");
            await identityStore.CompleteIdentityActionValidationAsync(
                data.Job.Id,
                leaseId,
                new ProviderIdentityActionValidationResult(
                    manual ? "needsManualIntervention" : "validationUnknown",
                    "validationDeadlineExceeded",
                    "De begrensde validatiedeadline is bereikt zonder betrouwbare completionreadback."),
                now,
                stoppingToken);
            return;
        }

        if (data.Job.ProviderAcceptedAt is null || data.Job.ValidationDeadlineAt is null)
        {
            throw new ProviderIdentityActionException(
                "validationScheduleMissing",
                "De durable provideracceptatie mist de vereiste validatieplanning.");
        }

        var providerStore = services.GetRequiredService<IProviderFoundationStore>();
        var connection = await providerStore.GetProviderConnectionAsync(
            data.Job.TenantId,
            data.Job.Provider,
            stoppingToken)
            ?? throw new ProviderIdentityActionException(
                "validationProviderNotConfigured",
                "De providerverbinding ontbreekt voor live completionreadback.");
        if (connection.Status != "connected")
        {
            var retryable = connection.Status is "degraded" or "unavailable" or "connecting";
            throw new ProviderIdentityActionException(
                "validationProviderUnavailable",
                "De provider is niet beschikbaar voor live completionreadback; de mutatie wordt niet herhaald.",
                retryable,
                retryable ? 5 : null);
        }

        var providerSession = await providerStore.GetProviderSessionAsync(
            data.Job.TenantId,
            connection.Id,
            data.Run.ActorId,
            stoppingToken);
        var adapter = services.GetRequiredService<IProviderRegistry>()
            .GetRequired(data.Job.Provider) as IIdentityProviderAdapter
            ?? throw new ProviderIdentityActionException(
                "validationProviderUnsupported",
                "De provider ondersteunt geen typed actionreadback.");
        var providerContext = new ProviderAdapterContext(
            data.Job.TenantId,
            data.Run.ActorId,
            data.Tenant.ExternalTenantId,
            connection,
            providerSession);
        var validationRequest = new ProviderIdentityActionValidationRequest(
            request,
            data.Job.ProviderAcceptedAt.Value,
            data.Job.ValidationDeadlineAt.Value,
            now,
            data.Job.ValidationAttempts);
        var result = await RunWithHeartbeatAsync(
            data.Job.Id,
            leaseId,
            cancellationToken => adapter.ValidateIdentityActionAsync(
                providerContext,
                validationRequest,
                cancellationToken),
            stoppingToken);
        await identityStore.CompleteIdentityActionValidationAsync(
            data.Job.Id,
            leaseId,
            result,
            clock.UtcNow,
            stoppingToken);
    }

    private async Task HandleValidationFailureAsync(
        IIdentityStore identityStore,
        IdentityActionJobData data,
        string leaseId,
        ProviderIdentityActionException error,
        CancellationToken cancellationToken)
    {
        try
        {
            await identityStore.DeferIdentityActionValidationAsync(
                data.Job.Id,
                leaseId,
                error.Code,
                error.SafeMessage,
                error.Retryable,
                error.RetryAfterSeconds,
                clock.UtcNow,
                cancellationToken);
        }
        catch (McopProblemException leaseError) when (leaseError.Code == "job.internalLeaseInvalid")
        {
            logger.LogInformation(
                "Pending external validation lease {LeaseId} for job {JobId} was superseded; recovery remains read-only.",
                leaseId,
                data.Job.Id);
        }
    }

    private async Task HandlePreProviderFailureAsync(
        IIdentityStore identityStore,
        IdentityActionJobData data,
        string leaseId,
        ProviderIdentityActionException error,
        CancellationToken cancellationToken)
    {
        try
        {
            if (error.Retryable && data.Job.Attempts < 3)
            {
                await identityStore.RequeueIdentityActionJobAsync(
                    data.Job.Id,
                    leaseId,
                    error.Code,
                    clock.UtcNow,
                    cancellationToken);
                if (error.RetryAfterSeconds is > 0)
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(Math.Min(error.RetryAfterSeconds.Value, 30)),
                        cancellationToken);
                }

                return;
            }

            await identityStore.FailIdentityActionJobAsync(
                data.Job.Id,
                leaseId,
                error,
                clock.UtcNow,
                cancellationToken);
        }
        catch (McopProblemException leaseError) when (leaseError.Code == "job.internalLeaseInvalid")
        {
            await TryMarkOutcomeUnknownAsync(
                data.Job.Id,
                leaseId,
                "preExecutionPersistenceStateUncertain",
                "De durable uitvoeringsfase kon niet eenduidig worden vastgesteld; automatische herhaling is geblokkeerd.");
        }
    }

    private async Task<T> RunWithHeartbeatAsync<T>(
        Guid jobId,
        string leaseId,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken stoppingToken)
    {
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var heartbeat = HeartbeatLoopAsync(
            jobId,
            leaseId,
            operationCancellation,
            stoppingToken);
        try
        {
            var providerOperation = operation(operationCancellation.Token);
            var completed = await Task.WhenAny(providerOperation, heartbeat);
            if (completed == heartbeat)
            {
                await heartbeat;
            }

            return await providerOperation;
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
                // Expected when the provideroperation completed before the next heartbeat.
            }
        }
    }

    private async Task HeartbeatLoopAsync(
        Guid jobId,
        string leaseId,
        CancellationTokenSource operationCancellation,
        CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            operationCancellation.Token,
            stoppingToken);
        while (!linked.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(20), linked.Token);
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IIdentityStore>()
                    .HeartbeatIdentityActionJobAsync(
                        jobId,
                        leaseId,
                        clock.UtcNow,
                        linked.Token);
                liveness.Heartbeat(PlatformHostedLoops.IdentityAction);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                operationCancellation.Cancel();
                throw new InvalidOperationException(
                    "De durable providerjoblease kon niet worden verlengd; de provideruitkomst wordt onzeker behandeld.",
                    error);
            }
        }
    }

    private async Task TryMarkOutcomeUnknownAsync(
        Guid jobId,
        string leaseId,
        string code,
        string safeMessage)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IIdentityStore>()
                .MarkIdentityActionOutcomeUnknownAsync(
                    jobId,
                    leaseId,
                    code,
                    safeMessage,
                    clock.UtcNow,
                    CancellationToken.None);
        }
        catch (Exception error)
        {
            logger.LogError(
                error,
                "Could not durably record unknown provider outcome for job {JobId}; lease recovery remains authoritative.",
                jobId);
        }
    }

    private static ActorContext MapActor(PlatformUser actor) =>
        new(
            actor.Id,
            actor.DirectoryExternalId,
            actor.DisplayName,
            actor.Email,
            JsonSerializer.Deserialize<string[]>(actor.RolesJson)
                ?? Array.Empty<string>());

    private static string RequiredCapability(ProviderIdentityActionRequest request) =>
        request.ActionCode switch
        {
            McopConstants.DisableUserActionCode => McopConstants.DisableUserCapability,
            McopConstants.EnableUserActionCode => "user.enable",
            McopConstants.RevokeSessionsActionCode => "user.revokeSessions",
            McopConstants.SetUsageLocationActionCode => "user.profile.manage",
            McopConstants.UpdateUserProfileActionCode when request.Parameters.ContainsKey("managerExternalId") =>
                "user.manager.manage",
            McopConstants.UpdateUserProfileActionCode => "user.profile.manage",
            McopConstants.AddGroupMemberActionCode or McopConstants.RemoveGroupMemberActionCode =>
                "group.member.manage",
            McopConstants.AssignLicenseActionCode or McopConstants.RemoveLicenseActionCode =>
                McopConstants.LicenseAssignCapability,
            McopConstants.SyncDeviceActionCode => McopConstants.DeviceSyncCapability,
            McopConstants.RestartDeviceActionCode => McopConstants.DeviceRestartCapability,
            McopConstants.StartAzureVmActionCode
                or McopConstants.DeallocateAzureVmActionCode
                or McopConstants.RestartAzureVmActionCode => McopConstants.AzureVmOperateCapability,
            "ACT-MBX-001" or "ACT-MBX-002" or "ACT-MBX-003" or "ACT-MBX-004"
                or "ACT-MBX-005" or "ACT-MBX-006" => McopConstants.MailboxDelegationManageCapability,
            "ACT-MBX-007" or "ACT-MBX-008" => McopConstants.MailboxAliasManageCapability,
            "ACT-MBX-009" => McopConstants.MailboxForwardingManageCapability,
            McopConstants.RefreshObjectActionCode when request.TargetObjectType == "identity.group" => "group.members.read",
            McopConstants.RefreshObjectActionCode when request.TargetObjectType == "exchange.mailbox" => McopConstants.MailboxReadCapability,
            McopConstants.RefreshObjectActionCode when request.TargetObjectType.StartsWith("azure.", StringComparison.Ordinal) =>
                McopConstants.AzureResourceReadCapability,
            McopConstants.RefreshObjectActionCode => "user.read",
            _ => throw new ProviderIdentityActionException(
                "actionCapabilityContractMissing",
                "De typed action heeft geen fail-closed pre-execution capabilitybinding.")
        };

    private static ProviderIdentityActionRequest ParseRequest(string json, string idempotencyKey)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var parameters = root.GetProperty("parameters")
            .EnumerateObject()
            .ToDictionary(
                item => item.Name,
                item => (object?)item.Value.Clone(),
                StringComparer.Ordinal);
        return new ProviderIdentityActionRequest(
            root.GetProperty("actionCode").GetString()
                ?? throw new JsonException("actionCode ontbreekt."),
            root.GetProperty("targetExternalId").GetString()
                ?? throw new JsonException("targetExternalId ontbreekt."),
            root.GetProperty("targetObjectType").GetString()
                ?? throw new JsonException("targetObjectType ontbreekt."),
            parameters,
            root.GetProperty("expectedProviderVersion").GetInt64(),
            idempotencyKey);
    }
}
