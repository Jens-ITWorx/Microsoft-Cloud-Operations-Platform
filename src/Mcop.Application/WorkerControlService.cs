using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class WorkerControlService(IMcopStore store, IClock clock)
{
    public async Task<WorkerRegistrationResultDto> RegisterAsync(
        WorkerRegistrationRequest request,
        CancellationToken cancellationToken)
    {
        if (!WorkerCatalogPolicy.IsAllowed(request.Operations))
        {
            throw Problem(
                409,
                "worker.catalogRejected",
                "Workeroperationcatalogus geweigerd",
                "De worker adverteert een niet-allowlisted operation.");
        }

        if (!request.ContractVersions.Contains("1.0", StringComparer.Ordinal))
        {
            throw Problem(
                409,
                "worker.contractIncompatible",
                "Workercontract niet compatibel",
                "Contractversie 1.0 is vereist.");
        }

        await store.RegisterWorkerAsync(request, clock.UtcNow, cancellationToken);
        return new WorkerRegistrationResultDto(true, clock.UtcNow, 20, null);
    }

    public Task HeartbeatWorkerAsync(
        string workerId,
        WorkerHeartbeatRequest request,
        CancellationToken cancellationToken) =>
        store.HeartbeatWorkerAsync(workerId, request, clock.UtcNow, cancellationToken);

    public async Task<JobLeaseDto?> ClaimAsync(
        JobClaimRequest request,
        CancellationToken cancellationToken)
    {
        if (!WorkerCatalogPolicy.IsAllowed(request.SupportedOperations))
        {
            throw Problem(
                409,
                "worker.operationRejected",
                "Operation niet toegestaan",
                "Alleen de geregistreerde typed M1-operation kan jobs claimen.");
        }

        var claim = await store.ClaimJobAsync(request, clock.UtcNow, cancellationToken);
        if (claim is null)
        {
            return null;
        }

        var parameters = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            claim.Job.ParametersJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? new Dictionary<string, object?>();
        return new JobLeaseDto(
            claim.Job.Id,
            claim.LeaseId,
            claim.LeaseExpiresAt,
            claim.ExecutionGrant,
            new TenantLeaseContext(
                claim.Tenant.Id,
                claim.Tenant.ExternalTenantId,
                claim.Tenant.Environment),
            claim.Job.Provider,
            claim.Job.OperationCode,
            claim.Job.OperationVersion,
            parameters,
            120,
            claim.Job.IdempotencyKey,
            claim.Job.CorrelationId);
    }

    public Task HeartbeatJobAsync(
        Guid jobId,
        JobHeartbeatRequest request,
        CancellationToken cancellationToken) =>
        store.HeartbeatJobAsync(jobId, request, clock.UtcNow, cancellationToken);

    public Task AppendEventAsync(
        Guid jobId,
        WorkerEventRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Sequence < 1 || request.Payload.Count > 64)
        {
            throw Problem(
                400,
                "worker.eventInvalid",
                "Ongeldig workerevent",
                "Sequence of payload voldoet niet aan het typed contract.");
        }

        return store.AppendJobEventAsync(jobId, request, cancellationToken);
    }

    public Task CompleteAsync(
        Guid jobId,
        JobCompletionRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Status == "cancelled")
        {
            if (!request.RedactionApplied
                || request.Result.Count != 0
                || request.ProviderRequestIds.Count != 0)
            {
                throw Problem(
                    400,
                    "worker.cancellationSchemaInvalid",
                    "Workercancellation geweigerd",
                    "Een pre-execution cancellation bevat geen providerresultaat of providerrequest-ID.");
            }

            return store.CompleteDisableUserJobAsync(
                jobId,
                request,
                clock.UtcNow,
                cancellationToken);
        }

        var expectedKeys = new[] { "accountEnabled", "status", "targetId" };
        if (request.Status != "succeeded"
            || !request.RedactionApplied
            || !request.Result.Keys.Order(StringComparer.Ordinal).SequenceEqual(expectedKeys, StringComparer.Ordinal)
            || !TryGetGuid(request.Result, "targetId", out _)
            || !TryGetBoolean(request.Result, "accountEnabled", out var accountEnabled)
            || accountEnabled
            || !TryGetString(request.Result, "status", out var status)
            || status is not ("succeeded" or "noOp"))
        {
            throw Problem(
                400,
                "worker.resultSchemaInvalid",
                "Workerresultaat geweigerd",
                "Het resultaat voldoet niet aan het allowlisted disable-user-outputcontract.");
        }

        return store.CompleteDisableUserJobAsync(jobId, request, clock.UtcNow, cancellationToken);
    }

    public Task FailAsync(
        Guid jobId,
        JobFailureRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.RedactionApplied || string.IsNullOrWhiteSpace(request.Error.SafeMessage))
        {
            throw Problem(
                400,
                "worker.failureInvalid",
                "Workerfailure geweigerd",
                "Een veilige geredigeerde foutmelding is vereist.");
        }

        return store.FailJobAsync(jobId, request, clock.UtcNow, cancellationToken);
    }

    public Task<CancellationStateDto> GetCancellationAsync(
        Guid jobId,
        string leaseId,
        string executionGrant,
        CancellationToken cancellationToken) =>
        store.GetCancellationStateAsync(jobId, leaseId, executionGrant, cancellationToken);

    private static bool TryGetGuid(
        IReadOnlyDictionary<string, JsonElement> values,
        string key,
        out Guid value)
    {
        value = Guid.Empty;
        return values.TryGetValue(key, out var element)
            && element.ValueKind == JsonValueKind.String
            && Guid.TryParse(element.GetString(), out value);
    }

    private static bool TryGetBoolean(
        IReadOnlyDictionary<string, JsonElement> values,
        string key,
        out bool value)
    {
        value = false;
        if (!values.TryGetValue(key, out var element)
            || element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        value = element.GetBoolean();
        return true;
    }

    private static bool TryGetString(
        IReadOnlyDictionary<string, JsonElement> values,
        string key,
        out string value)
    {
        value = string.Empty;
        if (!values.TryGetValue(key, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString() ?? string.Empty;
        return true;
    }

    private static McopProblemException Problem(int status, string code, string title, string detail) =>
        new(status, code, title, detail);
}
