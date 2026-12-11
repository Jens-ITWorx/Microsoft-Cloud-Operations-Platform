using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Mcop.Integration.Tests;

public sealed class PendingExternalValidationAcceptanceTests
{
    private static readonly DateTimeOffset Baseline = new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ProviderAcceptance_IsDurableAndValidationConvergesWithoutWriteReplay()
    {
        await using var fixture = await ValidationFixture.CreateAsync(McopConstants.DisableUserActionCode);
        var accepted = await fixture.AcceptPendingAsync(Baseline);

        await fixture.AcceptPendingAsync(Baseline);
        var waiting = await fixture.ReadAsync();
        Assert.Equal("waitingExternal", waiting.Job.Status);
        Assert.Equal("pendingExternal", waiting.Run.Status);
        Assert.Null(waiting.Run.CompletedAt);
        Assert.Equal(1, waiting.Job.Attempts);
        Assert.Equal(0, waiting.Job.ValidationAttempts);
        Assert.Equal(Baseline, waiting.Job.ProviderAcceptedAt);
        Assert.NotNull(waiting.Job.NextAttemptAt);
        Assert.NotNull(waiting.Job.ValidationDeadlineAt);
        Assert.True(waiting.Job.ValidationDeadlineAt > waiting.Job.NextAttemptAt);
        Assert.Null(await fixture.ClaimAsync(waiting.Job.NextAttemptAt!.Value.AddMilliseconds(-1)));

        var claim = Assert.IsType<IdentityActionJobData>(
            await fixture.ClaimAsync(waiting.Job.NextAttemptAt.Value));
        Assert.Equal("validating", claim.Job.Status);
        Assert.Equal(1, claim.Job.Attempts);
        Assert.Equal(1, claim.Job.ValidationAttempts);
        await fixture.CompleteValidationAsync(
            claim,
            new ProviderIdentityActionValidationResult(
                "succeeded",
                "desiredStateValidated",
                "De live providerstate bevestigt de doelstate.",
                fixture.Target(accountEnabled: false, providerVersion: 3),
                []),
            waiting.Job.NextAttemptAt.Value.AddSeconds(1));

        var completed = await fixture.ReadAsync();
        Assert.Equal("succeeded", completed.Job.Status);
        Assert.Equal("succeeded", completed.Run.Status);
        Assert.NotNull(completed.Run.CompletedAt);
        Assert.Equal(1, completed.Job.Attempts);
        Assert.Equal(1, completed.Job.ValidationAttempts);
        Assert.Equal(2, completed.ChangeCount);
        Assert.Equal(1, completed.ActionExecutedAuditCount);
        Assert.Equal(1, completed.ActionValidatedAuditCount);
        Assert.Equal("succeeded", completed.ChangeValidationResult);
        Assert.Equal(accepted, completed.Job.ProviderAcceptedAt);
    }

    [Fact]
    public async Task ExpiredValidationLease_IsReclaimedAsReadbackOnly()
    {
        await using var fixture = await ValidationFixture.CreateAsync(McopConstants.DisableUserActionCode);
        await fixture.AcceptPendingAsync(Baseline);
        var waiting = await fixture.ReadAsync();
        var claim = Assert.IsType<IdentityActionJobData>(
            await fixture.ClaimAsync(waiting.Job.NextAttemptAt!.Value));
        await fixture.ExpireLeaseAsync(claim.Job.Id, Baseline.AddMinutes(1));

        await fixture.RecoverAsync(Baseline.AddMinutes(1));
        var recovered = await fixture.ReadAsync();
        Assert.Equal("waitingExternal", recovered.Job.Status);
        Assert.Equal("pendingExternal", recovered.Run.Status);
        Assert.Equal(1, recovered.Job.Attempts);
        Assert.Equal(1, recovered.Job.ValidationAttempts);
        Assert.Null(recovered.Job.LeaseId);
        Assert.Null(recovered.Job.LeaseExpiresAt);
        Assert.Equal(1, recovered.ValidationLeaseRecoveredAuditCount);

        var resumed = Assert.IsType<IdentityActionJobData>(
            await fixture.ClaimAsync(Baseline.AddMinutes(1)));
        Assert.Equal("validating", resumed.Job.Status);
        Assert.Equal(1, resumed.Job.Attempts);
        Assert.Equal(2, resumed.Job.ValidationAttempts);
    }

