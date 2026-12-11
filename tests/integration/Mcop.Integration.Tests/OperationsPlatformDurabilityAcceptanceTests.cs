using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Mcop.Integration.Tests;

public sealed class OperationsPlatformDurabilityAcceptanceTests
{
    [Fact]
    public async Task WaitingWindow_RemainsReadOnlyForTwentyFourHoursAndClaimsOnlyAtWindowStart()
    {
        var start = DateTimeOffset.UtcNow;
        var clock = new MutableClock(start);
        using var baseFactory = new McopWebApplicationFactory();
        using var factory = ControlledFactory(baseFactory, clock);
        using var client = factory.CreateClient();
        _ = await client.GetAsync("/api/v1/session");

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<OperationsPlatformService>();
        var window = new MaintenanceWindow
        {
            Id = Guid.NewGuid(),
            TenantId = McopConstants.MockTenantId,
            CreatedBy = McopConstants.MockActorId,
            Name = "24 hour durability window",
            StartsAt = start.AddHours(24),
            EndsAt = start.AddHours(25),
            TimeZone = "UTC",
            AppliesToJson = JsonSerializer.Serialize(new[] { McopConstants.HealthWorkflowCode }),
            Reason = "Bounded wait regression",
            Status = "active",
            RowVersion = 1,
            CreatedAt = start,
            UpdatedAt = start
        };
        var schedule = NewHealthSchedule(start, window.Id);
        var occurrence = NewOccurrence(schedule, start, "waitingWindow", attempt: 0);
        occurrence.FailureCode = "schedule.windowNotOpen";
        database.MaintenanceWindows.Add(window);
        database.OperationalSchedules.Add(schedule);
        database.ScheduleOccurrences.Add(occurrence);
        await database.SaveChangesAsync();

        for (var quarterHour = 0; quarterHour < 96; quarterHour++)
        {
            clock.UtcNow = start.AddMinutes(quarterHour * 15);
            await service.ProcessDueWorkAsync(CancellationToken.None);
        }

        database.ChangeTracker.Clear();
        var waiting = await database.ScheduleOccurrences.AsNoTracking()
            .SingleAsync(item => item.Id == occurrence.Id);
        Assert.Equal("waitingWindow", waiting.Status);
        Assert.Equal(0, waiting.Attempt);
        Assert.Null(waiting.WorkflowRunId);
        Assert.False(await database.AuditEvents.AnyAsync(item =>
            item.TargetId == occurrence.Id.ToString("D")));

        clock.UtcNow = window.StartsAt;
        await service.ProcessDueWorkAsync(CancellationToken.None);
        database.ChangeTracker.Clear();
        var accepted = await database.ScheduleOccurrences.AsNoTracking()
            .SingleAsync(item => item.Id == occurrence.Id);
        Assert.Equal("succeeded", accepted.Status);
        Assert.Equal(1, accepted.Attempt);
        Assert.NotNull(accepted.WorkflowRunId);
        Assert.Equal(1, await database.WorkflowRuns.CountAsync(item =>
            item.IdempotencyKey == WorkflowKey(schedule, occurrence)));
    }

    [Fact]
    public async Task StaleExecution_RecoversPreDispatchLinksPersistedChildAndRepairsEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new MutableClock(now);
        using var baseFactory = new McopWebApplicationFactory();
        using var factory = ControlledFactory(baseFactory, clock);
        using var client = factory.CreateClient();
        _ = await client.GetAsync("/api/v1/session");

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<OperationsPlatformService>();

        var retrySchedule = NewHealthSchedule(now);
        var retryOccurrence = NewOccurrence(retrySchedule, now, "executing", attempt: 1);
        retryOccurrence.StartedAt = now.AddMinutes(-5);
        database.OperationalSchedules.Add(retrySchedule);
        database.ScheduleOccurrences.Add(retryOccurrence);
        await database.SaveChangesAsync();

