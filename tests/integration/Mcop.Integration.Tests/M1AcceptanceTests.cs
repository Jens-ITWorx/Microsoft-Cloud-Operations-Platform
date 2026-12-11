using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class M1AcceptanceTests : IClassFixture<McopWebApplicationFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly McopWebApplicationFactory factory;
    private readonly HttpClient client;
    private string csrfToken = string.Empty;

    public M1AcceptanceTests(McopWebApplicationFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    [Fact]
    public async Task AtUser001AndAudit001_DisableNormalUser_CompletesThroughSignedWorker()
    {
        await LoadSessionAndSetChangeModeAsync();
        var user = await FindUserAsync("Mila Jansen");
        var preview = await CreatePreviewAsync(user.Id, "Bevestigde servicedeskaanvraag");
        Assert.Equal("ready", preview.Status);
        Assert.True(ReadBoolean(preview.CurrentState, "accountEnabled"));
        Assert.False(ReadBoolean(preview.ProposedState, "accountEnabled"));

        var run = await QueueActionAsync(preview);
        Assert.Equal("queued", run.Status);

        var worker = new SignedWorkerClient(client, McopWebApplicationFactory.WorkerSecret);
        await worker.RegisterAsync();
        var claim = await worker.ClaimAsync();
        Assert.NotNull(claim);
        Assert.Equal(McopConstants.MockDisableUserOperationCode, claim.OperationCode);
        Assert.DoesNotContain("script", claim.Parameters.Keys, StringComparer.OrdinalIgnoreCase);
        await worker.AppendProgressAsync(claim);
        await worker.CompleteAsync(claim, user.Id, "succeeded");

        var completed = await client.GetFromJsonAsync<ActionRunDto>(
            $"/api/v1/action-runs/{run.Id:D}",
            JsonOptions);
        Assert.NotNull(completed);
        Assert.Equal("succeeded", completed.Status);
        Assert.Equal("succeeded", completed.TargetResults.Single().Status);
        Assert.Equal(
            "succeeded",
            Assert.IsType<JsonElement>(completed.Validation["state"]).GetString());

        var refreshed = await client.GetFromJsonAsync<ManagedObjectDetailDto>(
            $"/api/v1/objects/{user.Id:D}",
            JsonOptions);
        Assert.NotNull(refreshed);
        Assert.False(ReadBoolean(refreshed.Properties, "accountEnabled"));

        var audit = await client.GetFromJsonAsync<AuditEventCollectionDto>(
            $"/api/v1/audit/events?filter=correlationId:{completed.CorrelationId}",
            JsonOptions);
        Assert.NotNull(audit);
        var eventTypes = audit.Items.Select(item => item.EventType).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("ActionPreviewCreated", eventTypes);
        Assert.Contains("ActionConfirmed", eventTypes);
        Assert.Contains("ActionQueued", eventTypes);
        Assert.Contains("ActionExecuted", eventTypes);
        Assert.Contains("ActionValidated", eventTypes);
        Assert.All(audit.Items, item => Assert.Equal(completed.CorrelationId, item.CorrelationId));

        var changes = await client.GetFromJsonAsync<ChangeRecordCollectionDto>(
            $"/api/v1/change-records?filter=correlationId:{completed.CorrelationId}",
            JsonOptions);
        Assert.NotNull(changes);
        var change = Assert.Single(changes.Items);
        Assert.Equal("ACT-USER-001", change.ActionCode);
        Assert.Equal("succeeded", change.ExecutionResult);
        Assert.Equal("succeeded", change.ValidationResult);
        Assert.True(ReadBoolean(change.BeforeState, "accountEnabled"));
        Assert.False(ReadBoolean(change.AfterState, "accountEnabled"));
    }

    [Fact]
    public async Task AtUser002_ProtectedBreakGlassUser_IsBlockedAndAuditedServerSide()
    {
        await LoadSessionAndSetChangeModeAsync();
        var user = await FindUserAsync("Emergency Access 01");
        var preview = await CreatePreviewAsync(user.Id, "Controle van beschermde accountflow");
        Assert.Equal("blocked", preview.Status);
        Assert.True(ReadBoolean(preview.Guardrails, "blocked"));

        using var execute = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action-runs")
        {
            Content = JsonContent.Create(new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmation = new { confirmed = true }
            })
        };
        execute.Headers.Add("X-CSRF-Token", csrfToken);
        execute.Headers.Add("Idempotency-Key", $"protected-{Guid.NewGuid():N}");
        var response = await client.SendAsync(execute);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("protected.object", problem.GetProperty("code").GetString());

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.True(await database.AuditEvents.AnyAsync(
            item => item.EventType == "ActionPreviewBlocked" && item.TargetId == user.Id.ToString("D")));
        Assert.True(await database.AuditEvents.AnyAsync(
            item => item.EventType == "ProtectedActionBlocked" && item.TargetId == user.Id.ToString("D")));
        Assert.False(await database.ChangeRecords.AnyAsync(item => item.TargetObjectId == user.Id));
    }

    [Fact]
    public async Task AtUser003_ExternalMutationAfterPreview_Returns409WithDiffAndNoJob()
    {
        await LoadSessionAndSetChangeModeAsync();
        var user = await FindUserAsync("mock-user-062");
        var preview = await CreatePreviewAsync(user.Id, "Voorbereide wijziging met stale test");

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var provider = await database.MockProviderUsers.SingleAsync(item => item.ObjectId == user.Id);
            provider.AccountEnabled = !provider.AccountEnabled;
            provider.Version++;
            provider.LastChangedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
        }

        using var execute = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action-runs")
        {
            Content = JsonContent.Create(new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmation = new { confirmed = true }
            })
        };
        execute.Headers.Add("X-CSRF-Token", csrfToken);
        execute.Headers.Add("Idempotency-Key", $"stale-{Guid.NewGuid():N}");
        var response = await client.SendAsync(execute);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("preview.stale", problem.GetProperty("code").GetString());
        var recovery = problem.GetProperty("recoveryActions")[0];
        Assert.NotEqual(
            recovery.GetProperty("before").GetProperty("providerVersion").GetInt64(),
            recovery.GetProperty("current").GetProperty("providerVersion").GetInt64());

        using var scopeAfter = factory.Services.CreateScope();
        var databaseAfter = scopeAfter.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.False(await databaseAfter.ActionRuns.AnyAsync(item => item.PreviewId == preview.Id));
        Assert.True(await databaseAfter.AuditEvents.AnyAsync(
            item => item.EventType == "ActionPreviewStale" && item.TargetId == user.Id.ToString("D")));
    }

    [Fact]
    public async Task WorkerControlPlane_RejectsUnsignedReplayAndUnknownOperation()
    {
        var unsigned = await client.PostAsJsonAsync(
            "/internal/v1/jobs/claim",
            new
            {
                workerId = "worker-security",
                instanceId = Guid.NewGuid(),
                freeSlots = 1,
                supportedOperations = Array.Empty<object>()
            });
        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);

        var worker = new SignedWorkerClient(client, McopWebApplicationFactory.WorkerSecret, "worker-security");
        var nonce = "fixed-replay-nonce-00000001";
        var registration = worker.CreateRegistration();
        var first = await worker.SendSignedAsync(
            HttpMethod.Post,
            "/internal/v1/workers/register",
            registration,
            nonce);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var replay = await worker.SendSignedAsync(
            HttpMethod.Post,
            "/internal/v1/workers/register",
            registration,
            nonce);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        var unknown = worker.CreateRegistration(
            new SupportedOperationDto("PowerShell.Invoke", 1, "mock"));
        var rejected = await worker.SendSignedAsync(
            HttpMethod.Post,
            "/internal/v1/workers/register",
            unknown);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);

        var cancellationJobId = Guid.NewGuid();
        var signedTarget = $"/internal/v1/jobs/{cancellationJobId:D}/cancellation?leaseId=lease-a&executionGrant=grant-a";
        var tamperedTarget = $"/internal/v1/jobs/{cancellationJobId:D}/cancellation?leaseId=lease-b&executionGrant=grant-a";
        var tamperedQuery = await worker.SendSignedAsync(
            HttpMethod.Get,
            tamperedTarget,
            new { },
            signaturePath: signedTarget);
        Assert.Equal(HttpStatusCode.Unauthorized, tamperedQuery.StatusCode);
    }

    [Fact]
    public async Task WorkerControlPlane_NonceCleanup_RemainsHealthyBeyondCleanupThreshold()
    {
        var worker = new SignedWorkerClient(
            client,
            McopWebApplicationFactory.WorkerSecret,
            $"worker-nonce-cleanup-{Guid.NewGuid():N}");
        var registration = worker.CreateRegistration();

        for (var requestNumber = 0; requestNumber < 140; requestNumber++)
        {
            var response = await worker.SendSignedAsync(
                HttpMethod.Post,
                "/internal/v1/workers/register",
                registration);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task M1Idempotency_DuplicateConfirmedIntent_CreatesOneRunAndOneJob()
    {
        await LoadSessionAndSetChangeModeAsync();
        var user = await FindUserAsync("mock-user-074");
        var preview = await CreatePreviewAsync(user.Id, "Idempotencycontrole voor dubbele request");
        var idempotencyKey = $"duplicate-{Guid.NewGuid():N}";

        var first = await QueueActionAsync(preview, idempotencyKey);
        var repeated = await QueueActionAsync(preview, idempotencyKey);

        Assert.Equal(first.Id, repeated.Id);
        Assert.Equal(first.CorrelationId, repeated.CorrelationId);

        Guid jobId;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            Assert.Equal(1, await database.ActionRuns.CountAsync(item => item.Id == first.Id));
            var job = Assert.Single(await database.Jobs.Where(item => item.ActionRunId == first.Id).ToListAsync());
            jobId = job.Id;
            Assert.Equal(1, await database.ActionConfirmations.CountAsync(item => item.PreviewId == preview.Id));
        }

        var worker = new SignedWorkerClient(
            client,
            McopWebApplicationFactory.WorkerSecret,
            $"idempotency-worker-{Guid.NewGuid():N}");
        await worker.RegisterAsync();
        var claim = await worker.ClaimAsync();
        Assert.NotNull(claim);
        Assert.Equal(jobId, claim.JobId);
        await worker.CompleteAsync(claim, user.Id, "succeeded");
    }

    private async Task LoadSessionAndSetChangeModeAsync()
    {
        using var sessionRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/session");
        var sessionResponse = await client.SendAsync(sessionRequest);
        sessionResponse.EnsureSuccessStatusCode();
        csrfToken = sessionResponse.Headers.GetValues("X-CSRF-Token").Single();

        using var modeRequest = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
        {
            Content = JsonContent.Create(new
            {
                mode = "change",
                reason = "Geïsoleerde M1-integratietest"
            })
        };
        modeRequest.Headers.Add("X-CSRF-Token", csrfToken);
        var modeResponse = await client.SendAsync(modeRequest);
        modeResponse.EnsureSuccessStatusCode();
    }

    private async Task<ManagedObjectSummaryDto> FindUserAsync(string query)
    {
        var results = await client.GetFromJsonAsync<ObjectCollectionDto>(
            $"/api/v1/search?q={Uri.EscapeDataString(query)}",
            JsonOptions);
        Assert.NotNull(results);
        var exact = results.Items.SingleOrDefault(item =>
            string.Equals(item.DisplayName, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.ExternalId, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.CanonicalName, query, StringComparison.OrdinalIgnoreCase));
        return exact ?? Assert.Single(results.Items);
    }

    private async Task<ActionPreviewDto> CreatePreviewAsync(Guid userId, string reason)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/actions/preview")
        {
            Content = JsonContent.Create(new
            {
                actionCode = "ACT-USER-001",
                actionVersion = 1,
                targetIds = new[] { userId },
                parameters = new { reason }
            })
        };
        request.Headers.Add("X-CSRF-Token", csrfToken);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ActionPreviewDto>(JsonOptions))!;
    }

    private async Task<ActionRunDto> QueueActionAsync(
        ActionPreviewDto preview,
        string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action-runs")
        {
            Content = JsonContent.Create(new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmation = new { confirmed = true }
            })
        };
        request.Headers.Add("X-CSRF-Token", csrfToken);
        request.Headers.Add("Idempotency-Key", idempotencyKey ?? $"integration-{Guid.NewGuid():N}");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ActionRunDto>(JsonOptions))!;
    }

    private static bool ReadBoolean(IReadOnlyDictionary<string, object?> values, string key)
    {
        var value = Assert.IsType<JsonElement>(values[key]);
        return value.GetBoolean();
    }
}