    [Theory]
    [InlineData(McopConstants.DisableUserActionCode, "validationUnknown")]
    [InlineData(McopConstants.RevokeSessionsActionCode, "needsManualIntervention")]
    public async Task BoundedValidation_EndsHonestlyWithoutRequeuingProviderMutation(
        string actionCode,
        string expectedDisposition)
    {
        await using var fixture = await ValidationFixture.CreateAsync(actionCode);
        await fixture.AcceptPendingAsync(Baseline);
        await fixture.MakeValidationDueAndExpiredAsync(Baseline.AddMinutes(20));
        var claim = Assert.IsType<IdentityActionJobData>(
            await fixture.ClaimAsync(Baseline.AddMinutes(20)));

        await fixture.CompleteValidationAsync(
            claim,
            new ProviderIdentityActionValidationResult(
                "pendingExternal",
                actionCode == McopConstants.RevokeSessionsActionCode
                    ? "sessionRevocationNotObservable"
                    : "desiredStatePending",
                "De provideracceptatie kon binnen de begrensde deadline niet tot completion convergeren.",
                fixture.Target(accountEnabled: true, providerVersion: 2),
                [],
                RetryAfterSeconds: 30),
            Baseline.AddMinutes(20));

        var terminal = await fixture.ReadAsync();
        Assert.Equal("deadLetter", terminal.Job.Status);
        Assert.Equal("validationUnknown", terminal.Run.Status);
        Assert.Equal(1, terminal.Job.Attempts);
        using var validation = JsonDocument.Parse(terminal.Run.ValidationJson);
        Assert.Equal(expectedDisposition, validation.RootElement.GetProperty("disposition").GetString());
        Assert.True(validation.RootElement.GetProperty("automaticWriteReplayBlocked").GetBoolean());
        using var targetResults = JsonDocument.Parse(terminal.Run.TargetResultsJson);
        Assert.Equal(expectedDisposition, targetResults.RootElement[0].GetProperty("status").GetString());
        Assert.Equal(2, terminal.ChangeCount);
        Assert.Equal(1, terminal.ActionExecutedAuditCount);
    }

    [Fact]
    public async Task ProviderValidationContract_PerformsReadbackAndNeverCallsExecute()
    {
        var adapter = new ReadbackOnlyProbeAdapter(Target(accountEnabled: false, providerVersion: 2));
        IIdentityProviderAdapter contract = adapter;
        var request = new ProviderIdentityActionValidationRequest(
            new ProviderIdentityActionRequest(
                McopConstants.DisableUserActionCode,
                "user-001",
                "identity.user",
                new Dictionary<string, object?>(),
                1,
                "pending-validation-probe"),
            Baseline,
            Baseline.AddMinutes(10),
            Baseline.AddSeconds(2),
            1);

        var result = await contract.ValidateIdentityActionAsync(
            default!,
            request,
            CancellationToken.None);

        Assert.Equal("succeeded", result.State);
        Assert.Equal(1, adapter.ReadbackCalls);
        Assert.Equal(0, adapter.ExecuteCalls);
    }

    private static ProviderInventoryObject Target(bool accountEnabled, long providerVersion) => new(
        "user-001",
        "identity.user",
        "Durable validation user",
        "validation@example.invalid",
        accountEnabled ? "active" : "disabled",
        "cloud",
        "low",
        "healthy",
        accountEnabled,
        false,
        new Dictionary<string, object?>(),
        providerVersion);

    private sealed class ValidationFixture : IAsyncDisposable
    {
        private readonly SqliteConnection keeper;
        private readonly DbContextOptions<McopDbContext> options;
        private readonly IConfiguration configuration = new ConfigurationBuilder().Build();
        private readonly Guid tenantId = Guid.NewGuid();
        private readonly Guid actorId = Guid.NewGuid();
        private readonly Guid targetId = Guid.NewGuid();
        private readonly Guid previewId = Guid.NewGuid();
        private readonly Guid runId = Guid.NewGuid();
        private readonly Guid jobId = Guid.NewGuid();
        private readonly string executionLeaseId = $"execution-{Guid.NewGuid():N}";

        private ValidationFixture(
            SqliteConnection keeper,
            DbContextOptions<McopDbContext> options)
        {
            this.keeper = keeper;
            this.options = options;
        }

        public static async Task<ValidationFixture> CreateAsync(string actionCode)
        {
            var connectionString = $"Data Source=pending-validation-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False;Default Timeout=30";
            var keeper = new SqliteConnection(connectionString);
            await keeper.OpenAsync();
            var options = new DbContextOptionsBuilder<McopDbContext>()
                .UseSqlite(connectionString)
                .Options;
            var fixture = new ValidationFixture(keeper, options);
            await fixture.SeedAsync(actionCode);
            return fixture;
        }

        public ProviderInventoryObject Target(bool accountEnabled, long providerVersion) =>
            PendingExternalValidationAcceptanceTests.Target(accountEnabled, providerVersion);