        await service.ProcessDueWorkAsync(CancellationToken.None);
        database.ChangeTracker.Clear();
        var retried = await database.ScheduleOccurrences.AsNoTracking()
            .SingleAsync(item => item.Id == retryOccurrence.Id);
        Assert.Equal("succeeded", retried.Status);
        Assert.Equal(2, retried.Attempt);
        Assert.NotNull(retried.WorkflowRunId);
        Assert.Equal(1, await database.WorkflowRuns.CountAsync(item =>
            item.IdempotencyKey == WorkflowKey(retrySchedule, retryOccurrence)));

        var linkedSchedule = NewHealthSchedule(now.AddSeconds(1));
        var linkedOccurrence = NewOccurrence(linkedSchedule, now.AddSeconds(1), "executing", attempt: 1);
        linkedOccurrence.StartedAt = now.AddMinutes(-5);
        database.OperationalSchedules.Add(linkedSchedule);
        database.ScheduleOccurrences.Add(linkedOccurrence);
        await database.SaveChangesAsync();
        var persistedChild = await StartHealthRunAsync(
            scope.ServiceProvider,
            linkedSchedule,
            linkedOccurrence);

        await service.ProcessDueWorkAsync(CancellationToken.None);
        database.ChangeTracker.Clear();
        var linked = await database.ScheduleOccurrences.AsNoTracking()
            .SingleAsync(item => item.Id == linkedOccurrence.Id);
        Assert.Equal("succeeded", linked.Status);
        Assert.Equal(1, linked.Attempt);
        Assert.Equal(persistedChild.Id, linked.WorkflowRunId);
        Assert.Equal(1, await database.WorkflowRuns.CountAsync(item =>
            item.IdempotencyKey == WorkflowKey(linkedSchedule, linkedOccurrence)));

        var evidenceSchedule = NewHealthSchedule(now.AddSeconds(2));
        var evidenceOccurrence = NewOccurrence(
            evidenceSchedule,
            now.AddSeconds(2),
            "succeeded",
            attempt: 1);
        evidenceOccurrence.StartedAt = now.AddMinutes(-5);
        evidenceOccurrence.CompletedAt = now;
        database.OperationalSchedules.Add(evidenceSchedule);
        database.ScheduleOccurrences.Add(evidenceOccurrence);
        await database.SaveChangesAsync();
        var evidenceChild = await StartHealthRunAsync(
            scope.ServiceProvider,
            evidenceSchedule,
            evidenceOccurrence);
        evidenceOccurrence.WorkflowRunId = evidenceChild.Id;
        await database.SaveChangesAsync();

