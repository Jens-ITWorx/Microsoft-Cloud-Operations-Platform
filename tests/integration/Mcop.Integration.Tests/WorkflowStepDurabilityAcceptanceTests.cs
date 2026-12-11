using Mcop.Application;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Integration.Tests;

public sealed class WorkflowStepDurabilityAcceptanceTests
{
    private static readonly DateTimeOffset Baseline = new(2026, 8, 15, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task HeartbeatingStep_RemainsOwnedBeyondTwoMinutes_AndIsNotReclaimed()
    {
        await using var fixture = await WorkflowFixture.CreateAsync(mutating: false);
        var claim = await fixture.ClaimAsync("worker-a", Baseline);
        Assert.NotNull(claim);
        Assert.True(
            WorkflowStepDurabilityPolicy.HeartbeatInterval
            < TimeSpan.FromTicks(WorkflowStepDurabilityPolicy.LeaseDuration.Ticks / 3));

        await fixture.HeartbeatAsync(claim!, Baseline.AddMinutes(1));
        await fixture.HeartbeatAsync(claim, Baseline.AddMinutes(2));
        await fixture.ReconcileAsync(Baseline.AddMinutes(2).AddSeconds(1));

        var step = await fixture.ReadStepAsync();
        Assert.Equal("running", step.Status);
        Assert.Equal(claim.LeaseId, step.LeaseId);
        Assert.True(step.LeaseExpiresAt > Baseline.AddMinutes(3));
        Assert.Null(await fixture.ClaimAsync("worker-b", Baseline.AddMinutes(2).AddSeconds(1)));
    }

    [Fact]
    public async Task ExpiredPreEffectLease_IsReconciledAndClaimedWithANewLease()
    {
        await using var fixture = await WorkflowFixture.CreateAsync(mutating: false);
        var first = await fixture.ClaimAsync("worker-a", Baseline);
        Assert.NotNull(first);

        await fixture.ReconcileAsync(Baseline.Add(WorkflowStepDurabilityPolicy.LeaseDuration).AddSeconds(1));
        var recovered = await fixture.ReadStepAsync();
        Assert.Equal("waiting", recovered.Status);
        Assert.Equal("workflow.stepLeaseExpired", recovered.ErrorCode);
        Assert.NotNull(recovered.NextAttemptAt);

        var second = await fixture.ClaimAsync("worker-b", recovered.NextAttemptAt!.Value.AddMilliseconds(1));
        Assert.NotNull(second);
        Assert.NotEqual(first!.LeaseId, second!.LeaseId);
        Assert.Equal(2, second.Step.Attempt);
    }

    [Fact]
    public async Task ExpiredMutatingLease_AfterCommittedMockEffect_RequiresManualValidationWithoutDuplicate()
    {
        await using var fixture = await WorkflowFixture.CreateAsync(mutating: true);
        var claim = await fixture.ClaimAsync("worker-a", Baseline);
        Assert.NotNull(claim);
        await fixture.MarkEffectStartedAsync(claim!, Baseline.AddSeconds(1));
        await fixture.RecordMockEffectAsync(Baseline.AddSeconds(2));

        await fixture.ReconcileAsync(Baseline.Add(WorkflowStepDurabilityPolicy.LeaseDuration).AddSeconds(1));

        var run = await fixture.ReadRunAsync();
        var step = await fixture.ReadStepAsync();
        Assert.Equal("needsManualIntervention", run.Status);
        Assert.Equal("needsManualIntervention", step.Status);
        Assert.Equal("workflow.stepOutcomeUnknown", step.ErrorCode);
        Assert.Equal(1, await fixture.CountMockEffectsAsync());
        Assert.Null(await fixture.ClaimAsync("worker-b", Baseline.AddMinutes(5)));
        Assert.Equal(1, await fixture.CountMockEffectsAsync());
    }

    [Fact]
    public async Task RepeatedWaiting_UsesBoundedBackoff_CoalescesAudits_AndTimesOutMutationToManual()
    {
        await using var fixture = await WorkflowFixture.CreateAsync(mutating: true);
        var now = Baseline;
        var delays = new List<TimeSpan>();
        var waiting = new WorkflowStepOutcome(
            "waiting",
            new Dictionary<string, object?> { ["actionRunIds"] = new[] { fixture.MockEffectId } },
            new Dictionary<string, object?>(),
            "De childaction is nog actief.",
            "workflow.actionJobsRunning",
            true,
            TimeSpan.FromMilliseconds(300));

        for (var index = 0; index < 8; index++)
        {
            var claim = await fixture.ClaimAsync("worker-a", now);
            Assert.NotNull(claim);
            await fixture.MarkEffectStartedAsync(claim!, now.AddMilliseconds(10));
            Assert.True(await fixture.CompleteAsync(claim, waiting, now.AddMilliseconds(20)));
            var step = await fixture.ReadStepAsync();
            Assert.NotNull(step.NextAttemptAt);
            var delay = step.NextAttemptAt!.Value - now.AddMilliseconds(20);
            delays.Add(delay);
            now = step.NextAttemptAt.Value.AddMilliseconds(1);
        }

        Assert.All(delays, delay => Assert.InRange(
            delay,
            WorkflowStepDurabilityPolicy.MinimumBackoff,
            WorkflowStepDurabilityPolicy.MaximumBackoff));
        Assert.True(delays.Zip(delays.Skip(1)).All(pair => pair.Second >= pair.First));
        Assert.Equal(1, await fixture.CountAuditsAsync("WorkflowStepWaiting"));
        Assert.Equal(8, await fixture.CountAttemptsAsync());

        await fixture.AgeWaitAsync(now - WorkflowStepDurabilityPolicy.MaximumWaitElapsed - TimeSpan.FromSeconds(1));
        var finalClaim = await fixture.ClaimAsync("worker-a", now);
        Assert.NotNull(finalClaim);
        await fixture.MarkEffectStartedAsync(finalClaim!, now.AddMilliseconds(10));
        Assert.True(await fixture.CompleteAsync(finalClaim, waiting, now.AddMilliseconds(20)));

        Assert.Equal("needsManualIntervention", (await fixture.ReadRunAsync()).Status);
        Assert.Equal("workflow.mutatingWaitOutcomeUnknown", (await fixture.ReadStepAsync()).ErrorCode);
        Assert.Equal(9, await fixture.CountAttemptsAsync());
        Assert.Equal(1, await fixture.CountAuditsAsync("WorkflowStepWaiting"));
        Assert.Equal(1, await fixture.CountAuditsAsync("WorkflowStepOutcomeUnknown"));
    }

    [Fact]
    public async Task Completion_IsIdempotentForSameLease_AndRejectsAnOldLease()
    {
        await using var fixture = await WorkflowFixture.CreateAsync(mutating: false);
        var first = await fixture.ClaimAsync("worker-a", Baseline);
        Assert.NotNull(first);
        var waiting = new WorkflowStepOutcome(
            "waiting",
            new Dictionary<string, object?>(),
            new Dictionary<string, object?>(),
            "Nog niet gereed.",
            "workflow.childPending",
            true,
            TimeSpan.FromSeconds(1));

        Assert.True(await fixture.CompleteAsync(first!, waiting, Baseline.AddSeconds(1)));
        Assert.False(await fixture.CompleteAsync(first, waiting, Baseline.AddSeconds(1)));
        var due = (await fixture.ReadStepAsync()).NextAttemptAt!.Value;
        var second = await fixture.ClaimAsync("worker-b", due.AddMilliseconds(1));
        Assert.NotNull(second);

        var error = await Assert.ThrowsAsync<McopProblemException>(
            () => fixture.CompleteAsync(first, waiting, due.AddMilliseconds(2)));
        Assert.Equal("workflow.stepLeaseInvalid", error.Code);
        Assert.True(await fixture.CompleteAsync(
            second!,
            new WorkflowStepOutcome(
                "succeeded",
                new Dictionary<string, object?>(),
                new Dictionary<string, object?>(),
                "Gereed."),
            due.AddSeconds(1)));
    }

    [Fact]
    public async Task ActiveCancellation_RejectsHeartbeat_AndStopsNonMutatingStepSafely()
    {
        await using var fixture = await WorkflowFixture.CreateAsync(mutating: false);
        var claim = await fixture.ClaimAsync("worker-a", Baseline);
        Assert.NotNull(claim);
        await fixture.RequestCancellationAsync(Baseline.AddSeconds(1));
        await fixture.HandleCancellationAsync(Baseline.AddSeconds(2));
        Assert.Equal("cancelRequested", (await fixture.ReadRunAsync()).Status);

        var cancellation = await Assert.ThrowsAsync<McopProblemException>(
            () => fixture.HeartbeatAsync(claim!, Baseline.AddSeconds(20)));
        Assert.Equal("workflow.cancellationRequested", cancellation.Code);
        Assert.Equal(claim!.LeaseExpiresAt, (await fixture.ReadStepAsync()).LeaseExpiresAt);
        Assert.True(await fixture.CompleteAsync(
            claim,
            new WorkflowStepOutcome(
                "cancelled",
                new Dictionary<string, object?>(),
                new Dictionary<string, object?>(),
                "Cancellation op veilig punt.",
                "workflow.cancellationRequested"),
            Baseline.AddSeconds(21)));
        await fixture.HandleCancellationAsync(Baseline.AddSeconds(22));

        Assert.Equal("cancelled", (await fixture.ReadRunAsync()).Status);
        Assert.Equal("cancelled", (await fixture.ReadStepAsync()).Status);
        var error = await Assert.ThrowsAsync<McopProblemException>(
            () => fixture.CompleteAsync(
                claim!,
                new WorkflowStepOutcome(
                    "succeeded",
                    new Dictionary<string, object?>(),
                    new Dictionary<string, object?>()),
                Baseline.AddSeconds(23)));
        Assert.Equal("workflow.stepCompletionConflict", error.Code);
    }

    [Fact]
    public async Task ActiveCancellation_DuringMutatingEffect_RequiresManualValidation()
    {
        await using var fixture = await WorkflowFixture.CreateAsync(mutating: true);
        var claim = await fixture.ClaimAsync("worker-a", Baseline);
        Assert.NotNull(claim);
        await fixture.MarkEffectStartedAsync(claim!, Baseline.AddSeconds(1));
        await fixture.RequestCancellationAsync(Baseline.AddSeconds(2));

        var cancellation = await Assert.ThrowsAsync<McopProblemException>(
            () => fixture.HeartbeatAsync(claim, Baseline.AddSeconds(20)));
        Assert.Equal("workflow.cancellationRequested", cancellation.Code);
        Assert.True(await fixture.CompleteAsync(
            claim,
            new WorkflowStepOutcome(
                "needsManualIntervention",
                new Dictionary<string, object?>(),
                new Dictionary<string, object?>(),
                "Een muterend effect kan niet worden uitgesloten.",
                "workflow.cancellationRequested"),
            Baseline.AddSeconds(21)));

        Assert.Equal("needsManualIntervention", (await fixture.ReadRunAsync()).Status);
        Assert.Equal("needsManualIntervention", (await fixture.ReadStepAsync()).Status);
    }

    [Fact]
    public async Task CancellationBeforeEffectMarker_BlocksMutatingExecutionAndCancelsSafely()
    {
        await using var fixture = await WorkflowFixture.CreateAsync(mutating: true);
        var claim = await fixture.ClaimAsync("worker-a", Baseline);
        Assert.NotNull(claim);
        await fixture.RequestCancellationAsync(Baseline.AddSeconds(1));

        var cancellation = await Assert.ThrowsAsync<McopProblemException>(
            () => fixture.MarkEffectStartedAsync(claim!, Baseline.AddSeconds(2)));
        Assert.Equal("workflow.cancellationRequested", cancellation.Code);
        Assert.Null((await fixture.ReadStepAsync()).EffectStartedAt);
        Assert.True(await fixture.CompleteAsync(
            claim!,
            new WorkflowStepOutcome(
                "cancelled",
                new Dictionary<string, object?>(),
                new Dictionary<string, object?>(),
                "Cancellation vóór effect-start.",
                "workflow.cancellationRequested"),
            Baseline.AddSeconds(3)));
        await fixture.HandleCancellationAsync(Baseline.AddSeconds(4));

        Assert.Equal("cancelled", (await fixture.ReadRunAsync()).Status);
        Assert.Equal("cancelled", (await fixture.ReadStepAsync()).Status);
    }

    private sealed class WorkflowFixture : IAsyncDisposable
    {
        private readonly SqliteConnection connection;
        private readonly DbContextOptions<McopDbContext> options;

        private WorkflowFixture(
            SqliteConnection connection,
            DbContextOptions<McopDbContext> options,
            Guid tenantId,
            Guid actorId,
            Guid runId,
            Guid stepId,
            Guid mockEffectId)
        {
            this.connection = connection;
            this.options = options;
            TenantId = tenantId;
            ActorId = actorId;
            RunId = runId;
            StepId = stepId;
            MockEffectId = mockEffectId;
        }

        public Guid TenantId { get; }
        public Guid ActorId { get; }
        public Guid RunId { get; }
        public Guid StepId { get; }
        public Guid MockEffectId { get; }

        public static async Task<WorkflowFixture> CreateAsync(bool mutating)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<McopDbContext>()
                .UseSqlite(connection)
                .Options;
            var tenantId = Guid.NewGuid();
            var actorId = Guid.NewGuid();
            var definitionId = Guid.NewGuid();
            var previewId = Guid.NewGuid();
            var runId = Guid.NewGuid();
            var stepId = Guid.NewGuid();
            var fixture = new WorkflowFixture(
                connection,
                options,
                tenantId,
                actorId,
                runId,
                stepId,
                Guid.NewGuid());
            await using var database = fixture.CreateContext();
            await database.Database.EnsureCreatedAsync();
            database.Tenants.Add(new Tenant
            {
                Id = tenantId,
                ExternalTenantId = $"workflow-durability-{tenantId:N}",
                DisplayName = "Workflow durability tenant",
                PrimaryDomain = "workflow-durability.example",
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
                DisplayName = "Workflow durability actor",
                Email = "workflow-durability@example.invalid",
                RolesJson = "[]"
            });
            database.WorkflowDefinitions.Add(new WorkflowDefinition
            {
                Id = definitionId,
                Code = $"WF-DURABILITY-{Guid.NewGuid():N}",
                Version = 1,
                Name = "Durability fixture",
                Risk = mutating ? "high" : "low",
                Availability = "available",
                DefinitionJson = "{}",
                DefinitionHash = new string('a', 64),
                CreatedAt = Baseline
            });
            database.WorkflowPreviews.Add(new WorkflowPreview
            {
                Id = previewId,
                TenantId = tenantId,
                ActorId = actorId,
                WorkflowDefinitionId = definitionId,
                InputJson = "{}",
                SnapshotJson = "{}",
                StepPlanJson = "[]",
                ImpactJson = "{}",
                WarningsJson = "[]",
                GuardrailsJson = "{}",
                Fingerprint = new string('b', 64),
                Status = "consumed",
                CorrelationId = $"workflow-durability-{runId:N}",
                CreatedAt = Baseline,
                ExpiresAt = Baseline.AddHours(1),
                ConsumedAt = Baseline
            });
            database.WorkflowRuns.Add(new WorkflowRun
            {
                Id = runId,
                TenantId = tenantId,
                ActorId = actorId,
                WorkflowDefinitionId = definitionId,
                PreviewId = previewId,
                Status = "queued",
                InputJson = "{}",
                StateJson = "{}",
                IdempotencyKey = $"workflow-durability-{runId:N}",
                IntentHash = new string('c', 64),
                CorrelationId = $"workflow-durability-{runId:N}",
                ReportJson = "{}",
                CreatedAt = Baseline,
                UpdatedAt = Baseline,
                RowVersion = 1
            });
            database.WorkflowStepRuns.Add(new WorkflowStepRun
            {
                Id = stepId,
                TenantId = tenantId,
                WorkflowRunId = runId,
                StepId = "durable-step",
                Type = mutating ? "action" : "query",
                ActionCode = mutating ? "ACT-TEST-DURABLE" : null,
                Mutating = mutating,
                Status = "pending",
                Sequence = 0,
                InputJson = "{}",
                OutputJson = "{}",
                UpdatedAt = Baseline
            });
            await database.SaveChangesAsync();
            return fixture;
        }

        public async Task<WorkflowStepClaimData?> ClaimAsync(string workerId, DateTimeOffset now)
        {
            await using var database = CreateContext();
            return await new EfWorkflowStore(database).ClaimNextStepAsync(workerId, now, CancellationToken.None);
        }

        public async Task HeartbeatAsync(WorkflowStepClaimData claim, DateTimeOffset now)
        {
            await using var database = CreateContext();
            await new EfWorkflowStore(database).HeartbeatStepLeaseAsync(claim, now, CancellationToken.None);
        }

        public async Task MarkEffectStartedAsync(WorkflowStepClaimData claim, DateTimeOffset now)
        {
            await using var database = CreateContext();
            await new EfWorkflowStore(database).MarkStepEffectStartedAsync(claim, now, CancellationToken.None);
        }

        public async Task ReconcileAsync(DateTimeOffset now)
        {
            await using var database = CreateContext();
            await new EfWorkflowStore(database).ReconcileExpiredStepLeasesAsync(now, CancellationToken.None);
        }

        public async Task<bool> CompleteAsync(
            WorkflowStepClaimData claim,
            WorkflowStepOutcome outcome,
            DateTimeOffset now)
        {
            await using var database = CreateContext();
            return await new EfWorkflowStore(database).CompleteStepAsync(claim, outcome, now, CancellationToken.None);
        }

        public async Task RequestCancellationAsync(DateTimeOffset now)
        {
            await using var database = CreateContext();
            await new EfWorkflowStore(database).RequestCancellationAsync(
                TenantId,
                ActorId,
                RunId,
                "Durability cancellation test",
                $"workflow-durability-{RunId:N}",
                now,
                CancellationToken.None);
        }

        public async Task HandleCancellationAsync(DateTimeOffset now)
        {
            await using var database = CreateContext();
            await new EfWorkflowStore(database).HandlePendingCancellationAsync(now, CancellationToken.None);
        }

        public async Task<WorkflowStepRun> ReadStepAsync()
        {
            await using var database = CreateContext();
            return await database.WorkflowStepRuns.AsNoTracking().SingleAsync(item => item.Id == StepId);
        }

        public async Task<WorkflowRun> ReadRunAsync()
        {
            await using var database = CreateContext();
            return await database.WorkflowRuns.AsNoTracking().SingleAsync(item => item.Id == RunId);
        }

        public async Task<int> CountAttemptsAsync()
        {
            await using var database = CreateContext();
            return await database.WorkflowStepAttempts.CountAsync(item => item.WorkflowRunId == RunId);
        }

        public async Task<int> CountAuditsAsync(string eventType)
        {
            await using var database = CreateContext();
            return await database.AuditEvents.CountAsync(
                item => item.TenantId == TenantId
                    && item.TargetId == RunId.ToString("D")
                    && item.EventType == eventType);
        }

        public async Task AgeWaitAsync(DateTimeOffset waitingSince)
        {
            await using var database = CreateContext();
            var step = await database.WorkflowStepRuns.SingleAsync(item => item.Id == StepId);
            step.WaitingSince = waitingSince;
            await database.SaveChangesAsync();
        }

        public async Task RecordMockEffectAsync(DateTimeOffset now)
        {
            await using var database = CreateContext();
            database.ManagedObjects.Add(new ManagedObject
            {
                Id = MockEffectId,
                TenantId = TenantId,
                ProviderCode = "mock",
                ExternalId = $"mock-effect-{MockEffectId:N}",
                ObjectType = "identity.user",
                DisplayName = "Committed mock effect",
                CanonicalName = $"mock-effect-{MockEffectId:N}@example.invalid",
                Status = "active",
                SourceOfAuthority = "cloud",
                Risk = "low",
                Health = "healthy",
                AccountEnabled = true,
                PropertiesJson = "{}",
                ProviderVersion = 1,
                InventoryVersion = 1,
                CollectionMethod = "workflow-durability-test",
                CoverageJson = "{}",
                CollectedAt = now,
                FreshUntil = now.AddMinutes(30)
            });
            await database.SaveChangesAsync();
        }

        public async Task<int> CountMockEffectsAsync()
        {
            await using var database = CreateContext();
            return await database.ManagedObjects.CountAsync(item => item.Id == MockEffectId);
        }

        public ValueTask DisposeAsync() => connection.DisposeAsync();

        private McopDbContext CreateContext() => new(options);
    }
}