        public async Task<DateTimeOffset> AcceptPendingAsync(DateTimeOffset now)
        {
            await using var database = CreateContext();
            await Store(database).CompleteIdentityActionJobAsync(
                jobId,
                executionLeaseId,
                new ProviderIdentityActionResult(
                    "accepted",
                    Target(accountEnabled: true, providerVersion: 2),
                    [],
                    ["provider-request-001"],
                    "pendingExternal",
                    "De provider heeft de mutatie geaccepteerd; completionreadback volgt."),
                now,
                CancellationToken.None);
            return now;
        }

        public async Task<IdentityActionJobData?> ClaimAsync(DateTimeOffset now)
        {
            await using var database = CreateContext();
            return await Store(database).ClaimNextIdentityActionJobAsync(
                "validation-test-worker",
                now,
                CancellationToken.None);
        }

        public async Task CompleteValidationAsync(
            IdentityActionJobData claim,
            ProviderIdentityActionValidationResult result,
            DateTimeOffset now)
        {
            await using var database = CreateContext();
            await Store(database).CompleteIdentityActionValidationAsync(
                claim.Job.Id,
                claim.Job.LeaseId!,
                result,
                now,
                CancellationToken.None);
        }

        public async Task ExpireLeaseAsync(Guid id, DateTimeOffset now)
        {
            await using var database = CreateContext();
            var job = await database.Jobs.SingleAsync(item => item.Id == id);
            job.LeaseExpiresAt = now.AddSeconds(-1);
            await database.SaveChangesAsync();
        }

        public async Task RecoverAsync(DateTimeOffset now)
        {
            await using var database = CreateContext();
            await Store(database).RecoverInterruptedIdentityActionJobsAsync(
                now,
                CancellationToken.None);
        }

        public async Task MakeValidationDueAndExpiredAsync(DateTimeOffset now)
        {
            await using var database = CreateContext();
            var job = await database.Jobs.SingleAsync(item => item.Id == jobId);
            job.NextAttemptAt = now;
            job.ValidationDeadlineAt = now.AddSeconds(-1);
            await database.SaveChangesAsync();
        }

        public async Task<ValidationState> ReadAsync()
        {
            await using var database = CreateContext();
            var job = await database.Jobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
            var run = await database.ActionRuns.AsNoTracking().SingleAsync(item => item.Id == runId);
            var changes = await database.ChangeRecords.AsNoTracking()
                .Where(item => item.ActionRunId == runId)
                .ToListAsync();
            var change = changes.OrderByDescending(item => item.CreatedAt).FirstOrDefault();
            return new ValidationState(
                job,
                run,
                await database.ChangeRecords.CountAsync(item => item.ActionRunId == runId),
                change?.ValidationResult,
                await database.AuditEvents.CountAsync(item =>
                    item.CorrelationId == run.CorrelationId && item.EventType == "ActionExecuted"),
                await database.AuditEvents.CountAsync(item =>
                    item.CorrelationId == run.CorrelationId && item.EventType == "ActionValidated"),
                await database.AuditEvents.CountAsync(item =>
                    item.CorrelationId == run.CorrelationId
                    && item.EventType == "ActionValidationLeaseRecovered"));
        }

        public ValueTask DisposeAsync() => keeper.DisposeAsync();