internal sealed class SignedWorkerClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient client;
    private readonly byte[] secret;
    private readonly string workerId;
    private readonly Guid instanceId = Guid.NewGuid();

    public SignedWorkerClient(
        HttpClient client,
        string secret,
        string workerId = "integration-worker-01")
    {
        this.client = client;
        this.secret = Encoding.UTF8.GetBytes(secret);
        this.workerId = workerId;
    }

    public WorkerRegistrationRequest CreateRegistration(SupportedOperationDto? operation = null) =>
        new(
            workerId,
            instanceId,
            "integration-test-image",
            "integration-catalog-hash",
            "integration-module-lock-hash",
            ["1.0"],
            [operation ?? new SupportedOperationDto(McopConstants.MockDisableUserOperationCode, 1, "mock")],
            1);

    public async Task RegisterAsync()
    {
        var response = await SendSignedAsync(
            HttpMethod.Post,
            "/internal/v1/workers/register",
            CreateRegistration());
        response.EnsureSuccessStatusCode();
    }

    public async Task HeartbeatAsync()
    {
        var response = await SendSignedAsync(
            HttpMethod.Post,
            $"/internal/v1/workers/{workerId}/heartbeat",
            new WorkerHeartbeatRequest(
                instanceId,
                1,
                "healthy",
                "integration-catalog-hash",
                "integration-module-lock-hash",
                []));
        response.EnsureSuccessStatusCode();
    }

    public async Task<JobLeaseDto?> ClaimAsync()
    {
        var body = new JobClaimRequest(
            workerId,
            instanceId,
            1,
            [new SupportedOperationDto(McopConstants.MockDisableUserOperationCode, 1, "mock")]);
        var response = await SendSignedAsync(HttpMethod.Post, "/internal/v1/jobs/claim", body);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Worker claim failed ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync()}");
        }
        return await response.Content.ReadFromJsonAsync<JobLeaseDto>(JsonOptions);
    }

    public async Task AppendProgressAsync(JobLeaseDto claim)
    {
        var body = new
        {
            leaseId = claim.LeaseId,
            executionGrant = claim.ExecutionGrant,
            sequence = 1,
            kind = "progress",
            timestamp = DateTimeOffset.UtcNow,
            payload = new { phase = "typed-operation", percentage = 50 }
        };
        var response = await SendSignedAsync(
            HttpMethod.Post,
            $"/internal/v1/jobs/{claim.JobId:D}/events",
            body);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    public async Task CompleteAsync(JobLeaseDto claim, Guid targetId, string status)
    {
        var body = new
        {
            leaseId = claim.LeaseId,
            executionGrant = claim.ExecutionGrant,
            status = "succeeded",
            result = new
            {
                targetId,
                accountEnabled = false,
                status
            },
            providerRequestIds = new[] { $"mock-{claim.JobId:D}" },
            validationHints = new { assertion = "accountEnabled == false" },
            redactionApplied = true
        };
        var response = await SendSignedAsync(
            HttpMethod.Post,
            $"/internal/v1/jobs/{claim.JobId:D}/complete",
            body);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    public async Task<HttpResponseMessage> SendSignedAsync(
        HttpMethod method,
        string path,
        object body,
        string? nonce = null,
        string? signaturePath = null)
    {
        var json = JsonSerializer.Serialize(body, JsonOptions);
        var timestamp = DateTimeOffset.UtcNow.ToString("O");
        nonce ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(18)).ToLowerInvariant();
        var digest = $"SHA-256={Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(json)))}";
        var canonical = string.Join(
            '\n',
            method.Method.ToUpperInvariant(),
            signaturePath ?? path,
            timestamp,
            nonce,
            digest);
        using var hmac = new HMACSHA256(secret);
        var signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical)));
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-MCOP-Worker-Id", workerId);
        request.Headers.TryAddWithoutValidation("X-MCOP-Timestamp", timestamp);
        request.Headers.TryAddWithoutValidation("X-MCOP-Nonce", nonce);
        request.Headers.TryAddWithoutValidation("Digest", digest);
        request.Headers.TryAddWithoutValidation("X-MCOP-Signature", signature);
        return await client.SendAsync(request);
    }
}
