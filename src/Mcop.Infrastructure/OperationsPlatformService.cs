using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Linq.Expressions;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Infrastructure;

public sealed class OperationsPlatformService(
    McopDbContext database,
    IActorContextAccessor actorAccessor,
    IMcopStore coreStore,
    IActorContextScope actorScope,
    IServiceScopeFactory scopeFactory,
    IClock clock,
    IConfiguration configuration,
    ActionDispatchService actionDispatch,
    M7WorkflowService workflowService,
    M8GovernanceService governanceService)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IServiceScopeFactory serviceScopeFactory = scopeFactory;
    private static readonly TimeSpan StaleOccurrenceClaimAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StaleLifecycleRunAge = TimeSpan.FromMinutes(2);
    private const int MaximumOccurrenceExecutionAttempts = 2;
    private static readonly IReadOnlySet<string> ScheduleTypes =
        Set("action", "workflow", "healthScan");
    private static readonly IReadOnlySet<string> TimingKinds = Set("once", "interval");
    private static readonly IReadOnlySet<string> TaskStatuses =
        Set("open", "inProgress", "completed", "dismissed");
    private static readonly IReadOnlySet<string> NotificationStatuses =
        Set("unread", "read", "archived");
    private static readonly IReadOnlySet<string> Priorities =
        Set("low", "normal", "high", "critical");
    private static readonly IReadOnlySet<string> NotificationSeverities =
        Set("info", "attention", "warning", "critical");
    private static readonly IReadOnlySet<string> SavedViewDomains =
        Set("operations", "tasks", "approvals", "notifications", "lifecycle", "changeCalendar");
    private static readonly IReadOnlySet<string> SavedViewFilterKeys =
        Set("status", "priority", "sourceType", "severity", "targetCode", "scheduleType");
    private static readonly IReadOnlySet<string> SavedViewColumns =
        Set("name", "status", "priority", "sourceType", "targetCode", "nextRunAt", "createdAt", "dueAt", "severity");
    private static readonly IReadOnlySet<string> SavedViewSorts =
        Set("createdAt:asc", "createdAt:desc", "dueAt:asc", "dueAt:desc", "priority:asc", "priority:desc", "nextRunAt:asc", "nextRunAt:desc");
    private static readonly IReadOnlySet<string> ForbiddenPayloadNames =
        Set("password", "passwordProfile", "token", "accessToken", "refreshToken", "secret", "credential", "clientSecret");
    private static readonly IReadOnlyDictionary<string, (string Title, string Message)> NotificationTemplates =
        new Dictionary<string, (string Title, string Message)>(StringComparer.Ordinal)
        {
            ["OPS_MANUAL_NOTICE_V1"] = ("Operationele melding", "{message}"),
            ["OPS_APPROVAL_REQUESTED_V1"] = ("Goedkeuring vereist", "Een exacte schedule-intentie wacht op een onafhankelijke goedkeurder."),
            ["OPS_SCHEDULE_BLOCKED_V1"] = ("Schedule geblokkeerd", "{message}"),
            ["OPS_SCHEDULE_SUCCEEDED_V1"] = ("Schedule uitgevoerd", "De geplande operationele uitvoering is veilig afgerond."),
            ["OPS_LIFECYCLE_REVIEW_V1"] = ("Lifecycle-review vereist", "{message}")
        };

    public async Task<OperationsPlatformSnapshotDto> GetSnapshotAsync(
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("read", cancellationToken);
        var windows = await PortableOrderAsync(
            database.MaintenanceWindows.AsNoTracking().Where(item => item.TenantId == scope.TenantId),
            item => item.StartsAt,
            item => item.StartsAt,
            descending: false,
            cancellationToken);
        var schedules = await PortableOrderAsync(
            database.OperationalSchedules.AsNoTracking().Where(item => item.TenantId == scope.TenantId),
            item => item.NextRunAt,
            item => item.NextRunAt,
            descending: false,
            cancellationToken);
        var targetIds = schedules
            .Where(item => item.TargetId.HasValue)
            .Select(item => item.TargetId!.Value)
            .Distinct()
            .ToArray();
        var scheduleTargetTypes = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && targetIds.Contains(item.Id)
                && item.DeletedAt == null)
            .ToDictionaryAsync(item => item.Id, item => item.ObjectType, cancellationToken);
        schedules = schedules.Where(item => item.TargetId is not { } targetId
                || scheduleTargetTypes.TryGetValue(targetId, out var objectType)
                    && TenantGrantAuthorization.AllowsObject(scope.Session, objectType))
            .ToList();
        var visibleScheduleIds = schedules.Select(item => item.Id).ToHashSet();
        var occurrences = await PortableOrderAsync(
            database.ScheduleOccurrences.AsNoTracking().Where(item => item.TenantId == scope.TenantId),
            item => item.CreatedAt,
            item => item.CreatedAt,
            descending: true,
            cancellationToken);
        var approvals = await PortableOrderAsync(
            database.ApprovalRequests.AsNoTracking().Where(item => item.TenantId == scope.TenantId),
            item => item.ExpiresAt,
            item => item.ExpiresAt,
            descending: false,
            cancellationToken);
        var snapshotNow = clock.UtcNow;
        foreach (var approval in approvals.Where(item =>
                     (item.Status is "pending" or "approved")
                     && item.ExpiresAt <= snapshotNow))
        {
            approval.Status = "expired";
            approval.DecidedAt ??= snapshotNow;
        }
        approvals = approvals.OrderBy(item => item.Status == "pending" ? 0 : 1)
            .ThenBy(item => item.ExpiresAt)
            .ToList();
        var tasks = await PortableOrderAsync(
            database.OperationalTasks.AsNoTracking().Where(item => item.TenantId == scope.TenantId),
            item => item.DueAt,
            item => item.DueAt,
            descending: false,
            cancellationToken);
        tasks = tasks.OrderBy(item => item.Status == "open" ? 0 : 1)
            .ThenBy(item => item.DueAt)
            .ToList();
        var notifications = await PortableOrderAsync(
            database.OperationalNotifications.AsNoTracking().Where(item => item.TenantId == scope.TenantId),
            item => item.CreatedAt,
            item => item.CreatedAt,
            descending: true,
            cancellationToken);
        notifications = notifications.OrderBy(item => item.Status == "unread" ? 0 : 1)
            .ThenByDescending(item => item.CreatedAt)
            .ToList();
        var views = await database.SavedViews.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && (item.OwnerId == scope.Actor.PlatformUserId || item.IsShared))
            .OrderBy(item => item.DomainCode)
            .ThenBy(item => item.Name)
            .Take(100)
            .ToListAsync(cancellationToken);
        var policies = await PortableOrderAsync(
            database.LifecyclePolicies.AsNoTracking().Where(item => item.TenantId == scope.TenantId),
            item => item.NextRunAt,
            item => item.NextRunAt,
            descending: false,
            cancellationToken);
        var lifecycleRuns = await PortableOrderAsync(
            database.LifecycleRuns.AsNoTracking().Where(item => item.TenantId == scope.TenantId),
            item => item.CreatedAt,
            item => item.CreatedAt,
            descending: true,
            cancellationToken);
        occurrences = occurrences
            .Where(item => visibleScheduleIds.Contains(item.ScheduleId))
            .ToList();
        var visibleOccurrenceIds = occurrences.Select(item => item.Id).ToHashSet();
        approvals = approvals
            .Where(item => item.TargetKind != "schedule"
                || visibleScheduleIds.Contains(item.TargetId))
            .ToList();
        var visibleApprovalIds = approvals.Select(item => item.Id).ToHashSet();
        var canReadLifecycle = TenantGrantAuthorization.AllowsObject(
            scope.Session,
            "identity.user");
        if (!canReadLifecycle)
        {
            policies = [];
            lifecycleRuns = [];
        }
        tasks = tasks.Where(item => item.SourceType switch
            {
                "lifecycle" => canReadLifecycle,
                "scheduleOccurrence" => visibleOccurrenceIds.Contains(item.SourceId),
                "approval" => visibleApprovalIds.Contains(item.SourceId),
                _ => true
            })
            .ToList();
        notifications = notifications.Where(item => item.SourceType switch
            {
                "lifecycle" => canReadLifecycle,
                "scheduleOccurrence" => visibleOccurrenceIds.Contains(item.SourceId),
                "approval" => visibleApprovalIds.Contains(item.SourceId),
                _ => true
            })
            .ToList();
        return new OperationsPlatformSnapshotDto(
            windows.Select(MapWindow).ToArray(),
            schedules.Select(MapSchedule).ToArray(),
            occurrences.Select(MapOccurrence).ToArray(),
            approvals.Select(MapApproval).ToArray(),
            tasks.Select(MapTask).ToArray(),
            notifications.Select(MapNotification).ToArray(),
            views.Select(MapSavedView).ToArray(),
            policies.Select(MapLifecyclePolicy).ToArray(),
            lifecycleRuns.Select(MapLifecycleRun).ToArray());
    }

    public async Task<MaintenanceWindowDto> CreateMaintenanceWindowAsync(
        MaintenanceWindowCreateDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        RequirePlanningMode(scope.Tenant);
        var name = RequiredText(request.Name, "maintenanceWindow.nameInvalid", 2, 120);
        var reason = RequiredText(request.Reason, "maintenanceWindow.reasonInvalid", 5, 500);
        if (request.EndsAt <= request.StartsAt || request.EndsAt - request.StartsAt > TimeSpan.FromDays(31))
        {
            throw Problem(400, "maintenanceWindow.rangeInvalid", "Maintenance window ongeldig", "Het eindmoment moet na het begin liggen en het window mag maximaal 31 dagen duren.");
        }

        var timeZone = ValidateTimeZone(request.TimeZone);
        var appliesTo = request.AppliesTo.Select(value => value.Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (appliesTo.Length == 0 || appliesTo.Any(value => value.Length > 64))
        {
            throw Problem(400, "maintenanceWindow.scopeInvalid", "Windowbereik ongeldig", "Geef ten minste één geldige action- of workflowcode op.");
        }

        var now = clock.UtcNow;
        var window = new MaintenanceWindow
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            CreatedBy = scope.Actor.PlatformUserId,
            Name = name,
            StartsAt = request.StartsAt.ToUniversalTime(),
            EndsAt = request.EndsAt.ToUniversalTime(),
            TimeZone = timeZone,
            AppliesToJson = Serialize(appliesTo),
            Reason = reason,
            Status = "active",
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        database.MaintenanceWindows.Add(window);
        AddAudit(scope, "MaintenanceWindowCreated", "maintenanceWindow", window.Id, correlationId,
            "Een tenantgebonden maintenance window is vastgelegd.",
            new { window.Id, window.Name, window.StartsAt, window.EndsAt, appliesTo });
        await database.SaveChangesAsync(cancellationToken);
        return MapWindow(window);
    }

    public async Task<ScheduleDto> CreateScheduleAsync(
        ScheduleCreateDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        RequirePlanningMode(scope.Tenant);
        var name = RequiredText(request.Name, "schedule.nameInvalid", 2, 120);
        var reason = RequiredText(request.Reason, "schedule.reasonInvalid", 5, 500);
        if (!string.Equals(request.ConfirmationText, $"SCHEDULE {name}", StringComparison.Ordinal))
        {
            throw Problem(400, "schedule.confirmationMismatch", "Schedulebevestiging ongeldig", $"Typ exact SCHEDULE {name}.");
        }

        var scheduleType = NormalizeSet(request.ScheduleType, ScheduleTypes, "schedule.typeInvalid");
        var timingKind = NormalizeSet(request.TimingKind, TimingKinds, "schedule.timingInvalid");
        var timeZone = ValidateTimeZone(request.TimeZone);
        ValidateSafePayload(request.Input);
        var inputJson = CanonicalJson(request.Input);
        var targetCode = RequiredText(request.TargetCode, "schedule.targetInvalid", 3, 64);
        if (request.TargetVersion < 1)
        {
            throw Problem(400, "schedule.versionInvalid", "Targetversie ongeldig", "Gebruik een immutable targetversie groter dan nul.");
        }

        var (risk, canonicalType) = await ValidateTargetAsync(
            scope,
            scheduleType,
            targetCode,
            request.TargetVersion,
            request.TargetId,
            cancellationToken);
        var requiresApproval = OperationsPlatformPolicy.RequiresIndependentApproval(
            risk,
            request.RequiresApproval);
        var now = clock.UtcNow;
        var nextRunAt = ValidateTiming(timingKind, request.RunAt, request.RepeatEveryMinutes, now);
        MaintenanceWindow? window = null;
        if (request.MaintenanceWindowId is not null)
        {
            window = await database.MaintenanceWindows.SingleOrDefaultAsync(
                item => item.Id == request.MaintenanceWindowId
                    && item.TenantId == scope.TenantId
                    && item.Status == "active",
                cancellationToken)
                ?? throw Problem(404, "maintenanceWindow.notFound", "Maintenance window niet gevonden", "Selecteer een actief window uit de huidige tenant.");
            var allowed = DeserializeStrings(window.AppliesToJson);
            if (!allowed.Contains(targetCode, StringComparer.Ordinal) && !allowed.Contains("*", StringComparer.Ordinal))
            {
                throw Problem(409, "maintenanceWindow.targetMismatch", "Target valt buiten window", "Het geselecteerde maintenance window staat deze targetcode niet toe.");
            }
        }

        if (requiresApproval && canonicalType != "healthScan" && window is null)
        {
            throw Problem(400, "schedule.windowRequired", "Maintenance window vereist", "High-risk scheduled uitvoering vereist een expliciet maintenance window.");
        }

        var scheduleId = Guid.NewGuid();
        var intentHash = Hash(
            $"{scope.TenantId:D}|{scheduleId:D}|{canonicalType}|{targetCode}|{request.TargetVersion}|{request.TargetId:D}|{inputJson}|{timingKind}|{nextRunAt:O}|{request.RepeatEveryMinutes}|{window?.Id:D}|1");
        var schedule = new OperationalSchedule
        {
            Id = scheduleId,
            TenantId = scope.TenantId,
            CreatedBy = scope.Actor.PlatformUserId,
            Name = name,
            ScheduleType = canonicalType,
            TargetCode = targetCode,
            TargetVersion = request.TargetVersion,
            TargetId = request.TargetId,
            InputJson = inputJson,
            TimingKind = timingKind,
            RunAt = timingKind == "once" ? nextRunAt : request.RunAt?.ToUniversalTime(),
            RepeatEveryMinutes = timingKind == "interval" ? request.RepeatEveryMinutes : null,
            TimeZone = timeZone,
            MaintenanceWindowId = window?.Id,
            RequiresApproval = requiresApproval,
            IntentHash = intentHash,
            Status = "active",
            Enabled = true,
            NextRunAt = nextRunAt,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        database.OperationalSchedules.Add(schedule);
        if (requiresApproval)
        {
            AddApprovalAndTask(scope, schedule, reason, nextRunAt, now);
        }
        AddAudit(scope, "ScheduleCreated", "schedule", schedule.Id, correlationId,
            $"{McopConstants.ScheduleActionCode} heeft een immutable scheduled intent vastgelegd.",
            new
            {
                schedule.Id,
                schedule.Name,
                schedule.ScheduleType,
                schedule.TargetCode,
                schedule.TargetVersion,
                schedule.TargetId,
                schedule.TimingKind,
                schedule.NextRunAt,
                schedule.MaintenanceWindowId,
                schedule.RequiresApproval,
                schedule.IntentHash,
                inputHash = Hash(inputJson),
                reason
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapSchedule(schedule);
    }

    public async Task<MaintenanceWindowDto> SetMaintenanceWindowStateAsync(
        Guid id,
        MaintenanceWindowStateDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        RequirePlanningMode(scope.Tenant);
        var state = NormalizeSet(request.State, Set("active", "cancelled"), "maintenanceWindow.stateInvalid");
        var reason = RequiredText(request.Reason, "maintenanceWindow.reasonInvalid", 5, 500);
        var window = await database.MaintenanceWindows.SingleOrDefaultAsync(
            item => item.Id == id && item.TenantId == scope.TenantId,
            cancellationToken)
            ?? throw Problem(404, "maintenanceWindow.notFound", "Maintenance window niet gevonden", "Het window bestaat niet in de actieve tenant.");
        if (window.Status == "cancelled")
        {
            throw Problem(409, "maintenanceWindow.terminal", "Window is geannuleerd", "Een geannuleerd window wordt niet heropend; maak een nieuw expliciet window.");
        }
        window.Status = state;
        window.RowVersion++;
        window.UpdatedAt = clock.UtcNow;
        AddAudit(scope, state == "cancelled" ? "MaintenanceWindowCancelled" : "MaintenanceWindowActivated",
            "maintenanceWindow", window.Id, correlationId,
            $"Maintenance window is naar {state} gezet.",
            new { window.Id, state, reason });
        await database.SaveChangesAsync(cancellationToken);
        return MapWindow(window);
    }

    public async Task<ScheduleDto> SetScheduleStateAsync(
        Guid id,
        string state,
        string reason,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        RequirePlanningMode(scope.Tenant);
        var normalized = NormalizeSet(state, Set("active", "paused", "cancelled"), "schedule.stateInvalid");
        var normalizedReason = RequiredText(reason, "schedule.reasonInvalid", 5, 500);
        var schedule = await database.OperationalSchedules.SingleOrDefaultAsync(
            item => item.Id == id && item.TenantId == scope.TenantId,
            cancellationToken)
            ?? throw Problem(404, "schedule.notFound", "Schedule niet gevonden", "De schedule bestaat niet in de actieve tenant.");
        await RequireScheduleTargetScopeAsync(scope, schedule, "execute", cancellationToken);
        if (schedule.Status is "completed" or "cancelled")
        {
            throw Problem(409, "schedule.terminal", "Schedule is terminal", "Een terminal schedule kan niet worden hervat of gewijzigd.");
        }

        var now = clock.UtcNow;
        schedule.Status = normalized;
        schedule.Enabled = normalized == "active";
        schedule.NextRunAt = normalized switch
        {
            "active" when schedule.NextRunAt is null => now,
            "cancelled" => null,
            _ => schedule.NextRunAt
        };
        schedule.RowVersion++;
        schedule.UpdatedAt = now;
        if (normalized == "cancelled")
        {
            var pending = await database.ScheduleOccurrences
                .Where(item => item.TenantId == scope.TenantId
                    && item.ScheduleId == schedule.Id
                    && (item.Status == "queued"
                        || item.Status == "revalidating"
                        || item.Status == "waitingWindow"
                        || item.Status == "waitingApproval"))
                .ToListAsync(cancellationToken);
            foreach (var occurrence in pending)
            {
                occurrence.Status = "cancelled";
                occurrence.SafeMessage = "De schedule is door een operator geannuleerd.";
                occurrence.CompletedAt = now;
            }
        }
        AddAudit(scope, $"Schedule{char.ToUpperInvariant(normalized[0])}{normalized[1..]}", "schedule", schedule.Id, correlationId,
            $"Schedule is naar {normalized} gezet.", new { schedule.Id, state = normalized, reason = normalizedReason });
        await database.SaveChangesAsync(cancellationToken);
        return MapSchedule(schedule);
    }

    public async Task<ScheduleDto> TriggerScheduleNowAsync(
        Guid id,
        string reason,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        RequirePlanningMode(scope.Tenant);
        var normalizedReason = RequiredText(reason, "schedule.reasonInvalid", 5, 500);
        var schedule = await database.OperationalSchedules.SingleOrDefaultAsync(
            item => item.Id == id && item.TenantId == scope.TenantId && item.Status == "active",
            cancellationToken)
            ?? throw Problem(404, "schedule.notFound", "Actieve schedule niet gevonden", "De schedule bestaat niet actief in de huidige tenant.");
        await RequireScheduleTargetScopeAsync(scope, schedule, "execute", cancellationToken);
        schedule.NextRunAt = clock.UtcNow;
        schedule.RowVersion++;
        schedule.UpdatedAt = clock.UtcNow;
        AddAudit(scope, "ScheduleTriggered", "schedule", schedule.Id, correlationId,
            "Een operator heeft een onmiddellijke occurrence aangevraagd.",
            new { schedule.Id, reason = normalizedReason });
        await database.SaveChangesAsync(cancellationToken);
        return MapSchedule(schedule);
    }

    public async Task<ApprovalRequestDto> DecideApprovalAsync(
        Guid id,
        ApprovalDecisionDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        var decision = NormalizeSet(request.Decision, Set("approved", "rejected"), "approval.decisionInvalid");
        var reason = RequiredText(request.Reason, "approval.reasonInvalid", 5, 500);
        var approval = await database.ApprovalRequests.SingleOrDefaultAsync(
            item => item.Id == id && item.TenantId == scope.TenantId,
            cancellationToken)
            ?? throw Problem(404, "approval.notFound", "Goedkeuring niet gevonden", "De approval bestaat niet in de actieve tenant.");
        if (approval.Status != "pending")
        {
            throw Problem(409, "approval.notPending", "Goedkeuring is niet pending", "Alleen een pending approval kan worden beoordeeld.");
        }
        var schedule = await database.OperationalSchedules.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == approval.TargetId && item.TenantId == scope.TenantId,
            cancellationToken);
        if (schedule is not null)
        {
            await RequireScheduleTargetScopeAsync(scope, schedule, "execute", cancellationToken);
        }
        var policy = OperationsPlatformPolicy.EvaluateApprovalDecision(
            approval.RequesterId,
            scope.Actor.PlatformUserId,
            approval.Status,
            approval.ExpiresAt,
            approval.IntentHash,
            schedule?.IntentHash ?? string.Empty,
            clock.UtcNow);
        if (!policy.Allowed && policy.Code == "approval.expired")
        {
            approval.Status = "expired";
            approval.DecidedAt = clock.UtcNow;
            await database.SaveChangesAsync(cancellationToken);
            throw Problem(409, policy.Code, "Goedkeuring verlopen", "Vraag een nieuwe exact gebonden goedkeuring aan.");
        }
        if (!policy.Allowed && policy.Code == "approval.separationRequired")
        {
            throw Problem(403, policy.Code, "Onafhankelijke goedkeurder vereist", "De requester mag de eigen schedule-intentie niet goedkeuren.");
        }
        if (!policy.Allowed && policy.Code == "approval.intentChanged")
        {
            approval.Status = "invalidated";
            approval.DecidedAt = clock.UtcNow;
            await database.SaveChangesAsync(cancellationToken);
            throw Problem(409, policy.Code, "Approval ongeldig geworden", "De gebonden schedule-intentie is gewijzigd of bestaat niet meer.");
        }

        approval.Status = decision;
        approval.ApproverId = scope.Actor.PlatformUserId;
        approval.DecisionReason = reason;
        approval.DecidedAt = clock.UtcNow;
        Guid? wokenOccurrenceId = null;
        if (decision == "approved" && schedule is not null)
        {
            var waitingOccurrences = await database.ScheduleOccurrences
                .Where(item => item.TenantId == scope.TenantId
                    && item.ScheduleId == schedule.Id
                    && item.Status == "waitingApproval")
                .ToListAsync(cancellationToken);
            var waitingOccurrence = waitingOccurrences
                .OrderBy(item => item.PlannedFor)
                .FirstOrDefault();
            if (waitingOccurrence is not null)
            {
                waitingOccurrence.Status = "queued";
                waitingOccurrence.FailureCode = null;
                waitingOccurrence.SafeMessage =
                    "Een geldige exact gebonden approval heeft de occurrence gewekt voor verse revalidatie.";
                wokenOccurrenceId = waitingOccurrence.Id;
            }
        }
        AddAudit(scope, decision == "approved" ? "ApprovalGranted" : "ApprovalRejected",
            "approval", approval.Id, correlationId,
            $"De exact gebonden schedule-intentie is {decision}.",
            new
            {
                approval.Id,
                approval.TargetId,
                approval.TargetCode,
                approval.TargetVersion,
                approval.IntentHash,
                approval.ExpiresAt,
                decision,
                wokenOccurrenceId,
                requesterIsApprover = false,
                reason
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapApproval(approval);
    }

    public async Task<OperationalTaskDto> PatchTaskAsync(
        Guid id,
        OperationalTaskPatchDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        var status = NormalizeSet(request.Status, TaskStatuses, "task.statusInvalid");
        var task = await database.OperationalTasks.SingleOrDefaultAsync(
            item => item.Id == id && item.TenantId == scope.TenantId,
            cancellationToken)
            ?? throw Problem(404, "task.notFound", "Taak niet gevonden", "De taak bestaat niet in de actieve tenant.");
        if (task.Status is "completed" or "dismissed")
        {
            throw Problem(409, "task.terminal", "Taak is terminal", "Een afgeronde of dismissed taak wordt niet achteraf gemuteerd.");
        }

        task.Status = status;
        task.UpdatedAt = clock.UtcNow;
        task.CompletedAt = status is "completed" or "dismissed" ? clock.UtcNow : null;
        AddAudit(scope, "OperationalTaskTransitioned", "task", task.Id, correlationId,
            $"Operationele taak is naar {status} gezet.",
            new { task.Id, task.SourceType, task.SourceId, status });
        await database.SaveChangesAsync(cancellationToken);
        return MapTask(task);
    }

    public async Task<OperationalNotificationDto> CreateNotificationAsync(
        NotificationCreateDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        RequirePlanningMode(scope.Tenant);
        var templateCode = request.TemplateCode?.Trim() ?? string.Empty;
        if (!NotificationTemplates.TryGetValue(templateCode, out var template))
        {
            throw Problem(400, "notification.templateInvalid", "Notificatietemplate ongeldig", "Gebruik een versioned template uit de server-side allowlist.");
        }
        var severity = NormalizeSet(request.Severity, NotificationSeverities, "notification.severityInvalid");
        ValidateSafeNotificationValues(request.Values);
        var sourceType = RequiredText(request.SourceType, "notification.sourceInvalid", 2, 64);
        var messageValue = request.Values.TryGetValue("message", out var message)
            ? RequiredText(message, "notification.messageInvalid", 2, 500)
            : "Operationele statuswijziging.";
        var now = clock.UtcNow;
        var notification = AddNotification(
            scope.TenantId,
            scope.Actor.PlatformUserId,
            templateCode,
            sourceType,
            request.SourceId,
            $"manual:{request.SourceId:D}:{Hash(messageValue)}",
            severity,
            template.Title,
            template.Message.Replace("{message}", messageValue, StringComparison.Ordinal),
            now);
        AddAudit(scope, "OperationalNotificationCreated", "notification", notification.Id, correlationId,
            $"{McopConstants.NotificationActionCode} heeft een allowlisted in-appnotificatie gemaakt.",
            new
            {
                notification.Id,
                notification.TemplateCode,
                notification.TemplateVersion,
                notification.SourceType,
                notification.SourceId,
                notification.Severity,
                containsSecretMaterial = false
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapNotification(notification);
    }

    public async Task<OperationalNotificationDto> PatchNotificationAsync(
        Guid id,
        NotificationPatchDto request,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        var status = NormalizeSet(request.Status, NotificationStatuses, "notification.statusInvalid");
        var notification = await database.OperationalNotifications.SingleOrDefaultAsync(
            item => item.Id == id && item.TenantId == scope.TenantId
                && (item.RecipientId == null || item.RecipientId == scope.Actor.PlatformUserId),
            cancellationToken)
            ?? throw Problem(404, "notification.notFound", "Notificatie niet gevonden", "De notificatie bestaat niet voor de actieve actor en tenant.");
        notification.Status = status;
        notification.ReadAt = status == "read" ? clock.UtcNow : notification.ReadAt;
        await database.SaveChangesAsync(cancellationToken);
        return MapNotification(notification);
    }

    public async Task<SavedViewDto> CreateSavedViewAsync(
        SavedViewCreateDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        var domain = NormalizeSet(request.DomainCode, SavedViewDomains, "savedView.domainInvalid");
        var name = RequiredText(request.Name, "savedView.nameInvalid", 2, 80);
        if (request.Filters.Keys.Any(key => !SavedViewFilterKeys.Contains(key))
            || request.Columns.Any(column => !SavedViewColumns.Contains(column))
            || request.Sort.Any(sort => !SavedViewSorts.Contains(sort))
            || request.Columns.Count > 12
            || request.Sort.Count > 3)
        {
            throw Problem(400, "savedView.definitionInvalid", "Saved view ongeldig", "Filters, kolommen of sortering vallen buiten de server-side allowlist.");
        }
        ValidateSafePayload(request.Filters);
        var now = clock.UtcNow;
        var view = new SavedView
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            OwnerId = scope.Actor.PlatformUserId,
            DomainCode = domain,
            Name = name,
            FilterDefinitionJson = CanonicalJson(request.Filters),
            ColumnDefinitionJson = Serialize(request.Columns.Distinct(StringComparer.Ordinal).ToArray()),
            SortDefinitionJson = Serialize(request.Sort.Distinct(StringComparer.Ordinal).ToArray()),
            IsShared = request.IsShared,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        database.SavedViews.Add(view);
        AddAudit(scope, "SavedViewCreated", "savedView", view.Id, correlationId,
            "Een allowlisted operationele saved view is vastgelegd.",
            new { view.Id, view.DomainCode, view.Name, view.IsShared });
        await database.SaveChangesAsync(cancellationToken);
        return MapSavedView(view);
    }

    public async Task DeleteSavedViewAsync(
        Guid id,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        var view = await database.SavedViews.SingleOrDefaultAsync(
            item => item.Id == id
                && item.TenantId == scope.TenantId
                && item.OwnerId == scope.Actor.PlatformUserId,
            cancellationToken)
            ?? throw Problem(404, "savedView.notFound", "Saved view niet gevonden", "Alleen de eigenaar kan deze tenantgebonden saved view verwijderen.");
        database.SavedViews.Remove(view);
        AddAudit(scope, "SavedViewRemoved", "savedView", view.Id, correlationId,
            "Een operationele saved view is verwijderd.", new { view.Id, view.DomainCode, view.Name });
        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<LifecyclePolicyDto> CreateLifecyclePolicyAsync(
        LifecyclePolicyCreateDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        RequirePlanningMode(scope.Tenant);
        var name = RequiredText(request.Name, "lifecycle.nameInvalid", 2, 120);
        var lifecycleScope = NormalizeSet(request.Scope, Set("identity.users"), "lifecycle.scopeInvalid");
        TenantGrantAuthorization.RequireObject(scope.Session, "identity.user", "execute");
        if (request.InactiveDays is < 1 or > 3650 || request.RepeatEveryMinutes is < 1 or > 525600)
        {
            throw Problem(400, "lifecycle.intervalInvalid", "Lifecycle-interval ongeldig", "Gebruik 1-3650 dagen en een interval van 1-525600 minuten.");
        }
        var now = clock.UtcNow;
        var firstRunAt = request.FirstRunAt?.ToUniversalTime() ?? now;
        if (firstRunAt > now.AddYears(1))
        {
            throw Problem(400, "lifecycle.firstRunInvalid", "Eerste run ongeldig", "Plan de eerste lifecycle-run binnen één jaar.");
        }
        var policy = new LifecyclePolicy
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            CreatedBy = scope.Actor.PlatformUserId,
            Name = name,
            Scope = lifecycleScope,
            InactiveDays = request.InactiveDays,
            RepeatEveryMinutes = request.RepeatEveryMinutes,
            Enabled = true,
            NextRunAt = firstRunAt,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        database.LifecyclePolicies.Add(policy);
        AddAudit(scope, "LifecyclePolicyCreated", "lifecyclePolicy", policy.Id, correlationId,
            "Een niet-destructieve lifecycle-reviewpolicy is vastgelegd.",
            new
            {
                policy.Id,
                policy.Name,
                policy.Scope,
                policy.InactiveDays,
                policy.RepeatEveryMinutes,
                providerWrites = false
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapLifecyclePolicy(policy);
    }

    public async Task<LifecyclePolicyDto> SetLifecyclePolicyStateAsync(
        Guid id,
        LifecyclePolicyStateDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireScopeAsync("execute", cancellationToken);
        RequirePlanningMode(scope.Tenant);
        var reason = RequiredText(request.Reason, "lifecycle.reasonInvalid", 5, 500);
        var policy = await database.LifecyclePolicies.SingleOrDefaultAsync(
            item => item.Id == id && item.TenantId == scope.TenantId,
            cancellationToken)
            ?? throw Problem(404, "lifecycle.policyNotFound", "Lifecyclepolicy niet gevonden", "De policy bestaat niet in de actieve tenant.");
        TenantGrantAuthorization.RequireObject(scope.Session, "identity.user", "execute");
        policy.Enabled = request.Enabled;
        policy.NextRunAt = request.Enabled && policy.NextRunAt < clock.UtcNow
            ? clock.UtcNow
            : policy.NextRunAt;
        policy.RowVersion++;
        policy.UpdatedAt = clock.UtcNow;
        AddAudit(scope, request.Enabled ? "LifecyclePolicyEnabled" : "LifecyclePolicyPaused",
            "lifecyclePolicy", policy.Id, correlationId,
            request.Enabled ? "Lifecyclepolicy is geactiveerd." : "Lifecyclepolicy is gepauzeerd.",
            new { policy.Id, policy.Enabled, reason, providerWrites = false });
        await database.SaveChangesAsync(cancellationToken);
        return MapLifecyclePolicy(policy);
    }

    /// <summary>
    /// Voert één coördinatiecyclus uit en meldt of er daadwerkelijk iets is
    /// gepersisteerd, zodat de aanroepende lus bij stilte kan terugschakelen.
    /// </summary>
    public async Task<bool> ProcessDueWorkAsync(CancellationToken cancellationToken)
    {
        var mutationsBefore = database.PersistedMutationCount;
        await ExpireAllApprovalsAsync(cancellationToken);
        await ReconcileStaleScheduleOccurrencesAsync(cancellationToken);
        await RepairAcceptedOccurrenceEvidenceAsync(cancellationToken);
        await ProcessDueSchedulesAsync(cancellationToken);
        await ProcessDueLifecycleAsync(cancellationToken);
        return database.PersistedMutationCount != mutationsBefore;
    }

    private async Task ProcessDueSchedulesAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var processedOccurrenceIds = new HashSet<Guid>();
        var scheduleCandidates = await database.OperationalSchedules
            .Where(item => item.Enabled
                && item.Status == "active"
                && item.NextRunAt != null)
            .ToListAsync(cancellationToken);
        var schedules = scheduleCandidates
            .Where(item => item.NextRunAt <= now)
            .OrderBy(item => item.NextRunAt)
            .Take(10)
            .ToList();
        foreach (var schedule in schedules)
        {
            var plannedFor = schedule.NextRunAt!.Value;
            var occurrence = await database.ScheduleOccurrences.SingleOrDefaultAsync(
                item => item.TenantId == schedule.TenantId
                    && item.ScheduleId == schedule.Id
                    && item.PlannedFor == plannedFor,
                cancellationToken);
            if (occurrence is null)
            {
                occurrence = new ScheduleOccurrence
                {
                    Id = Guid.NewGuid(),
                    TenantId = schedule.TenantId,
                    ScheduleId = schedule.Id,
                    PlannedFor = plannedFor,
                    Status = "queued",
                    CorrelationId = $"schedule-{Guid.NewGuid():N}",
                    CreatedAt = now
                };
                database.ScheduleOccurrences.Add(occurrence);
                schedule.LastRunAt = plannedFor;
                if (schedule.TimingKind == "interval" && schedule.RepeatEveryMinutes is not null)
                {
                    schedule.NextRunAt = NextInterval(plannedFor, schedule.RepeatEveryMinutes.Value, now);
                }
                else
                {
                    schedule.NextRunAt = null;
                    schedule.Enabled = false;
                    schedule.Status = "completed";
                }
                schedule.RowVersion++;
                schedule.UpdatedAt = now;
                await database.SaveChangesAsync(cancellationToken);
            }
            processedOccurrenceIds.Add(occurrence.Id);
            await ExecuteOccurrenceAsync(schedule, occurrence, cancellationToken);
        }

        var recoverableCandidates = await database.ScheduleOccurrences
            .Where(item => item.Status == "queued"
                || item.Status == "revalidating"
                || item.Status == "waitingWindow"
                || item.Status == "waitingApproval")
            .Take(100)
            .ToListAsync(cancellationToken);
        var recoverable = recoverableCandidates
            .OrderBy(item => item.CreatedAt)
            .ToList();
        var recovered = 0;
        foreach (var occurrence in recoverable)
        {
            if (recovered >= 10 || processedOccurrenceIds.Contains(occurrence.Id))
            {
                continue;
            }
            var schedule = await database.OperationalSchedules.SingleOrDefaultAsync(
                item => item.Id == occurrence.ScheduleId && item.TenantId == occurrence.TenantId,
                cancellationToken);
            if (schedule is not null
                && await ShouldWakeOccurrenceAsync(schedule, occurrence, now, cancellationToken))
            {
                recovered++;
                await ExecuteOccurrenceAsync(schedule, occurrence, cancellationToken);
            }
        }
    }

    private async Task<bool> ShouldWakeOccurrenceAsync(
        OperationalSchedule schedule,
        ScheduleOccurrence occurrence,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (occurrence.Status is "queued" or "revalidating")
        {
            return true;
        }
        if (occurrence.Status == "waitingWindow")
        {
            if (schedule.MaintenanceWindowId is not { } windowId)
            {
                return true;
            }
            var window = await database.MaintenanceWindows.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == windowId && item.TenantId == schedule.TenantId,
                cancellationToken);
            return window is null || window.Status != "active" || now >= window.StartsAt;
        }
        if (occurrence.Status != "waitingApproval")
        {
            return false;
        }

        var approvals = await database.ApprovalRequests.AsNoTracking()
            .Where(item => item.TenantId == schedule.TenantId
                && item.TargetKind == "schedule"
                && item.TargetId == schedule.Id
                && item.IntentHash == schedule.IntentHash
                && item.Status == "approved")
            .Take(10)
            .ToListAsync(cancellationToken);
        return approvals.Any(item => item.ExpiresAt > now
            && item.ApproverId is { } approverId
            && approverId != item.RequesterId);
    }

    private async Task ReconcileStaleScheduleOccurrencesAsync(
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var candidates = await database.ScheduleOccurrences
            .Where(item => item.Status == "executing")
            .Take(100)
            .ToListAsync(cancellationToken);
        var stale = candidates
            .Where(item => (item.StartedAt ?? item.CreatedAt) <= now - StaleOccurrenceClaimAge)
            .OrderBy(item => item.StartedAt ?? item.CreatedAt)
            .Take(20)
            .ToList();
        foreach (var occurrence in stale)
        {
            var schedule = await database.OperationalSchedules.SingleOrDefaultAsync(
                item => item.Id == occurrence.ScheduleId
                    && item.TenantId == occurrence.TenantId,
                cancellationToken);
            if (schedule is null)
            {
                occurrence.Status = "blocked";
                occurrence.FailureCode = "schedule.definitionUnavailable";
                occurrence.SafeMessage =
                    "De scheduledefinitie ontbreekt; de occurrence vereist handmatige interventie.";
                occurrence.CompletedAt = now;
                await database.SaveChangesAsync(cancellationToken);
                continue;
            }

            if (schedule.ScheduleType == "action")
            {
                var run = await database.ActionRuns.AsNoTracking().SingleOrDefaultAsync(
                    item => item.TenantId == occurrence.TenantId
                        && item.IdempotencyKey == ActionOccurrenceIdempotencyKey(schedule, occurrence),
                    cancellationToken);
                if (run is not null)
                {
                    var preview = await database.ActionPreviews.AsNoTracking().SingleOrDefaultAsync(
                        item => item.Id == run.PreviewId
                            && item.TenantId == occurrence.TenantId,
                        cancellationToken);
                    if (run.ActorId != schedule.CreatedBy
                        || run.TargetId != schedule.TargetId
                        || run.ActionCode != schedule.TargetCode
                        || run.ActionVersion != schedule.TargetVersion
                        || preview is null
                        || preview.ActorId != schedule.CreatedBy
                        || preview.TargetId != schedule.TargetId
                        || preview.ActionCode != schedule.TargetCode
                        || preview.ActionVersion != schedule.TargetVersion
                        || !JsonSemanticallyEquals(preview.ParametersJson, schedule.InputJson))
                    {
                        await BlockOccurrenceAsync(
                            schedule,
                            occurrence,
                            "schedule.executionAmbiguous",
                            "De downstream actionrun hoort niet aantoonbaar bij de geplande intent; handmatige interventie is vereist.",
                            cancellationToken);
                        continue;
                    }
                    occurrence.ActionRunId = run.Id;
                    await CompleteAcceptedOccurrenceAsync(
                        schedule,
                        occurrence,
                        cancellationToken,
                        reconciled: true);
                    continue;
                }
            }
            else
            {
                var run = await database.WorkflowRuns.AsNoTracking().SingleOrDefaultAsync(
                    item => item.TenantId == occurrence.TenantId
                        && item.IdempotencyKey == WorkflowOccurrenceIdempotencyKey(schedule, occurrence),
                    cancellationToken);
                if (run is not null)
                {
                    var definition = await database.WorkflowDefinitions.AsNoTracking()
                        .SingleOrDefaultAsync(item => item.Id == run.WorkflowDefinitionId, cancellationToken);
                    if (run.ActorId != schedule.CreatedBy
                        || definition is null
                        || definition.Code != schedule.TargetCode
                        || definition.Version != schedule.TargetVersion
                        || !JsonSemanticallyEquals(run.InputJson, schedule.InputJson))
                    {
                        await BlockOccurrenceAsync(
                            schedule,
                            occurrence,
                            "schedule.executionAmbiguous",
                            "De downstream workflowrun hoort niet aantoonbaar bij de geplande intent; handmatige interventie is vereist.",
                            cancellationToken);
                        continue;
                    }
                    occurrence.WorkflowRunId = run.Id;
                    await CompleteAcceptedOccurrenceAsync(
                        schedule,
                        occurrence,
                        cancellationToken,
                        reconciled: true);
                    continue;
                }
            }

            if (occurrence.Attempt < MaximumOccurrenceExecutionAttempts)
            {
                occurrence.Status = "revalidating";
                occurrence.StartedAt = null;
                occurrence.FailureCode = "schedule.preDispatchRecovered";
                occurrence.SafeMessage =
                    "Er bestaat geen downstream run voor de deterministische sleutel; de aantoonbaar pre-dispatch occurrence wordt opnieuw gevalideerd.";
                await database.SaveChangesAsync(cancellationToken);
                continue;
            }

            await BlockOccurrenceAsync(
                schedule,
                occurrence,
                "schedule.executionAmbiguous",
                "Na meerdere executionclaims ontbreekt eenduidig downstream bewijs; automatische uitvoering blijft geblokkeerd.",
                cancellationToken);
        }
    }

    private async Task RepairAcceptedOccurrenceEvidenceAsync(
        CancellationToken cancellationToken)
    {
        var candidates = await database.ScheduleOccurrences
            .Where(item => item.Status == "succeeded"
                && (item.ActionRunId != null || item.WorkflowRunId != null))
            .Take(100)
            .ToListAsync(cancellationToken);
        foreach (var occurrence in candidates
                     .OrderByDescending(item => item.CompletedAt)
                     .Take(20))
        {
            var schedule = await database.OperationalSchedules.SingleOrDefaultAsync(
                item => item.Id == occurrence.ScheduleId
                    && item.TenantId == occurrence.TenantId,
                cancellationToken);
            if (schedule is not null)
            {
                await CompleteAcceptedOccurrenceAsync(
                    schedule,
                    occurrence,
                    cancellationToken,
                    reconciled: true);
            }
        }
    }

    private async Task CompleteAcceptedOccurrenceAsync(
        OperationalSchedule schedule,
        ScheduleOccurrence occurrence,
        CancellationToken cancellationToken,
        bool reconciled = false)
    {
        occurrence.Status = "succeeded";
        occurrence.FailureCode = null;
        occurrence.SafeMessage =
            "Verse revalidation is geslaagd en de bestaande engine heeft de run geaccepteerd.";
        occurrence.CompletedAt ??= clock.UtcNow;
        if (occurrence.ApprovalId is { } approvalId)
        {
            var approval = await database.ApprovalRequests.SingleOrDefaultAsync(
                item => item.Id == approvalId && item.TenantId == occurrence.TenantId,
                cancellationToken);
            if (approval?.Status == "approved")
            {
                approval.Status = "invalidated";
                approval.DecisionReason =
                    $"{approval.DecisionReason} Approval is eenmalig verbruikt door occurrence {occurrence.Id:D}.";
            }
        }

        var targetId = occurrence.Id.ToString("D");
        if (!await database.AuditEvents.AsNoTracking().AnyAsync(
                item => item.TenantId == occurrence.TenantId
                    && item.EventType == "ScheduleOccurrenceAccepted"
                    && item.TargetId == targetId,
                cancellationToken))
        {
            var creator = await database.PlatformUsers.AsNoTracking().SingleAsync(
                item => item.Id == schedule.CreatedBy,
                cancellationToken);
            var tenant = await database.Tenants.AsNoTracking().SingleAsync(
                item => item.Id == occurrence.TenantId,
                cancellationToken);
            var actor = new ActorContext(
                creator.Id,
                creator.DirectoryExternalId,
                creator.DisplayName,
                creator.Email,
                DeserializeStrings(creator.RolesJson));
            AddAudit(
                new RequestScope(actor, tenant, null),
                "ScheduleOccurrenceAccepted",
                "scheduleOccurrence",
                occurrence.Id,
                occurrence.CorrelationId,
                "Scheduled intent is na volledige revalidation door de bestaande engine geaccepteerd.",
                new
                {
                    occurrenceId = occurrence.Id,
                    scheduleId = schedule.Id,
                    schedule.TargetCode,
                    schedule.TargetVersion,
                    occurrence.ActionRunId,
                    occurrence.WorkflowRunId,
                    occurrence.ApprovalId,
                    freshPreview = true,
                    directProviderCall = false,
                    reconciled
                });
        }
        var notificationKey = $"schedule-success:{occurrence.Id:D}";
        if (!await database.OperationalNotifications.AsNoTracking().AnyAsync(
                item => item.TenantId == occurrence.TenantId
                    && item.DedupeKey == notificationKey,
                cancellationToken))
        {
            AddNotification(
                occurrence.TenantId,
                schedule.CreatedBy,
                "OPS_SCHEDULE_SUCCEEDED_V1",
                "scheduleOccurrence",
                occurrence.Id,
                notificationKey,
                "info",
                "Schedule uitgevoerd",
                "De geplande operationele uitvoering is veilig afgerond.",
                clock.UtcNow);
        }
        await database.SaveChangesAsync(cancellationToken);
    }

    private static string ActionOccurrenceIdempotencyKey(
        OperationalSchedule schedule,
        ScheduleOccurrence occurrence) =>
        $"schedule-{schedule.Id:N}-{occurrence.Id:N}";

    private static string WorkflowOccurrenceIdempotencyKey(
        OperationalSchedule schedule,
        ScheduleOccurrence occurrence) =>
        schedule.ScheduleType == "healthScan"
            || schedule.TargetCode == McopConstants.HealthWorkflowCode
                ? $"schedule-health-{schedule.Id:N}-{occurrence.Id:N}"
                : $"schedule-workflow-{schedule.Id:N}-{occurrence.Id:N}";

    private async Task ClaimOccurrenceForExecutionAsync(
        ScheduleOccurrence occurrence,
        CancellationToken cancellationToken)
    {
        if (occurrence.Attempt >= MaximumOccurrenceExecutionAttempts)
        {
            throw Problem(
                409,
                "schedule.executionAttemptsExhausted",
                "Executionclaim geblokkeerd",
                "De occurrence heeft het maximale aantal deterministische executionclaims bereikt.");
        }
        occurrence.Status = "executing";
        occurrence.Attempt++;
        occurrence.StartedAt = clock.UtcNow;
        occurrence.FailureCode = null;
        occurrence.SafeMessage =
            "De bestaande execution engine wordt met een deterministische idempotencysleutel aangeroepen.";
        await database.SaveChangesAsync(cancellationToken);
    }

    private async Task<BackgroundExecutionScope> AuthorizeBackgroundActorAsync(
        Guid tenantId,
        Guid creatorId,
        CancellationToken cancellationToken)
    {
        var creator = await database.PlatformUsers.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == creatorId,
            cancellationToken)
            ?? throw Problem(
                403,
                "schedule.actorUnavailable",
                "Scheduleactor niet beschikbaar",
                "De oorspronkelijke actor bestaat niet meer; handmatige herconfiguratie is vereist.");
        var roles = DeserializeStrings(creator.RolesJson);
        if (!roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal)
            && !roles.Contains(McopConstants.PlatformAdministratorRole, StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "authorization.roleMissing",
                "Onvoldoende actuele platformrol",
                "De oorspronkelijke actor heeft niet langer de vereiste actuele platformrol.");
        }

        var securityNow = DateTimeOffset.UtcNow;
        var sessionCandidates = await database.PlatformSessions.AsNoTracking()
            .Where(item => item.ActorId == creatorId
                && item.TenantId == tenantId
                && item.RevokedAt == null)
            .Take(20)
            .ToListAsync(cancellationToken);
        var activeSession = sessionCandidates
            .Where(item => item.IdleExpiresAt > securityNow
                && item.AbsoluteExpiresAt > securityNow)
            .OrderByDescending(item => item.LastSeenAt)
            .FirstOrDefault()
            ?? throw Problem(
                403,
                "session.notFound",
                "Actieve schedulecontext ontbreekt",
                "De oorspronkelijke actor heeft geen geldige actieve sessie voor deze tenant.");
        if (string.Equals(activeSession.AuthenticationMethod, "demo", StringComparison.OrdinalIgnoreCase))
        {
            throw Problem(
                403,
                "demo.readOnly",
                "Demo is alleen-lezen",
                "Een demo-identiteit mag geen duurzame operationele uitvoering starten.");
        }

        var actor = new ActorContext(
            creator.Id,
            creator.DirectoryExternalId,
            creator.DisplayName,
            creator.Email,
            roles,
            activeSession.Id,
            activeSession.AuthenticationMethod);
        using (actorScope.Push(actor))
        {
            var session = await coreStore.GetSessionAsync(creator.Id, cancellationToken);
            if (session.Tenant.Id != tenantId)
            {
                throw Problem(
                    403,
                    "tenancy.activeContextDenied",
                    "Actieve tenantcontext geweigerd",
                    "De actuele sessie is niet aan de scheduletenant gebonden.");
            }
            TenantGrantAuthorization.Require(session, "configuration", "execute");
            return new BackgroundExecutionScope(actor, session);
        }
    }

    private async Task ExecuteOccurrenceAsync(
        OperationalSchedule schedule,
        ScheduleOccurrence occurrence,
        CancellationToken cancellationToken)
    {
        if (occurrence.Status is "succeeded" or "blocked" or "failed" or "cancelled"
            || occurrence.Status == "executing")
        {
            return;
        }
        var now = clock.UtcNow;
        if (!schedule.Enabled && schedule.Status != "completed")
        {
            occurrence.Status = "cancelled";
            occurrence.SafeMessage = "Schedule is niet langer actief.";
            occurrence.CompletedAt = now;
            await database.SaveChangesAsync(cancellationToken);
            return;
        }
        if (occurrence.Status != "revalidating")
        {
            occurrence.Status = "revalidating";
            occurrence.FailureCode = null;
            occurrence.SafeMessage =
                "Actuele tenantgrant, rol, capability, mode, approval, window, provider en preview worden opnieuw gecontroleerd.";
            await database.SaveChangesAsync(cancellationToken);
        }

        var tenant = await database.Tenants.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == schedule.TenantId,
            cancellationToken);
        if (tenant is null)
        {
            await BlockOccurrenceAsync(
                schedule,
                occurrence,
                "tenancy.activeContextDenied",
                "De scheduletenant bestaat niet meer; uitvoering blijft fail-closed.",
                cancellationToken);
            return;
        }

        if (schedule.MaintenanceWindowId is not null)
        {
            var window = await database.MaintenanceWindows.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == schedule.MaintenanceWindowId
                    && item.TenantId == schedule.TenantId,
                cancellationToken);
            if (window is null || window.Status != "active")
            {
                await BlockOccurrenceAsync(
                    schedule,
                    occurrence,
                    "schedule.windowUnavailable",
                    "Het gebonden maintenance window bestaat niet actief; uitvoering blijft fail-closed.",
                    cancellationToken);
                return;
            }
            if (now < window.StartsAt)
            {
                occurrence.Status = "waitingWindow";
                occurrence.FailureCode = "schedule.windowNotOpen";
                occurrence.SafeMessage = "De occurrence wacht op het maintenance window.";
                await database.SaveChangesAsync(cancellationToken);
                return;
            }
            if (now >= window.EndsAt)
            {
                await BlockOccurrenceAsync(schedule, occurrence, "schedule.windowExpired",
                    "Het maintenance window is gesloten; uitvoering blijft fail-closed.", cancellationToken);
                return;
            }
        }

        ApprovalRequest? approval = null;
        if (schedule.RequiresApproval)
        {
            var changedApprovals = await database.ApprovalRequests
                .Where(item => item.TenantId == schedule.TenantId
                    && item.TargetKind == "schedule"
                    && item.TargetId == schedule.Id
                    && item.Status == "approved"
                    && item.IntentHash != schedule.IntentHash)
                .ToListAsync(cancellationToken);
            foreach (var changed in changedApprovals)
            {
                changed.Status = "invalidated";
                changed.DecidedAt ??= now;
                changed.DecisionReason = $"{changed.DecisionReason} De gebonden schedule-intentie is nadien gewijzigd.";
            }
            var approvals = await database.ApprovalRequests
                .Where(item => item.TenantId == schedule.TenantId
                    && item.TargetKind == "schedule"
                    && item.TargetId == schedule.Id
                    && item.IntentHash == schedule.IntentHash
                    && item.Status == "approved")
                .ToListAsync(cancellationToken);
            approval = approvals.OrderByDescending(item => item.DecidedAt).FirstOrDefault();
            if (approval is null || approval.ExpiresAt <= now || approval.ApproverId == approval.RequesterId)
            {
                if (approval is not null && approval.ExpiresAt <= now)
                {
                    approval.Status = "expired";
                }
                occurrence.Status = "waitingApproval";
                occurrence.FailureCode = "schedule.approvalRequired";
                occurrence.SafeMessage = "De occurrence wacht op een geldige onafhankelijke exact gebonden approval.";
                EnsureApprovalAndTaskForOccurrence(schedule, tenant, now);
                await database.SaveChangesAsync(cancellationToken);
                return;
            }
            occurrence.ApprovalId = approval.Id;
        }

        BackgroundExecutionScope authorization;
        try
        {
            authorization = await AuthorizeBackgroundActorAsync(
                schedule.TenantId,
                schedule.CreatedBy,
                cancellationToken);
            await RequireScheduleTargetScopeAsync(
                new RequestScope(authorization.Actor, authorization.Session),
                schedule,
                "execute",
                cancellationToken);
        }
        catch (McopProblemException exception)
        {
            await BlockOccurrenceAsync(
                schedule,
                occurrence,
                exception.Code,
                exception.Detail,
                cancellationToken);
            return;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await BlockOccurrenceAsync(
                schedule,
                occurrence,
                "schedule.authorizationUnavailable",
                "De actuele actorautorisatie kon niet veilig worden vastgesteld; uitvoering blijft geblokkeerd.",
                cancellationToken);
            return;
        }
        tenant = authorization.Session.Tenant;

        var isHealthScan = schedule.ScheduleType == "healthScan"
            || schedule.TargetCode == McopConstants.HealthWorkflowCode;
        if (!isHealthScan && tenant.Mode != "change")
        {
            await BlockOccurrenceAsync(schedule, occurrence, "mode.changeRequired",
                "De actuele tenantmodus is niet change; approval verleent geen uitvoeringsrecht.", cancellationToken);
            return;
        }
        var isMockProfile = string.Equals(
            configuration["MCOP_PROFILE"],
            "mock",
            StringComparison.OrdinalIgnoreCase);
        if (!OperationsPlatformPolicy.MayExecuteScheduledTarget(
                isHealthScan,
                tenant.Mode,
                isMockProfile))
        {
            await BlockOccurrenceAsync(schedule, occurrence, "schedule.liveAutomationUnavailable",
                "Live unattended Microsoft-writes zijn niet geactiveerd; er is geen fallbackidentity.", cancellationToken);
            return;
        }

        var actor = authorization.Actor;
        try
        {
            using (actorScope.Push(actor))
            {
                if (schedule.ScheduleType == "action")
                {
                    var input = DeserializeElements(schedule.InputJson);
                    var preview = await actionDispatch.PreviewAsync(
                        new ActionPreviewRequest(
                            schedule.TargetCode,
                            schedule.TargetVersion,
                            [schedule.TargetId!.Value],
                            input),
                        occurrence.CorrelationId,
                        cancellationToken);
                    if (preview.Status != "ready")
                    {
                        throw Problem(409, "schedule.previewBlocked", "Verse preview geblokkeerd", "De actionpreview is door actuele guardrails geblokkeerd.");
                    }
                    var confirmation = new Dictionary<string, JsonElement>
                    {
                        ["confirmed"] = Element(true)
                    };
                    if (preview.Confirmation.TryGetValue("confirmationText", out var confirmationText)
                        && confirmationText is not null)
                    {
                        confirmation["confirmationText"] = Element(confirmationText.ToString()!);
                    }
                    await ClaimOccurrenceForExecutionAsync(occurrence, cancellationToken);
                    var run = await actionDispatch.ExecuteAsync(
                        new ActionRunCreate(preview.Id, preview.Fingerprint, confirmation),
                        ActionOccurrenceIdempotencyKey(schedule, occurrence),
                        cancellationToken);
                    occurrence.ActionRunId = run.Id;
                }
                else if (isHealthScan)
                {
                    var input = DeserializeElements(schedule.InputJson);
                    var scopes = input.TryGetValue("scope", out var scopeValue)
                        && scopeValue.ValueKind == JsonValueKind.Array
                            ? scopeValue.EnumerateArray()
                                .Where(item => item.ValueKind == JsonValueKind.String)
                                .Select(item => item.GetString()!)
                                .ToArray()
                            : ["identity", "groups", "licensing", "exchange", "azure", "platform"];
                    var forceRefresh = input.TryGetValue("forceRefresh", out var forceValue)
                        && forceValue.ValueKind == JsonValueKind.True;
                    await ClaimOccurrenceForExecutionAsync(occurrence, cancellationToken);
                    var run = await governanceService.StartHealthScanAsync(
                        new HealthScanRequestDto(scopes, forceRefresh),
                        WorkflowOccurrenceIdempotencyKey(schedule, occurrence),
                        occurrence.CorrelationId,
                        cancellationToken);
                    occurrence.WorkflowRunId = run.Id;
                }
                else
                {
                    var input = DeserializeElements(schedule.InputJson);
                    var preview = await workflowService.PreviewAsync(
                        schedule.TargetCode,
                        new WorkflowPreviewRequestDto(schedule.TargetVersion, input),
                        occurrence.CorrelationId,
                        cancellationToken);
                    if (preview.Status != "ready")
                    {
                        throw Problem(409, "schedule.previewBlocked", "Verse workflowpreview geblokkeerd", "De workflowpreview is door actuele guardrails geblokkeerd.");
                    }
                    var confirmation = new Dictionary<string, JsonElement>
                    {
                        ["confirmed"] = Element(true),
                        ["confirmationText"] = Element(WorkflowConfirmationText(schedule.TargetCode, input))
                    };
                    await ClaimOccurrenceForExecutionAsync(occurrence, cancellationToken);
                    var run = await workflowService.StartAsync(
                        new WorkflowRunCreateDto(
                            schedule.TargetCode,
                            schedule.TargetVersion,
                            input,
                            preview.Id,
                            preview.Fingerprint,
                            confirmation),
                        WorkflowOccurrenceIdempotencyKey(schedule, occurrence),
                        cancellationToken);
                    occurrence.WorkflowRunId = run.Id;
                }
            }
            await CompleteAcceptedOccurrenceAsync(schedule, occurrence, cancellationToken);
        }
        catch (McopProblemException exception)
        {
            await BlockOccurrenceAsync(schedule, occurrence, exception.Code, exception.Detail, cancellationToken);
        }
        catch (Exception)
        {
            occurrence.Status = "failed";
            occurrence.FailureCode = "schedule.unexpectedFailure";
            occurrence.SafeMessage = "De occurrence mislukte veilig; er is geen automatische write-retry uitgevoerd.";
            occurrence.CompletedAt = clock.UtcNow;
            AddNotification(schedule.TenantId, schedule.CreatedBy, "OPS_SCHEDULE_BLOCKED_V1",
                "scheduleOccurrence", occurrence.Id, $"schedule-failed:{occurrence.Id:D}", "critical",
                "Schedule geblokkeerd", occurrence.SafeMessage, clock.UtcNow);
            await database.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ProcessDueLifecycleAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await ReconcileStaleLifecycleRunsAsync(now, cancellationToken);
        var policyCandidates = await database.LifecyclePolicies
            .Where(item => item.Enabled)
            .ToListAsync(cancellationToken);
        var policyIds = policyCandidates
            .Where(item => item.NextRunAt <= now)
            .OrderBy(item => item.NextRunAt)
            .Take(10)
            .Select(item => item.Id)
            .ToList();
        foreach (var policyId in policyIds)
        {
            await ProcessLifecyclePolicyAsync(policyId, now, cancellationToken);
        }
    }

    private async Task ProcessLifecyclePolicyAsync(
        Guid policyId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var policy = await database.LifecyclePolicies.SingleOrDefaultAsync(
            item => item.Id == policyId,
            cancellationToken);
        if (policy is null || !policy.Enabled || policy.NextRunAt > now)
        {
            return;
        }
        var run = new LifecycleRun
        {
            Id = Guid.NewGuid(),
            TenantId = policy.TenantId,
            LifecyclePolicyId = policy.Id,
            Status = "running",
            CountsJson = "{}",
            CorrelationId = $"lifecycle-{Guid.NewGuid():N}",
            CreatedAt = now,
            StartedAt = now
        };
        database.LifecycleRuns.Add(run);
        policy.LastRunAt = now;
        policy.NextRunAt = now.AddMinutes(policy.RepeatEveryMinutes);
        policy.RowVersion++;
        policy.UpdatedAt = now;
        await database.SaveChangesAsync(cancellationToken);
        try
        {
            var authorization = await AuthorizeBackgroundActorAsync(
                policy.TenantId,
                policy.CreatedBy,
                cancellationToken);
            TenantGrantAuthorization.RequireObject(
                authorization.Session,
                "identity.user",
                "execute");
            var threshold = now.AddDays(-policy.InactiveDays);
            var lifecycleCandidates = await database.ManagedObjects.AsNoTracking()
                .Where(item => item.TenantId == policy.TenantId
                    && item.ObjectType == "identity.user"
                    && !item.AccountEnabled
                    && item.DeletedAt == null)
                .ToListAsync(cancellationToken);
            var candidates = lifecycleCandidates
                .Where(item => item.CollectedAt <= threshold)
                .OrderBy(item => item.DisplayName, StringComparer.Ordinal)
                .Take(250)
                .ToList();
            var createdTasks = 0;
            foreach (var candidate in candidates)
            {
                var sourceKey = $"lifecycle:{policy.Id:D}:{candidate.Id:D}";
                if (await database.OperationalTasks.AnyAsync(
                        item => item.TenantId == policy.TenantId && item.SourceKey == sourceKey,
                        cancellationToken))
                {
                    continue;
                }
                var task = AddTask(
                    policy.TenantId,
                    null,
                    "lifecycle",
                    run.Id,
                    sourceKey,
                    $"Lifecycle-review: {candidate.DisplayName}",
                    "Controleer eigenaar, bewaarplicht, afhankelijkheden en protected-objectstatus. Er is niets automatisch verwijderd.",
                    "normal",
                    $"/people/users/{candidate.Id:D}",
                    now.AddDays(14),
                    now);
                AddNotification(policy.TenantId, policy.CreatedBy, "OPS_LIFECYCLE_REVIEW_V1",
                    "lifecycle", run.Id, $"lifecycle-notice:{policy.Id:D}:{candidate.Id:D}", "attention",
                    "Lifecycle-review vereist",
                    $"{candidate.DisplayName} vereist een niet-destructieve lifecycle-review.", now);
                _ = task;
                createdTasks++;
            }
            run.Status = "succeeded";
            run.CountsJson = Serialize(new
            {
                inspected = candidates.Count,
                tasksCreated = createdTasks,
                notificationsCreated = createdTasks,
                providerWrites = 0,
                destructiveActions = 0
            });
            run.CompletedAt = clock.UtcNow;
            AddAudit(
                new RequestScope(authorization.Actor, authorization.Session),
                "LifecycleRunCompleted",
                "lifecycleRun",
                run.Id,
                run.CorrelationId,
                "Lifecycle-run heeft uitsluitend reviewtaken en notificaties gemaakt.",
                new
                {
                    runId = run.Id,
                    policyId = policy.Id,
                    inspected = candidates.Count,
                    tasksCreated = createdTasks,
                    providerWrites = 0,
                    destructiveActions = 0
                });
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (McopProblemException exception)
        {
            await PersistLifecycleFailureAsync(run.Id, exception.Code, cancellationToken);
        }
        catch (Exception)
        {
            await PersistLifecycleFailureAsync(
                run.Id,
                "lifecycle.unexpectedFailure",
                cancellationToken);
        }
    }

    private async Task ReconcileStaleLifecycleRunsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var candidates = await database.LifecycleRuns
            .Where(item => item.Status == "running")
            .Take(100)
            .ToListAsync(cancellationToken);
        var stale = candidates
            .Where(item => (item.StartedAt ?? item.CreatedAt) <= now - StaleLifecycleRunAge)
            .OrderBy(item => item.StartedAt ?? item.CreatedAt)
            .Take(20)
            .ToList();
        foreach (var run in stale)
        {
            run.Status = "interrupted";
            run.CountsJson = Serialize(new
            {
                failureCode = "lifecycle.interrupted",
                providerWrites = 0,
                destructiveActions = 0
            });
            run.CompletedAt = now;
        }
        if (stale.Count > 0)
        {
            await database.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task PersistLifecycleFailureAsync(
        Guid runId,
        string failureCode,
        CancellationToken cancellationToken)
    {
        database.ChangeTracker.Clear();
        await using var freshScope = serviceScopeFactory.CreateAsyncScope();
        var freshDatabase = freshScope.ServiceProvider.GetRequiredService<McopDbContext>();
        var persisted = await freshDatabase.LifecycleRuns.SingleOrDefaultAsync(
            item => item.Id == runId,
            cancellationToken);
        if (persisted is null)
        {
            return;
        }
        persisted.Status = "failed";
        persisted.CountsJson = Serialize(new
        {
            failureCode,
            providerWrites = 0,
            destructiveActions = 0
        });
        persisted.CompletedAt = clock.UtcNow;
        await freshDatabase.SaveChangesAsync(cancellationToken);
    }

    private async Task BlockOccurrenceAsync(
        OperationalSchedule schedule,
        ScheduleOccurrence occurrence,
        string code,
        string safeMessage,
        CancellationToken cancellationToken)
    {
        occurrence.Status = "blocked";
        occurrence.FailureCode = code;
        occurrence.SafeMessage = SafeText(safeMessage, 500);
        occurrence.CompletedAt = clock.UtcNow;
        AddNotification(schedule.TenantId, schedule.CreatedBy, "OPS_SCHEDULE_BLOCKED_V1",
            "scheduleOccurrence", occurrence.Id, $"schedule-blocked:{occurrence.Id:D}", "warning",
            "Schedule geblokkeerd", occurrence.SafeMessage, clock.UtcNow);
        var task = AddTask(schedule.TenantId, schedule.CreatedBy, "scheduleOccurrence", occurrence.Id,
            $"schedule-blocked:{occurrence.Id:D}", $"Schedule geblokkeerd: {schedule.Name}",
            occurrence.SafeMessage, "high", "/operations", clock.UtcNow.AddDays(2), clock.UtcNow);
        _ = task;
        await database.SaveChangesAsync(cancellationToken);
    }

    private void AddApprovalAndTask(
        RequestScope scope,
        OperationalSchedule schedule,
        string reason,
        DateTimeOffset plannedFor,
        DateTimeOffset now)
    {
        var approval = NewApproval(scope.Tenant, schedule, reason, plannedFor, now);
        database.ApprovalRequests.Add(approval);
        AddTask(scope.TenantId, null, "approval", approval.Id, $"approval:{approval.Id:D}",
            $"Goedkeuring vereist: {schedule.Name}",
            "Beoordeel de exacte targetversie, inputhash, window en environment. Requester en approver moeten verschillen.",
            "high", "/operations", approval.ExpiresAt, now);
        AddNotification(scope.TenantId, null, "OPS_APPROVAL_REQUESTED_V1",
            "approval", approval.Id, $"approval-notice:{approval.Id:D}", "attention",
            "Goedkeuring vereist",
            "Een exacte schedule-intentie wacht op een onafhankelijke goedkeurder.", now);
    }

    private void EnsureApprovalAndTaskForOccurrence(
        OperationalSchedule schedule,
        Tenant tenant,
        DateTimeOffset now)
    {
        var hasPending = database.ApprovalRequests.Local.Any(item =>
            item.TenantId == schedule.TenantId
            && item.TargetId == schedule.Id
            && item.IntentHash == schedule.IntentHash
            && item.Status == "pending");
        if (!hasPending)
        {
            var pending = database.ApprovalRequests
                .Where(item => item.TenantId == schedule.TenantId
                    && item.TargetId == schedule.Id
                    && item.IntentHash == schedule.IntentHash
                    && item.Status == "pending")
                .ToList();
            hasPending = pending.Any(item => item.ExpiresAt > now);
        }
        if (hasPending)
        {
            return;
        }
        var approval = NewApproval(tenant, schedule, "Nieuwe approval vereist voor deze occurrence.", now, now);
        database.ApprovalRequests.Add(approval);
        AddTask(schedule.TenantId, null, "approval", approval.Id, $"approval:{approval.Id:D}",
            $"Goedkeuring vereist: {schedule.Name}",
            "Een eerdere approval is verlopen, gewijzigd of eenmalig verbruikt.",
            "high", "/operations", approval.ExpiresAt, now);
        AddNotification(schedule.TenantId, null, "OPS_APPROVAL_REQUESTED_V1",
            "approval", approval.Id, $"approval-notice:{approval.Id:D}", "attention",
            "Goedkeuring vereist",
            "Een exacte schedule-intentie wacht op een onafhankelijke goedkeurder.", now);
    }

    private static ApprovalRequest NewApproval(
        Tenant tenant,
        OperationalSchedule schedule,
        string reason,
        DateTimeOffset plannedFor,
        DateTimeOffset now)
    {
        var inputHash = Hash(schedule.InputJson);
        return new ApprovalRequest
        {
            Id = Guid.NewGuid(),
            TenantId = schedule.TenantId,
            RequesterId = schedule.CreatedBy,
            TargetKind = "schedule",
            TargetId = schedule.Id,
            TargetCode = schedule.TargetCode,
            TargetVersion = schedule.TargetVersion,
            Environment = tenant.Environment,
            CanonicalInputHash = inputHash,
            TargetSetHash = Hash(schedule.TargetId?.ToString("D") ?? "none"),
            IntentHash = schedule.IntentHash,
            Status = "pending",
            Reason = reason,
            CreatedAt = now,
            ExpiresAt = plannedFor.AddHours(24) > now.AddDays(7)
                ? now.AddDays(7)
                : plannedFor.AddHours(24)
        };
    }

    private OperationalTask AddTask(
        Guid tenantId,
        Guid? assigneeId,
        string sourceType,
        Guid sourceId,
        string sourceKey,
        string title,
        string description,
        string priority,
        string? actionUrl,
        DateTimeOffset? dueAt,
        DateTimeOffset now)
    {
        if (!Priorities.Contains(priority))
        {
            throw new InvalidOperationException("Task priority is not allowlisted.");
        }
        var task = new OperationalTask
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            AssigneeId = assigneeId,
            SourceType = sourceType,
            SourceId = sourceId,
            SourceKey = sourceKey,
            Title = SafeText(title, 200),
            Description = SafeText(description, 1000),
            Priority = priority,
            Status = "open",
            ActionUrl = actionUrl,
            DueAt = dueAt,
            CreatedAt = now,
            UpdatedAt = now
        };
        database.OperationalTasks.Add(task);
        return task;
    }

    private OperationalNotification AddNotification(
        Guid tenantId,
        Guid? recipientId,
        string templateCode,
        string sourceType,
        Guid sourceId,
        string dedupeKey,
        string severity,
        string title,
        string message,
        DateTimeOffset now)
    {
        if (!NotificationTemplates.ContainsKey(templateCode) || !NotificationSeverities.Contains(severity))
        {
            throw new InvalidOperationException("Notification template or severity is not allowlisted.");
        }
        var notification = new OperationalNotification
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            RecipientId = recipientId,
            TemplateCode = templateCode,
            TemplateVersion = 1,
            AudienceJson = Serialize(new { kind = recipientId is null ? "tenantOperators" : "actor", recipientId }),
            SourceType = sourceType,
            SourceId = sourceId,
            DedupeKey = dedupeKey,
            Severity = severity,
            Title = SafeText(title, 200),
            Message = SafeText(message, 1000),
            Status = "unread",
            CreatedAt = now
        };
        database.OperationalNotifications.Add(notification);
        return notification;
    }

    private async Task<(string Risk, string CanonicalType)> ValidateTargetAsync(
        RequestScope scope,
        string scheduleType,
        string targetCode,
        int targetVersion,
        Guid? targetId,
        CancellationToken cancellationToken)
    {
        if (scheduleType == "healthScan")
        {
            if (targetCode != McopConstants.HealthWorkflowCode
                || targetVersion != McopConstants.HealthWorkflowVersion
                || targetId is not null)
            {
                throw Problem(400, "schedule.healthTargetInvalid", "Healthschedule ongeldig", "Gebruik de actieve immutable healthworkflow zonder targetobject.");
            }
            return ("low", "healthScan");
        }
        if (scheduleType == "action")
        {
            if (targetId is null)
            {
                throw Problem(400, "schedule.targetRequired", "Actiontarget vereist", "Een scheduled action bevat exact één tenantgebonden target-ID.");
            }
            var target = await database.ManagedObjects.AsNoTracking()
                .SingleOrDefaultAsync(
                    item => item.Id == targetId.Value
                        && item.TenantId == scope.TenantId
                        && item.DeletedAt == null,
                    cancellationToken)
                ?? throw Problem(
                    404,
                    "schedule.targetNotFound",
                    "Actiontarget niet gevonden",
                    "Het scheduled actiontarget bestaat niet binnen de actieve tenant.");
            TenantGrantAuthorization.RequireObject(scope.Session, target.ObjectType, "execute");
            var definition = (await actionDispatch.ListAsync(cancellationToken))
                .SingleOrDefault(item => item.Code == targetCode && item.Version == targetVersion)
                ?? throw Problem(404, "schedule.actionNotFound", "Action niet gevonden", "Gebruik een geregistreerde actioncode en immutable versie.");
            if (definition.Availability is not ("available" or "readOnly"))
            {
                throw Problem(409, "schedule.actionUnavailable", "Action niet beschikbaar", definition.UnavailableReason ?? "De action is niet beschikbaar.");
            }
            return (definition.Risk, "action");
        }
        var workflow = (await workflowService.ListDefinitionsAsync(cancellationToken))
            .SingleOrDefault(item => item.Code == targetCode && item.Version == targetVersion)
            ?? throw Problem(404, "schedule.workflowNotFound", "Workflow niet gevonden", "Gebruik een geregistreerde workflowcode en immutable versie.");
        if (workflow.Availability != "available")
        {
            throw Problem(409, "schedule.workflowUnavailable", "Workflow niet beschikbaar", "Deze immutable workflowversie is niet actief.");
        }
        if (targetId is not null)
        {
            throw Problem(400, "schedule.workflowTargetInvalid", "Workflowtarget ongeldig", "Workflowtargets worden uitsluitend uit de gevalideerde workflowinput afgeleid.");
        }
        return (workflow.Risk, "workflow");
    }

    private async Task RequireScheduleTargetScopeAsync(
        RequestScope scope,
        OperationalSchedule schedule,
        string action,
        CancellationToken cancellationToken)
    {
        if (schedule.TargetId is not { } targetId)
        {
            return;
        }

        var objectType = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.Id == targetId
                && item.TenantId == scope.TenantId
                && item.DeletedAt == null)
            .Select(item => item.ObjectType)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw Problem(
                404,
                "schedule.targetNotFound",
                "Actiontarget niet gevonden",
                "Het scheduled actiontarget bestaat niet binnen de actieve tenant.");
        TenantGrantAuthorization.RequireObject(scope.Session, objectType, action);
    }

    private async Task<RequestScope> RequireScopeAsync(
        string action,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        if (!actor.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal)
            && !actor.Roles.Contains(McopConstants.PlatformAdministratorRole, StringComparer.Ordinal))
        {
            throw Problem(403, "authorization.roleMissing", "Onvoldoende platformrol", "Operationsplatform vereist Cloud Administrator of Platform Administrator.");
        }
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "configuration", action);
        return new RequestScope(actor, session);
    }

    private async Task ExpireAllApprovalsAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var candidates = await database.ApprovalRequests
            .Where(item => item.Status == "pending" || item.Status == "approved")
            .Take(2000)
            .ToListAsync(cancellationToken);
        var expired = candidates.Where(item => item.ExpiresAt <= now).Take(100).ToList();
        foreach (var approval in expired)
        {
            approval.Status = "expired";
            approval.DecidedAt ??= now;
        }
        if (expired.Count > 0)
        {
            await database.SaveChangesAsync(cancellationToken);
        }
    }

    private void AddAudit(
        RequestScope scope,
        string eventType,
        string targetType,
        Guid targetId,
        string correlationId,
        string summary,
        object payload)
    {
        var payloadJson = Serialize(payload);
        database.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            ActorId = scope.Actor.PlatformUserId,
            OccurredAt = clock.UtcNow,
            EventType = eventType,
            TargetType = targetType,
            TargetId = targetId.ToString("D"),
            CorrelationId = correlationId,
            Classification = "internal",
            Summary = summary,
            PayloadJson = payloadJson,
            PayloadHash = Hash(payloadJson)
        });
    }

    private static DateTimeOffset ValidateTiming(
        string timingKind,
        DateTimeOffset? runAt,
        int? repeatEveryMinutes,
        DateTimeOffset now)
    {
        if (timingKind == "once")
        {
            if (runAt is null || runAt < now.AddSeconds(-5) || runAt > now.AddYears(1))
            {
                throw Problem(400, "schedule.runAtInvalid", "Uitvoermoment ongeldig", "Plan een eenmalige run tussen nu en één jaar.");
            }
            if (repeatEveryMinutes is not null)
            {
                throw Problem(400, "schedule.intervalUnexpected", "Interval niet toegestaan", "Een eenmalige schedule bevat geen herhaalinterval.");
            }
            return runAt.Value.ToUniversalTime();
        }
        if (repeatEveryMinutes is < 1 or > 525600)
        {
            throw Problem(400, "schedule.intervalInvalid", "Herhaalinterval ongeldig", "Gebruik een interval van 1 tot 525600 minuten.");
        }
        var first = runAt?.ToUniversalTime() ?? now;
        if (first < now.AddSeconds(-5) || first > now.AddYears(1))
        {
            throw Problem(400, "schedule.runAtInvalid", "Eerste uitvoermoment ongeldig", "Plan de eerste run tussen nu en één jaar.");
        }
        return first;
    }

    private static DateTimeOffset NextInterval(
        DateTimeOffset plannedFor,
        int minutes,
        DateTimeOffset now)
    {
        var next = plannedFor.AddMinutes(minutes);
        while (next <= now)
        {
            next = next.AddMinutes(minutes);
        }
        return next;
    }

    private static void RequirePlanningMode(Tenant tenant)
    {
        if (tenant.Mode is not ("planning" or "change"))
        {
            throw Problem(403, "mode.planningRequired", "Planningmodus vereist", "Schakel naar planning of change voor operationele configuratie.");
        }
    }

    private static string ValidateTimeZone(string value)
    {
        var normalized = RequiredText(value, "timeZone.invalid", 1, 100);
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(normalized);
        }
        catch (TimeZoneNotFoundException)
        {
            throw Problem(400, "timeZone.invalid", "Tijdzone ongeldig", "Gebruik een tijdzone die op de server bekend is.");
        }
        catch (InvalidTimeZoneException)
        {
            throw Problem(400, "timeZone.invalid", "Tijdzone ongeldig", "De opgegeven tijdzone is beschadigd of ongeldig.");
        }
        return normalized;
    }

    private static void ValidateSafePayload(IReadOnlyDictionary<string, JsonElement> values)
    {
        if (Encoding.UTF8.GetByteCount(CanonicalJson(values)) > 64 * 1024)
        {
            throw Problem(413, "operations.payloadTooLarge", "Payload te groot", "Beperk operationele input tot 64 KiB.");
        }
        foreach (var (name, value) in values)
        {
            ValidateSafeElement(name, value);
        }
    }

    private static void ValidateSafeElement(string name, JsonElement value)
    {
        if (ForbiddenPayloadNames.Contains(name))
        {
            throw Problem(400, "operations.secretFieldRejected", "Gevoelig veld geweigerd", $"Veld {name} mag niet in operationele payloads worden opgeslagen.");
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                ValidateSafeElement(property.Name, property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                ValidateSafeElement(name, item);
            }
        }
    }

    private static void ValidateSafeNotificationValues(IReadOnlyDictionary<string, string> values)
    {
        if (values.Count > 10
            || values.Keys.Any(ForbiddenPayloadNames.Contains)
            || values.Any(item => item.Key.Length > 64 || item.Value.Length > 500))
        {
            throw Problem(400, "notification.valuesInvalid", "Notificatiewaarden ongeldig", "Gebruik uitsluitend korte, niet-gevoelige templatewaarden.");
        }
    }

    private static string WorkflowConfirmationText(
        string workflowCode,
        IReadOnlyDictionary<string, JsonElement> input) =>
        workflowCode switch
        {
            McopConstants.OnboardingWorkflowCode => RequiredInputString(input, "displayName"),
            McopConstants.OffboardingWorkflowCode => $"OFFBOARD {RequiredInputGuid(input, "userObjectId"):D}",
            McopConstants.BulkLicensingWorkflowCode => $"EXECUTE {RequiredInputGuid(input, "bulkRunId"):D}",
            _ => throw Problem(409, "schedule.workflowUnsupported", "Scheduled workflow niet ondersteund", "Deze workflow heeft nog geen expliciete scheduled-confirmationpolicy.")
        };

    private static string RequiredInputString(
        IReadOnlyDictionary<string, JsonElement> input,
        string name) =>
        input.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw Problem(400, "schedule.inputInvalid", "Scheduleinput ongeldig", $"Veld {name} ontbreekt.");

    private static Guid RequiredInputGuid(
        IReadOnlyDictionary<string, JsonElement> input,
        string name) =>
        input.TryGetValue(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && Guid.TryParse(value.GetString(), out var parsed)
            ? parsed
            : throw Problem(400, "schedule.inputInvalid", "Scheduleinput ongeldig", $"Veld {name} bevat geen geldige UUID.");

    private static MaintenanceWindowDto MapWindow(MaintenanceWindow item) =>
        new(item.Id, item.Name, item.StartsAt, item.EndsAt, item.TimeZone,
            DeserializeStrings(item.AppliesToJson), item.Reason, item.Status,
            item.RowVersion, item.CreatedAt);

    private static ScheduleDto MapSchedule(OperationalSchedule item) =>
        new(item.Id, item.Name, item.ScheduleType, item.TargetCode, item.TargetVersion,
            item.TargetId, DeserializeObjects(item.InputJson), item.TimingKind,
            item.RunAt, item.RepeatEveryMinutes, item.TimeZone, item.MaintenanceWindowId,
            item.RequiresApproval, item.Status, item.Enabled, item.NextRunAt,
            item.LastRunAt, item.RowVersion, item.CreatedAt);

    private static ScheduleOccurrenceDto MapOccurrence(ScheduleOccurrence item) =>
        new(item.Id, item.ScheduleId, item.PlannedFor, item.Status, item.Attempt,
            item.ApprovalId, item.ActionRunId, item.WorkflowRunId, item.FailureCode,
            item.SafeMessage, item.CorrelationId, item.CreatedAt, item.CompletedAt);

    private static ApprovalRequestDto MapApproval(ApprovalRequest item) =>
        new(item.Id, item.RequesterId, item.ApproverId, item.TargetKind, item.TargetId,
            item.TargetCode, item.TargetVersion, item.Environment, item.IntentHash,
            item.Status, item.Reason, item.DecisionReason, item.CreatedAt,
            item.ExpiresAt, item.DecidedAt);

    private static OperationalTaskDto MapTask(OperationalTask item) =>
        new(item.Id, item.AssigneeId, item.SourceType, item.SourceId, item.Title,
            item.Description, item.Priority, item.Status, item.ActionUrl, item.DueAt,
            item.CreatedAt, item.UpdatedAt);

    private static OperationalNotificationDto MapNotification(OperationalNotification item) =>
        new(item.Id, item.TemplateCode, item.TemplateVersion, item.SourceType,
            item.SourceId, item.Severity, item.Title, item.Message, item.Status,
            item.CreatedAt, item.ReadAt);

    private static SavedViewDto MapSavedView(SavedView item) =>
        new(item.Id, item.DomainCode, item.Name, DeserializeObjects(item.FilterDefinitionJson),
            DeserializeStrings(item.ColumnDefinitionJson), DeserializeStrings(item.SortDefinitionJson),
            item.IsShared, item.RowVersion, item.CreatedAt, item.UpdatedAt);

    private static LifecyclePolicyDto MapLifecyclePolicy(LifecyclePolicy item) =>
        new(item.Id, item.Name, item.Scope, item.InactiveDays, item.RepeatEveryMinutes,
            item.Enabled, item.NextRunAt, item.LastRunAt, item.RowVersion, item.CreatedAt);

    private static LifecycleRunDto MapLifecycleRun(LifecycleRun item) =>
        new(item.Id, item.LifecyclePolicyId, item.Status, DeserializeObjects(item.CountsJson),
            item.CorrelationId, item.CreatedAt, item.CompletedAt);

    private static Dictionary<string, JsonElement> DeserializeElements(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, JsonOptions) ?? [];

    private static IReadOnlyDictionary<string, object?> DeserializeObjects(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(json, JsonOptions)
        ?? new Dictionary<string, object?>();

    private static string[] DeserializeStrings(string json) =>
        JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];

    private static bool JsonSemanticallyEquals(string left, string right)
    {
        try
        {
            using var leftDocument = JsonDocument.Parse(left);
            using var rightDocument = JsonDocument.Parse(right);
            return JsonElement.DeepEquals(
                leftDocument.RootElement,
                rightDocument.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string CanonicalJson(IReadOnlyDictionary<string, JsonElement> values)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var item in values.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(item.Key);
                item.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static JsonElement Element<T>(T value) =>
        JsonSerializer.SerializeToElement(value, JsonOptions);

    private static string RequiredText(string? value, string code, int minimum, int maximum)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length < minimum || normalized.Length > maximum)
        {
            throw Problem(400, code, "Waarde ongeldig", $"Gebruik {minimum} tot {maximum} tekens.");
        }
        return normalized;
    }

    private static string NormalizeSet(
        string? value,
        IReadOnlySet<string> allowed,
        string code)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (!allowed.Contains(normalized))
        {
            throw Problem(400, code, "Waarde niet toegestaan", "Gebruik een expliciet toegestane waarde.");
        }
        return normalized;
    }

    private static string SafeText(string? value, int maximum)
    {
        var normalized = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return normalized.Length <= maximum ? normalized : normalized[..maximum];
    }

    private static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, JsonOptions);

    private async Task<List<T>> PortableOrderAsync<T, TKey>(
        IQueryable<T> query,
        Expression<Func<T, TKey>> databaseKey,
        Func<T, TKey> clientKey,
        bool descending,
        CancellationToken cancellationToken)
    {
        if (database.Database.IsSqlite())
        {
            var items = await query.Take(2000).ToListAsync(cancellationToken);
            return (descending
                    ? items.OrderByDescending(clientKey)
                    : items.OrderBy(clientKey))
                .Take(100)
                .ToList();
        }

        var ordered = descending
            ? query.OrderByDescending(databaseKey)
            : query.OrderBy(databaseKey);
        return await ordered.Take(100).ToListAsync(cancellationToken);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static IReadOnlySet<string> Set(params string[] values) =>
        new HashSet<string>(values, StringComparer.Ordinal);

    private static McopProblemException Problem(
        int status,
        string code,
        string title,
        string detail) =>
        new(status, code, title, detail);

    private sealed record RequestScope(
        ActorContext Actor,
        Tenant Tenant,
        SessionData? AuthorizationSession)
    {
        public RequestScope(ActorContext actor, SessionData session)
            : this(actor, session.Tenant, session)
        {
        }

        public SessionData Session => AuthorizationSession
            ?? throw new InvalidOperationException(
                "Authorization session is unavailable for this background audit scope.");
        public Guid TenantId => Tenant.Id;
    }

    private sealed record BackgroundExecutionScope(
        ActorContext Actor,
        SessionData Session);
}