        private async Task SeedAsync(string actionCode)
        {
            await using var database = CreateContext();
            await database.Database.EnsureCreatedAsync();
            database.Tenants.Add(new Tenant
            {
                Id = tenantId,
                ExternalTenantId = $"validation-{tenantId:N}",
                DisplayName = "Pending validation tenant",
                PrimaryDomain = "validation.example.invalid",
                Environment = "test",
                Mode = "change",
                Cloud = "public",
                CreatedAt = Baseline,
                ConcurrencyVersion = 1
            });
            database.PlatformUsers.Add(new PlatformUser
            {
                Id = actorId,
                TenantId = tenantId,
                DirectoryExternalId = $"actor-{actorId:N}",
                DisplayName = "Validation actor",
                Email = "validation-actor@example.invalid",
                RolesJson = "[]"
            });
            database.ManagedObjects.Add(new ManagedObject
            {
                Id = targetId,
                TenantId = tenantId,
                ProviderCode = McopConstants.GraphProviderCode,
                ExternalId = "user-001",
                ObjectType = "identity.user",
                DisplayName = "Durable validation user",
                CanonicalName = "validation@example.invalid",
                Status = "active",
                SourceOfAuthority = "cloud",
                Risk = "low",
                Health = "healthy",
                AccountEnabled = true,
                PropertiesJson = "{}",
                ProviderVersion = 1,
                InventoryVersion = 1,
                CollectedAt = Baseline,
                FreshUntil = Baseline.AddMinutes(30)
            });
            database.ActionPreviews.Add(new ActionPreview
            {
                Id = previewId,
                TenantId = tenantId,
                ActorId = actorId,
                TargetId = targetId,
                ActionCode = actionCode,
                ActionVersion = 1,
                ParametersJson = "{}",
                TargetSnapshotJson = "{}",
                CurrentStateJson = "{}",
                ProposedStateJson = "{}",
                ImpactJson = "{}",
                GuardrailsJson = "{}",
                Risk = "medium",
                Reversibility = "limited",
                ConfirmationJson = "{}",
                Fingerprint = new string('f', 64),
                Status = "consumed",
                ProviderVersion = 1,
                CorrelationId = $"pending-validation-{runId:N}",
                CreatedAt = Baseline.AddMinutes(-1),
                ExpiresAt = Baseline.AddMinutes(30),
                ConsumedAt = Baseline.AddSeconds(-1)
            });
            database.ActionRuns.Add(new ActionRun
            {
                Id = runId,
                TenantId = tenantId,
                PreviewId = previewId,
                ActorId = actorId,
                TargetId = targetId,
                ActionCode = actionCode,
                ActionVersion = 1,
                Status = "running",
                IdempotencyKey = $"pending-validation-{runId:N}",
                IntentHash = new string('i', 64),
                CorrelationId = $"pending-validation-{runId:N}",
                TargetResultsJson = "[]",
                ValidationJson = "{}",
                CreatedAt = Baseline.AddSeconds(-1)
            });
            database.Jobs.Add(new Job
            {
                Id = jobId,
                TenantId = tenantId,
                ActionRunId = runId,
                JobType = "dotnetProviderOperation",
                Status = "running",
                Provider = McopConstants.GraphProviderCode,
                OperationCode = "Graph.Action.V1",
                OperationVersion = 1,
                ParametersJson = JsonSerializer.Serialize(new
                {
                    actionCode,
                    targetExternalId = "user-001",
                    targetObjectType = "identity.user",
                    parameters = new { },
                    expectedProviderVersion = 1,
                    actorId
                }),
                IdempotencyKey = $"pending-validation-{runId:N}",
                Attempts = 1,
                ProgressJson = "{}",
                CorrelationId = $"pending-validation-{runId:N}",
                CreatedAt = Baseline.AddSeconds(-1),
                LeaseId = executionLeaseId,
                LeaseExpiresAt = Baseline.AddMinutes(2),
                WorkerId = "execution-test-worker"
            });
            await database.SaveChangesAsync();
        }

        private McopDbContext CreateContext() => new(options);

        private EfMcopStore Store(McopDbContext database) => new(
            database,
            new ValidationActorContextAccessor(actorId),
            configuration);
    }

    private sealed record ValidationState(
        Job Job,
        ActionRun Run,
        int ChangeCount,
        string? ChangeValidationResult,
        int ActionExecutedAuditCount,
        int ActionValidatedAuditCount,
        int ValidationLeaseRecoveredAuditCount);

    private sealed class ValidationActorContextAccessor(Guid actorId) : IActorContextAccessor
    {
        public ActorContext Current { get; } = new(
            actorId,
            $"actor-{actorId:N}",
            "Validation actor",
            "validation-actor@example.invalid",
            []);
    }

    private sealed class ReadbackOnlyProbeAdapter(ProviderInventoryObject target) : IIdentityProviderAdapter
    {
        public int ExecuteCalls { get; private set; }
        public int ReadbackCalls { get; private set; }

        public ProviderDefinition Definition { get; } = new(
            "probe",
            "Readback probe",
            "probe.v1",
            true,
            true,
            false);

        public Task<ProviderDiagnosticResult> DiagnoseAsync(
            ProviderAdapterContext context,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ProviderInventoryPage> GetInventoryPageAsync(
            ProviderAdapterContext context,
            ProviderInventoryRequest request,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ProviderInventoryObject?> RefreshObjectAsync(
            ProviderAdapterContext context,
            string externalId,
            string objectType,
            CancellationToken cancellationToken)
        {
            ReadbackCalls++;
            return Task.FromResult<ProviderInventoryObject?>(target);
        }

        public Task<ProviderIdentityActionResult> ExecuteIdentityActionAsync(
            ProviderAdapterContext context,
            ProviderIdentityActionRequest request,
            CancellationToken cancellationToken)
        {
            ExecuteCalls++;
            throw new InvalidOperationException("The validation contract must never invoke ExecuteIdentityActionAsync.");
        }
    }
}