        await service.ProcessDueWorkAsync(CancellationToken.None);
        var targetId = evidenceOccurrence.Id.ToString("D");
        Assert.Equal(1, await database.AuditEvents.CountAsync(item =>
            item.EventType == "ScheduleOccurrenceAccepted" && item.TargetId == targetId));
        Assert.Equal(1, await database.OperationalNotifications.CountAsync(item =>
            item.DedupeKey == $"schedule-success:{evidenceOccurrence.Id:D}"));
        Assert.Equal(1, await database.WorkflowRuns.CountAsync(item =>
            item.IdempotencyKey == WorkflowKey(evidenceSchedule, evidenceOccurrence)));
    }

    [Fact]
    public async Task RepeatedAmbiguousExecutionClaim_IsBlockedWithoutAnotherDispatch()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new MutableClock(now);
        using var baseFactory = new McopWebApplicationFactory();
        using var factory = ControlledFactory(baseFactory, clock);
        using var client = factory.CreateClient();
        _ = await client.GetAsync("/api/v1/session");

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<OperationsPlatformService>();
        var schedule = NewHealthSchedule(now);
        var occurrence = NewOccurrence(schedule, now, "executing", attempt: 2);
        occurrence.StartedAt = now.AddMinutes(-5);
        database.OperationalSchedules.Add(schedule);
        database.ScheduleOccurrences.Add(occurrence);
        await database.SaveChangesAsync();

        await service.ProcessDueWorkAsync(CancellationToken.None);
        database.ChangeTracker.Clear();
        var blocked = await database.ScheduleOccurrences.AsNoTracking()
            .SingleAsync(item => item.Id == occurrence.Id);
        Assert.Equal("blocked", blocked.Status);
        Assert.Equal("schedule.executionAmbiguous", blocked.FailureCode);
        Assert.Equal(2, blocked.Attempt);
        Assert.False(await database.WorkflowRuns.AnyAsync(item =>
            item.IdempotencyKey == WorkflowKey(schedule, occurrence)));
    }

    [Fact]
    public async Task ValidApproval_WakesExactlyOneOccurrenceWithoutCountingAnAttempt()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new MutableClock(now);
        using var baseFactory = new McopWebApplicationFactory();
        using var factory = ControlledFactory(baseFactory, clock);
        using var client = factory.CreateClient();
        _ = await client.GetAsync("/api/v1/session");

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var schedule = NewHealthSchedule(now, requiresApproval: true);
        var first = NewOccurrence(schedule, now, "waitingApproval", attempt: 0);
        var second = NewOccurrence(schedule, now.AddMinutes(1), "waitingApproval", attempt: 0);
        var approval = NewApproval(schedule, now);
        var approverId = Guid.NewGuid();
        database.PlatformUsers.Add(new PlatformUser
        {
            Id = approverId,
            TenantId = McopConstants.MockTenantId,
            DisplayName = "Durability Approver",
            Email = "durability-approver@example.test",
            DirectoryExternalId = $"durability-approver-{approverId:N}",
            RolesJson = JsonSerializer.Serialize(new[] { McopConstants.CloudAdministratorRole })
        });
        database.TenantAccessGrants.Add(TenantGrantTestData.Create(
            approverId,
            ["configuration"],
            ["read", "execute"]));
        database.OperationalSchedules.Add(schedule);
        database.ScheduleOccurrences.AddRange(first, second);
        database.ApprovalRequests.Add(approval);
        await database.SaveChangesAsync();

        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<OperationsPlatformService>();
        using (actorScope.Push(new ActorContext(
                   approverId,
                   $"durability-approver-{approverId:N}",
                   "Durability Approver",
                   "durability-approver@example.test",
                   [McopConstants.CloudAdministratorRole])))
        {
            var result = await service.DecideApprovalAsync(
                approval.Id,
                new ApprovalDecisionDto("approved", "Exacte intent gecontroleerd"),
                "durability-approval-wake",
                CancellationToken.None);
            Assert.Equal("approved", result.Status);
        }

        database.ChangeTracker.Clear();
        var occurrences = (await database.ScheduleOccurrences.AsNoTracking()
            .Where(item => item.ScheduleId == schedule.Id)
            .ToListAsync())
            .OrderBy(item => item.PlannedFor)
            .ToList();
        Assert.Equal("queued", occurrences[0].Status);
        Assert.Equal("waitingApproval", occurrences[1].Status);
        Assert.All(occurrences, item => Assert.Equal(0, item.Attempt));
    }

    [Fact]
    public async Task CreatorGrantRevoke_BlocksBeforeExecutionClaim()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new MutableClock(now);
        using var baseFactory = new McopWebApplicationFactory();
        using var factory = ControlledFactory(baseFactory, clock);
        using var client = factory.CreateClient();
        _ = await client.GetAsync("/api/v1/session");

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<OperationsPlatformService>();
        var schedule = NewHealthSchedule(now);
        var occurrence = NewOccurrence(schedule, now, "queued", attempt: 0);
        var grant = await database.TenantAccessGrants.SingleAsync(item =>
            item.TenantId == McopConstants.MockTenantId
            && item.ActorId == McopConstants.MockActorId);
        grant.Status = "revoked";
        database.OperationalSchedules.Add(schedule);
        database.ScheduleOccurrences.Add(occurrence);
        await database.SaveChangesAsync();

        await service.ProcessDueWorkAsync(CancellationToken.None);
        database.ChangeTracker.Clear();
        var blocked = await database.ScheduleOccurrences.AsNoTracking()
            .SingleAsync(item => item.Id == occurrence.Id);
        Assert.Equal("blocked", blocked.Status);
        Assert.Equal("tenancy.activeContextDenied", blocked.FailureCode);
        Assert.Equal(0, blocked.Attempt);
        Assert.False(await database.WorkflowRuns.AnyAsync(item =>
            item.IdempotencyKey == WorkflowKey(schedule, occurrence)));
    }

    [Fact]
    public async Task Lifecycle_ReconcilesStaleRunAndPersistsInjectedFailureWithFreshContext()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new MutableClock(now);
        var interceptor = new FailLifecycleCompletionOnceInterceptor();
        using var baseFactory = new McopWebApplicationFactory();
        using var factory = ControlledFactory(baseFactory, clock, interceptor);
        using var client = factory.CreateClient();
        _ = await client.GetAsync("/api/v1/session");

        Guid staleRunId;
        Guid duePolicyId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var database = seedScope.ServiceProvider.GetRequiredService<McopDbContext>();
            var stalePolicy = NewLifecyclePolicy(now, enabled: false, "Stale lifecycle policy");
            var duePolicy = NewLifecyclePolicy(now, enabled: true, "Injected failure policy");
            duePolicyId = duePolicy.Id;
            var staleRun = new LifecycleRun
            {
                Id = Guid.NewGuid(),
                TenantId = McopConstants.MockTenantId,
                LifecyclePolicyId = stalePolicy.Id,
                Status = "running",
                CountsJson = "{}",
                CorrelationId = $"lifecycle-stale-{Guid.NewGuid():N}",
                CreatedAt = now.AddMinutes(-10),
                StartedAt = now.AddMinutes(-10)
            };
            staleRunId = staleRun.Id;
            database.LifecyclePolicies.AddRange(stalePolicy, duePolicy);
            database.LifecycleRuns.Add(staleRun);
            await database.SaveChangesAsync();
        }

        using (var executionScope = factory.Services.CreateScope())
        {
            var service = executionScope.ServiceProvider.GetRequiredService<OperationsPlatformService>();
            await service.ProcessDueWorkAsync(CancellationToken.None);
        }

        using var verificationScope = factory.Services.CreateScope();
        var verification = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        var stale = await verification.LifecycleRuns.AsNoTracking()
            .SingleAsync(item => item.Id == staleRunId);
        Assert.Equal("interrupted", stale.Status);
        Assert.NotNull(stale.CompletedAt);
        var failed = await verification.LifecycleRuns.AsNoTracking()
            .SingleAsync(item => item.LifecyclePolicyId == duePolicyId);
        Assert.Equal("failed", failed.Status);
        Assert.NotNull(failed.CompletedAt);
        using var counts = JsonDocument.Parse(failed.CountsJson);
        Assert.Equal(
            "lifecycle.unexpectedFailure",
            counts.RootElement.GetProperty("failureCode").GetString());
        Assert.True(interceptor.FailureInjected);
    }

    private static WebApplicationFactory<Program> ControlledFactory(
        McopWebApplicationFactory baseFactory,
        MutableClock clock,
        FailLifecycleCompletionOnceInterceptor? interceptor = null) =>
        baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IClock>();
                services.AddSingleton<IClock>(clock);
                var operationsWorker = services
                    .Where(item => item.ServiceType == typeof(IHostedService)
                        && item.ImplementationType == typeof(OperationsPlatformWorker))
                    .ToList();
                foreach (var descriptor in operationsWorker)
                {
                    services.Remove(descriptor);
                }
                if (interceptor is not null)
                {
                    services.AddSingleton(interceptor);
                    services.AddDbContext<McopDbContext>((provider, options) =>
                        options.AddInterceptors(
                            provider.GetRequiredService<FailLifecycleCompletionOnceInterceptor>()));
                }
            }));

    private static OperationalSchedule NewHealthSchedule(
        DateTimeOffset now,
        Guid? windowId = null,
        bool requiresApproval = false) =>
        new()
        {
            Id = Guid.NewGuid(),
            TenantId = McopConstants.MockTenantId,
            CreatedBy = McopConstants.MockActorId,
            Name = $"Durability health {Guid.NewGuid():N}",
            ScheduleType = "healthScan",
            TargetCode = McopConstants.HealthWorkflowCode,
            TargetVersion = McopConstants.HealthWorkflowVersion,
            InputJson = """{"scope":["platform"],"forceRefresh":false}""",
            TimingKind = "once",
            RunAt = now,
            TimeZone = "UTC",
            MaintenanceWindowId = windowId,
            RequiresApproval = requiresApproval,
            IntentHash = new string('a', 64),
            Status = "completed",
            Enabled = false,
            LastRunAt = now,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };

    private static ScheduleOccurrence NewOccurrence(
        OperationalSchedule schedule,
        DateTimeOffset plannedFor,
        string status,
        int attempt) =>
        new()
        {
            Id = Guid.NewGuid(),
            TenantId = schedule.TenantId,
            ScheduleId = schedule.Id,
            PlannedFor = plannedFor,
            Status = status,
            Attempt = attempt,
            CorrelationId = $"schedule-durability-{Guid.NewGuid():N}",
            CreatedAt = plannedFor
        };

    private static ApprovalRequest NewApproval(
        OperationalSchedule schedule,
        DateTimeOffset now) =>
        new()
        {
            Id = Guid.NewGuid(),
            TenantId = schedule.TenantId,
            RequesterId = schedule.CreatedBy,
            TargetKind = "schedule",
            TargetId = schedule.Id,
            TargetCode = schedule.TargetCode,
            TargetVersion = schedule.TargetVersion,
            Environment = "test",
            CanonicalInputHash = new string('b', 64),
            TargetSetHash = new string('c', 64),
            IntentHash = schedule.IntentHash,
            Status = "pending",
            Reason = "Durability approval",
            CreatedAt = now,
            ExpiresAt = now.AddHours(1)
        };

    private static LifecyclePolicy NewLifecyclePolicy(
        DateTimeOffset now,
        bool enabled,
        string name) =>
        new()
        {
            Id = Guid.NewGuid(),
            TenantId = McopConstants.MockTenantId,
            CreatedBy = McopConstants.MockActorId,
            Name = $"{name} {Guid.NewGuid():N}",
            Scope = "identity.users",
            InactiveDays = 30,
            RepeatEveryMinutes = 60,
            Enabled = enabled,
            NextRunAt = now,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };

    private static async Task<WorkflowRunDto> StartHealthRunAsync(
        IServiceProvider services,
        OperationalSchedule schedule,
        ScheduleOccurrence occurrence)
    {
        var database = services.GetRequiredService<McopDbContext>();
        var user = await database.PlatformUsers.AsNoTracking()
            .SingleAsync(item => item.Id == McopConstants.MockActorId);
        var actorScope = services.GetRequiredService<IActorContextScope>();
        var governance = services.GetRequiredService<M8GovernanceService>();
        using (actorScope.Push(new ActorContext(
                   user.Id,
                   user.DirectoryExternalId,
                   user.DisplayName,
                   user.Email,
                   JsonSerializer.Deserialize<string[]>(user.RolesJson) ?? [],
                   McopConstants.MockPlatformSessionId,
                   "mock")))
        {
            return await governance.StartHealthScanAsync(
                new HealthScanRequestDto(["platform"], false),
                WorkflowKey(schedule, occurrence),
                occurrence.CorrelationId,
                CancellationToken.None);
        }
    }

    private static string WorkflowKey(
        OperationalSchedule schedule,
        ScheduleOccurrence occurrence) =>
        $"schedule-health-{schedule.Id:N}-{occurrence.Id:N}";

    private sealed class MutableClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
    }

    private sealed class FailLifecycleCompletionOnceInterceptor : SaveChangesInterceptor
    {
        private int injected;

        public bool FailureInjected => Volatile.Read(ref injected) != 0;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } context
                && context.ChangeTracker.Entries<LifecycleRun>().Any(item =>
                    item.State == EntityState.Modified
                    && item.Entity.Status == "succeeded")
                && Interlocked.CompareExchange(ref injected, 1, 0) == 0)
            {
                throw new DbUpdateException("Injected lifecycle completion persistence failure.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
