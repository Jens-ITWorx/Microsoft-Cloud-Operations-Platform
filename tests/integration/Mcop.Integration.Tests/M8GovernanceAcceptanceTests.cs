using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class M8GovernanceAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task HealthScan_PersistsExplainableFindingsWithoutDuplicatesOrRemediation()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);

        var first = await StartScanAsync(client, csrf, "m8-health-first");
        first = await WaitTerminalAsync(client, first.Id);
        Assert.Equal("succeeded", first.Status);
        Assert.Equal(McopConstants.HealthWorkflowVersion, first.WorkflowVersion);
        Assert.All(first.Steps, step => Assert.Equal("succeeded", step.Status));

        var findings = await client.GetFromJsonAsync<FindingCollectionDto>(
            "/api/v1/findings?pageSize=200",
            JsonOptions);
        Assert.NotNull(findings);
        Assert.NotEmpty(findings.Items);
        Assert.Contains(findings.Items, item => item.RuleCode == "FND-IDENTITY-003");
        Assert.Contains(findings.Items, item => item.RuleCode == "FND-MBX-001");
        Assert.Contains(findings.Items, item => item.RuleCode == "FND-AZ-001");
        Assert.Contains(findings.Items, item => item.Status == "unableToVerify");
        Assert.All(findings.Items, item =>
        {
            Assert.True(item.Evidence.ContainsKey("fact"));
            Assert.False(JsonBoolean(item.Evidence, "automaticRemediation"));
            Assert.True(item.DueAt > item.FirstDetected);
        });
        var fingerprints = await ReadFingerprintsAsync(factory);
        Assert.Equal(fingerprints.Count, fingerprints.Distinct(StringComparer.Ordinal).Count());

        var second = await StartScanAsync(client, csrf, "m8-health-second");
        _ = await WaitTerminalAsync(client, second.Id);
        var fingerprintsAfterSecondScan = await ReadFingerprintsAsync(factory);
        Assert.Equal(fingerprints.Order(), fingerprintsAfterSecondScan.Order());

        var report = await client.GetFromJsonAsync<WorkflowReportDto>(
            $"/api/v1/workflow-runs/{first.Id:D}/report",
            JsonOptions);
        var serialized = JsonSerializer.Serialize(report, JsonOptions);
        Assert.DoesNotContain("access_token", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh_token", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("client_secret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("automaticRemediation", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reconciliation_ResolvesOnlyFreshEvidenceAndReopensRegression()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        _ = await WaitTerminalAsync(client, (await StartScanAsync(client, csrf, "m8-reconcile-one")).Id);

        Guid mailboxId;
        Guid findingId;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var finding = await database.Findings.FirstAsync(item =>
                item.TenantId == McopConstants.MockTenantId
                && item.RuleCode == "FND-MBX-001");
            findingId = finding.Id;
            mailboxId = finding.TargetObjectId!.Value;
            var mailbox = await database.ManagedObjects.SingleAsync(item => item.Id == mailboxId);
            mailbox.PropertiesJson = JsonSerializer.Serialize(
                JsonSerializer.Deserialize<Dictionary<string, object?>>(mailbox.PropertiesJson, JsonOptions)!
                    .Concat(new[] { new KeyValuePair<string, object?>("externalForwarding", false) })
                    .GroupBy(item => item.Key)
                    .ToDictionary(group => group.Key, group => group.Last().Value),
                JsonOptions);
            mailbox.FreshUntil = DateTimeOffset.UtcNow.AddMinutes(20);
            await database.SaveChangesAsync();
        }

        _ = await WaitTerminalAsync(client, (await StartScanAsync(client, csrf, "m8-reconcile-two")).Id);
        Assert.Equal(
            "resolved",
            (await client.GetFromJsonAsync<FindingDto>($"/api/v1/findings/{findingId:D}", JsonOptions))!.Status);

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var mailbox = await database.ManagedObjects.SingleAsync(item => item.Id == mailboxId);
            mailbox.PropertiesJson = JsonSerializer.Serialize(
                JsonSerializer.Deserialize<Dictionary<string, object?>>(mailbox.PropertiesJson, JsonOptions)!
                    .Concat(new[] { new KeyValuePair<string, object?>("externalForwarding", true) })
                    .GroupBy(item => item.Key)
                    .ToDictionary(group => group.Key, group => group.Last().Value),
                JsonOptions);
            mailbox.FreshUntil = DateTimeOffset.UtcNow.AddMinutes(20);
            await database.SaveChangesAsync();
        }

        _ = await WaitTerminalAsync(client, (await StartScanAsync(client, csrf, "m8-reconcile-three")).Id);
        Assert.Equal(
            "reopened",
            (await client.GetFromJsonAsync<FindingDto>($"/api/v1/findings/{findingId:D}", JsonOptions))!.Status);
    }

    [Fact]
    public async Task MissingPermissions_ProduceUnableToVerifyInsteadOfFalseHealthy()
    {
        using var factory = new McopWebApplicationFactory("missing-permission");
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        _ = await WaitTerminalAsync(client, (await StartScanAsync(client, csrf, "m8-missing-permission")).Id);

        var findings = await client.GetFromJsonAsync<FindingCollectionDto>(
            "/api/v1/findings?status=unableToVerify&pageSize=200",
            JsonOptions);
        Assert.NotNull(findings);
        Assert.NotEmpty(findings.Items);
        Assert.All(findings.Items, item => Assert.Equal("unableToVerify", item.Status));
        Assert.Contains(findings.Items, item =>
            JsonString(item.Evidence, "fact") == "requiredCapabilityUnavailable");
    }

    [Fact]
    public async Task ProviderOutage_DegradesAffectedDimensionsWithoutStoppingTheHealthWorkflow()
    {
        using var factory = new McopWebApplicationFactory("provider-unavailable");
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);

        var run = await WaitTerminalAsync(
            client,
            (await StartScanAsync(client, csrf, "m8-provider-degraded")).Id);
        Assert.Equal("succeeded", run.Status);
        var providers = await client.GetFromJsonAsync<ProviderHealthDto[]>("/api/v1/providers", JsonOptions);
        Assert.Contains(providers!, item => item.Provider == McopConstants.GraphProviderCode && item.Status == "unavailable");
        Assert.Contains(providers!, item => item.Provider == McopConstants.MockProviderCode && item.Status == "connected");
        var findings = await client.GetFromJsonAsync<FindingCollectionDto>(
            "/api/v1/findings?status=unableToVerify&pageSize=200",
            JsonOptions);
        Assert.Contains(findings!.Items, item => item.RuleCode == "FND-IDENTITY-001");
        var allFindings = await client.GetFromJsonAsync<FindingCollectionDto>(
            "/api/v1/findings?pageSize=200",
            JsonOptions);
        Assert.Contains(allFindings!.Items, item => item.RuleCode == "FND-AZ-001");
    }

    [Fact]
    public async Task ExceptionsExpireAndTenantBoundariesCannotBeCrossed()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        _ = await WaitTerminalAsync(client, (await StartScanAsync(client, csrf, "m8-exception-one")).Id);
        var findings = await client.GetFromJsonAsync<FindingCollectionDto>("/api/v1/findings?pageSize=200", JsonOptions);
        var target = findings!.Items.First(item => item.Status == "new");

        using (var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/findings/{target.Id:D}"))
        {
            patch.Headers.Add("X-CSRF-Token", csrf);
            patch.Content = JsonContent.Create(new
            {
                status = "resolved",
                reason = "De UI mag verse reevaluatie niet omzeilen"
            });
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(patch)).StatusCode);
        }

        using (var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/findings/{target.Id:D}"))
        {
            patch.Headers.Add("X-CSRF-Token", csrf);
            patch.Content = JsonContent.Create(new
            {
                assigneeId = McopConstants.MockActorId,
                status = "exception",
                reason = "Tijdelijke acceptatie voor aantoonbare M8-test",
                approverId = McopConstants.MockActorId,
                expiresAt = DateTimeOffset.UtcNow.AddDays(7),
                compensatingControls = new[] { "Dagelijkse handmatige review" }
            });
            var response = await client.SendAsync(patch);
            response.EnsureSuccessStatusCode();
            Assert.Equal("exception", (await response.Content.ReadFromJsonAsync<FindingDto>(JsonOptions))!.Status);
        }

        Guid foreignFindingId;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var exception = await database.FindingExceptions.SingleAsync(item => item.FindingId == target.Id);
            exception.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            var foreignTenantId = Guid.NewGuid();
            database.Tenants.Add(new Tenant
            {
                Id = foreignTenantId,
                ExternalTenantId = $"foreign-{foreignTenantId:N}",
                DisplayName = "Foreign tenant",
                PrimaryDomain = "foreign.invalid",
                Environment = "test",
                Mode = "read-only",
                Cloud = "public",
                CreatedAt = DateTimeOffset.UtcNow,
                ConcurrencyVersion = 1
            });
            foreignFindingId = Guid.NewGuid();
            database.Findings.Add(new Finding
            {
                Id = foreignFindingId,
                TenantId = foreignTenantId,
                TargetType = "platform.audit",
                RuleCode = "FND-PLATFORM-012",
                RuleVersion = 1,
                Fingerprint = new string('a', 64),
                Severity = "critical",
                Status = "new",
                Title = "Foreign finding",
                EvidenceJson = "{}",
                DueAt = DateTimeOffset.UtcNow.AddHours(4),
                FirstDetectedAt = DateTimeOffset.UtcNow,
                LastDetectedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                RowVersion = 1
            });
            await database.SaveChangesAsync();
        }

        _ = await WaitTerminalAsync(client, (await StartScanAsync(client, csrf, "m8-exception-two")).Id);
        Assert.Equal(
            "reopened",
            (await client.GetFromJsonAsync<FindingDto>($"/api/v1/findings/{target.Id:D}", JsonOptions))!.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/findings/{foreignFindingId:D}")).StatusCode);
        var visible = await client.GetFromJsonAsync<FindingCollectionDto>("/api/v1/findings?pageSize=200", JsonOptions);
        Assert.DoesNotContain(visible!.Items, item => item.Id == foreignFindingId);
    }

    [Fact]
    public async Task ProtectedObjects_AreTenantScopedAuditedAndImmutableRulesCannotBeDeleted()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        Guid targetId;
        Guid immutableRuleId;
        Guid foreignTargetId;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var protectedIds = await database.ProtectedObjects
                .Where(item => item.TenantId == McopConstants.MockTenantId)
                .Select(item => item.ObjectId)
                .ToArrayAsync();
            targetId = await database.ManagedObjects
                .Where(item => item.TenantId == McopConstants.MockTenantId
                    && item.ObjectType == "identity.user"
                    && item.DeletedAt == null
                    && !protectedIds.Contains(item.Id))
                .Select(item => item.Id)
                .FirstAsync();
            (await database.Tenants.SingleAsync(item => item.Id == McopConstants.MockTenantId)).Mode = "planning";
            immutableRuleId = await database.ProtectedObjects
                .Where(item => item.TenantId == McopConstants.MockTenantId && item.Immutable)
                .Select(item => item.Id)
                .SingleAsync();
            var foreignTenantId = Guid.NewGuid();
            foreignTargetId = Guid.NewGuid();
            database.Tenants.Add(new Tenant
            {
                Id = foreignTenantId,
                ExternalTenantId = $"foreign-protection-{foreignTenantId:N}",
                DisplayName = "Foreign protection tenant",
                PrimaryDomain = "foreign-protection.invalid",
                Environment = "test",
                Mode = "read-only",
                Cloud = "public",
                CreatedAt = DateTimeOffset.UtcNow,
                ConcurrencyVersion = 1
            });
            database.ManagedObjects.Add(new ManagedObject
            {
                Id = foreignTargetId,
                TenantId = foreignTenantId,
                ProviderCode = McopConstants.MockProviderCode,
                ExternalId = "foreign-protected-target",
                ObjectType = "identity.user",
                DisplayName = "Foreign protected target",
                Status = "active",
                SourceOfAuthority = "cloud",
                PropertiesJson = "{}",
                CoverageJson = "{}",
                ProviderVersion = 1,
                InventoryVersion = 1,
                CollectedAt = DateTimeOffset.UtcNow,
                FreshUntil = DateTimeOffset.UtcNow.AddMinutes(30)
            });
            await database.SaveChangesAsync();
        }

        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/protected-objects"))
        {
            request.Headers.Add("X-CSRF-Token", csrf);
            request.Content = JsonContent.Create(new
            {
                objectId = foreignTargetId,
                protectionLevel = "blockWrite",
                blockedActions = new[] { McopConstants.DisableUserActionCode },
                reason = "Cross-tenant bescherming moet worden geweigerd"
            });
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(request)).StatusCode);
        }

        ProtectedObjectDto created;
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/protected-objects"))
        {
            request.Headers.Add("X-CSRF-Token", csrf);
            request.Content = JsonContent.Create(new
            {
                objectId = targetId,
                protectionLevel = "strongConfirm",
                blockedActions = new[] { McopConstants.RevokeSessionsActionCode },
                reason = "Bescherm M8-acceptatiedoel tegen write"
            });
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            created = (await response.Content.ReadFromJsonAsync<ProtectedObjectDto>(JsonOptions))!;
            Assert.Equal(targetId, created.ObjectId);
            Assert.Equal("strongConfirm", created.ProtectionLevel);
        }

        var visible = await client.GetFromJsonAsync<ProtectedObjectDto[]>("/api/v1/protected-objects", JsonOptions);
        Assert.Contains(visible!, item => item.Id == created.Id);

        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/actions/preview"))
        {
            request.Headers.Add("X-CSRF-Token", csrf);
            request.Content = JsonContent.Create(new
            {
                actionCode = McopConstants.RevokeSessionsActionCode,
                actionVersion = 1,
                targetIds = new[] { targetId },
                parameters = new { reason = "Sterke bevestiging vanuit protected object" }
            });
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var preview = (await response.Content.ReadFromJsonAsync<ActionPreviewDto>(JsonOptions))!;
            Assert.Equal("strong", JsonString(preview.Confirmation, "level"));
            Assert.False(string.IsNullOrWhiteSpace(JsonString(preview.Confirmation, "confirmationText")));
        }

        using (var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/protected-objects/{immutableRuleId:D}"))
        {
            request.Headers.Add("X-CSRF-Token", csrf);
            request.Headers.Add("X-Reason", "Niet toegestaan in normale beheerflow");
            Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(request)).StatusCode);
        }

        using (var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/protected-objects/{created.Id:D}"))
        {
            request.Headers.Add("X-CSRF-Token", csrf);
            request.Headers.Add("X-Reason", "Acceptatietest verwijdert tijdelijke regel");
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(request)).StatusCode);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var events = await database.AuditEvents.AsNoTracking()
                .Where(item => item.TenantId == McopConstants.MockTenantId
                    && (item.EventType == "ProtectedObjectCreated" || item.EventType == "ProtectedObjectRemoved"))
                .Select(item => item.EventType)
                .ToArrayAsync();
            Assert.Equal(2, events.Length);
            Assert.Contains("ProtectedObjectCreated", events);
            Assert.Contains("ProtectedObjectRemoved", events);
            Assert.False(await database.ProtectedObjects.AnyAsync(item => item.Id == created.Id));
        }
    }

    [Fact]
    public async Task ProtectedObjects_RejectNonAdministratorEvenWhenTheUiIsBypassed()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var targetId = await database.ManagedObjects
            .Where(item => item.TenantId == McopConstants.MockTenantId && item.ObjectType == "identity.user")
            .Select(item => item.Id)
            .FirstAsync();
        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        using var actor = actorScope.Push(new ActorContext(
            McopConstants.MockActorId,
            McopConstants.MockActorDirectoryExternalId,
            "Alex Auditor",
            "alex.auditor@northwind.example",
            [McopConstants.AuditorRole]));
        var service = scope.ServiceProvider.GetRequiredService<M8GovernanceService>();

        var exception = await Assert.ThrowsAsync<McopProblemException>(() =>
            service.CreateProtectedObjectAsync(
                new ProtectedObjectCreateDto(
                    targetId,
                    "blockWrite",
                    [McopConstants.DisableUserActionCode],
                    "Deze mutatie moet server-side worden geweigerd"),
                "m8-role-negative",
                CancellationToken.None));

        Assert.Equal(403, exception.Status);
        Assert.Equal("authorization.denied", exception.Code);
    }

    private static async Task<string> SessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task<WorkflowRunDto> StartScanAsync(
        HttpClient client,
        string csrf,
        string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/health-scans")
        {
            Content = JsonContent.Create(new
            {
                scope = new[] { "identity", "groups", "licensing", "exchange", "azure", "platform" },
                forceRefresh = false
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<WorkflowRunDto>(JsonOptions))!;
    }

    private static async Task<WorkflowRunDto> WaitTerminalAsync(HttpClient client, Guid runId)
    {
        WorkflowRunDto? latest = null;
        for (var attempt = 0; attempt < 500; attempt++)
        {
            latest = await client.GetFromJsonAsync<WorkflowRunDto>(
                $"/api/v1/workflow-runs/{runId:D}",
                JsonOptions);
            if (latest!.Status == "succeeded")
            {
                return latest;
            }

            if (latest.Status is "failed" or "partiallySucceeded" or "needsManualIntervention")
            {
                break;
            }

            await Task.Delay(30);
        }

        throw new Xunit.Sdk.XunitException(
            $"Healthworkflow {runId:D} faalde; status {latest?.Status}; "
            + string.Join(",", latest?.Steps.Select(item => $"{item.Id}:{item.Status}:{item.ErrorCode}") ?? []));
    }

    private static async Task<IReadOnlyList<string>> ReadFingerprintsAsync(McopWebApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<McopDbContext>()
            .Findings.AsNoTracking()
            .Where(item => item.TenantId == McopConstants.MockTenantId)
            .Select(item => item.Fingerprint)
            .Order()
            .ToArrayAsync();
    }

    private static string? JsonString(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value)
        && value is JsonElement { ValueKind: JsonValueKind.String } element
            ? element.GetString()
            : value?.ToString();

    private static bool JsonBoolean(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value)
        && value is JsonElement { ValueKind: JsonValueKind.False or JsonValueKind.True } element
        && element.GetBoolean();
}
