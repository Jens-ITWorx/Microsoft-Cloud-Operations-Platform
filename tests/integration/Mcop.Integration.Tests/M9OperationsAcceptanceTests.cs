using System.Data.Common;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class M9OperationsAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task AuditAndCorrelation_AreSequencedTenantScopedAndOperationallySearchable()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        _ = await SessionAsync(client);
        const string correlationId = "m9-correlation-trace";
        Guid foreignEventId;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var now = DateTimeOffset.UtcNow;
            database.AuditEvents.Add(CorrectAudit(
                McopConstants.MockTenantId,
                correlationId,
                "M9TraceCreated",
                "M9 correlation trace fixture."));
            var target = await database.ManagedObjects.FirstAsync(item =>
                item.TenantId == McopConstants.MockTenantId);
            database.ChangeRecords.Add(new ChangeRecord
            {
                Id = Guid.NewGuid(),
                TenantId = McopConstants.MockTenantId,
                ActorId = McopConstants.MockActorId,
                ActionRunId = Guid.NewGuid(),
                TargetObjectId = target.Id,
                ActionCode = McopConstants.DisableUserActionCode,
                Risk = "medium",
                BeforeStateJson = """{"accountEnabled":true}""",
                ProposedStateJson = """{"accountEnabled":false}""",
                AfterStateJson = """{"accountEnabled":false}""",
                ExecutionResult = "succeeded",
                ValidationResult = "succeeded",
                CorrelationId = correlationId,
                CreatedAt = now
            });
            var foreignTenantId = Guid.NewGuid();
            database.Tenants.Add(new Tenant
            {
                Id = foreignTenantId,
                ExternalTenantId = $"foreign-m9-{foreignTenantId:N}",
                DisplayName = "Foreign M9 tenant",
                PrimaryDomain = "foreign-m9.invalid",
                Environment = "test",
                Mode = "read-only",
                Cloud = "public",
                CreatedAt = now,
                ConcurrencyVersion = 1
            });
            var foreign = CorrectAudit(
                foreignTenantId,
                correlationId,
                "ForeignTrace",
                "This event must remain invisible.");
            foreignEventId = foreign.Id;
            database.AuditEvents.Add(foreign);
            await database.SaveChangesAsync();
        }

        var events = await client.GetFromJsonAsync<AuditEventCollectionDto>(
            $"/api/v1/audit/events?filter=correlationId:{correlationId}",
            JsonOptions);
        Assert.NotNull(events);
        Assert.Single(events.Items);
        Assert.DoesNotContain(events.Items, item => item.Id == foreignEventId);
        Assert.All(events.Items, item =>
        {
            Assert.True(item.Sequence > 0);
            Assert.True(item.Sequence <= 9_007_199_254_740_991);
            Assert.Equal("valid", item.Integrity);
            Assert.Equal(64, item.PayloadHash.Length);
        });

        var trace = await client.GetFromJsonAsync<CorrelationTraceDto>(
            $"/api/v1/operations/correlations/{correlationId}",
            JsonOptions);
        Assert.NotNull(trace);
        Assert.Single(trace.AuditEvents);
        Assert.Single(trace.ChangeRecords);
        Assert.Equal(McopConstants.DisableUserActionCode, trace.ChangeRecords[0].ActionCode);
        Assert.DoesNotContain(trace.AuditEvents, item => item.Id == foreignEventId);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync("/api/v1/operations/correlations/does-not-exist")).StatusCode);
    }

    [Fact]
    public async Task AuditStorage_RejectsMutationAndIntegrityCheckDetectsBadAppends()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        _ = await SessionAsync(client);
        Guid eventId;
        Guid changeId;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var correct = CorrectAudit(
                McopConstants.MockTenantId,
                "m9-integrity",
                "M9IntegrityFixture",
                "Integrity fixture.");
            eventId = correct.Id;
            database.AuditEvents.Add(correct);
            var target = await database.ManagedObjects.FirstAsync(item =>
                item.TenantId == McopConstants.MockTenantId);
            changeId = Guid.NewGuid();
            database.ChangeRecords.Add(new ChangeRecord
            {
                Id = changeId,
                TenantId = McopConstants.MockTenantId,
                ActorId = McopConstants.MockActorId,
                ActionRunId = Guid.NewGuid(),
                TargetObjectId = target.Id,
                ActionCode = McopConstants.DisableUserActionCode,
                Risk = "medium",
                BeforeStateJson = "{}",
                ProposedStateJson = "{}",
                AfterStateJson = "{}",
                ExecutionResult = "succeeded",
                ValidationResult = "succeeded",
                CorrelationId = "m9-change-append-only",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await database.SaveChangesAsync();

            // De append-onlygrens wordt door een databasetrigger afgedwongen. Zowel
            // de uitzonderingssoort als de tabelnaam verschillen per provider, dus
            // de test controleert dat de mutatie wordt geweigerd en dat de rij
            // ongewijzigd blijft — niet hoe de provider dat verwoordt.
            var eventsTable = QualifiedTable(database, nameof(McopDbContext.AuditEvents));
            var changeRecordsTable = QualifiedTable(database, nameof(McopDbContext.ChangeRecords));
            // De tabelnamen komen uit het EF-model, de identifiers gaan als
            // parameter mee; EF1002 is hier daarom niet van toepassing.
            var mutateEvent = "UPDATE " + eventsTable + " SET \"Summary\" = 'mutated' WHERE \"Id\" = {0}";
            var deleteChange = "DELETE FROM " + changeRecordsTable + " WHERE \"Id\" = {0}";
#pragma warning disable EF1002
            await Assert.ThrowsAnyAsync<DbException>(() =>
                database.Database.ExecuteSqlRawAsync(mutateEvent, eventId));
            await Assert.ThrowsAnyAsync<DbException>(() =>
                database.Database.ExecuteSqlRawAsync(deleteChange, changeId));
#pragma warning restore EF1002
            database.ChangeTracker.Clear();
            Assert.NotEqual(
                "mutated",
                (await database.AuditEvents.AsNoTracking().SingleAsync(item => item.Id == eventId)).Summary);
            Assert.True(
                await database.ChangeRecords.AsNoTracking().AnyAsync(item => item.Id == changeId));

            database.AuditEvents.Add(new AuditEvent
            {
                Id = Guid.NewGuid(),
                TenantId = McopConstants.MockTenantId,
                ActorId = McopConstants.MockActorId,
                OccurredAt = DateTimeOffset.UtcNow,
                EventType = "M9InvalidHashFixture",
                CorrelationId = "m9-integrity-invalid",
                Classification = "internal",
                Summary = "Deliberately invalid hash for integrity detection.",
                PayloadJson = """{"safe":"fixture"}""",
                PayloadHash = new string('0', 64)
            });
            await database.SaveChangesAsync();
        }

        var integrity = await client.GetFromJsonAsync<AuditIntegrityDto>(
            "/api/v1/audit/integrity",
            JsonOptions);
        Assert.NotNull(integrity);
        Assert.Equal("critical", integrity.Status);
        Assert.Equal(1, integrity.InvalidCount);
        Assert.Equal(0, integrity.DuplicateSequenceCount);
        Assert.True(integrity.CheckedCount >= 2);
        Assert.Equal(integrity.CheckedCount - 1, integrity.ValidCount);
    }

    [Fact]
    public async Task OperationsOverview_DoesNotHideOldActiveWorkBehindRecentTerminalHistory()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        _ = await SessionAsync(client);
        var oldWaitingAt = DateTimeOffset.UtcNow.AddDays(-14);
        int expectedWaiting;
        int expectedSucceeded;
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            expectedWaiting = 1
                + await database.Jobs.CountAsync(item =>
                    item.TenantId == McopConstants.MockTenantId && item.Status == "waiting")
                + await database.InventorySyncRuns.CountAsync(item =>
                    item.TenantId == McopConstants.MockTenantId && item.Status == "waiting")
                + await database.WorkflowRuns.CountAsync(item =>
                    item.TenantId == McopConstants.MockTenantId && item.Status == "waiting")
                + await database.OperationalExports.CountAsync(item =>
                    item.TenantId == McopConstants.MockTenantId && item.Status == "waiting");
            expectedSucceeded = 505
                + await database.Jobs.CountAsync(item =>
                    item.TenantId == McopConstants.MockTenantId && item.Status == "succeeded")
                + await database.InventorySyncRuns.CountAsync(item =>
                    item.TenantId == McopConstants.MockTenantId && item.Status == "succeeded")
                + await database.WorkflowRuns.CountAsync(item =>
                    item.TenantId == McopConstants.MockTenantId && item.Status == "succeeded")
                + await database.OperationalExports.CountAsync(item =>
                    item.TenantId == McopConstants.MockTenantId && item.Status == "succeeded");

            var recentTerminalJobs = Enumerable.Range(0, 505).Select(index => new Job
            {
                Id = Guid.NewGuid(),
                TenantId = McopConstants.MockTenantId,
                ActionRunId = Guid.NewGuid(),
                JobType = "overview-terminal-fixture",
                Status = "succeeded",
                Provider = McopConstants.MockProviderCode,
                OperationCode = "overview.terminal",
                OperationVersion = 1,
                ParametersJson = "{}",
                IdempotencyKey = $"overview-terminal-{index}-{Guid.NewGuid():N}",
                ProgressJson = "{}",
                CorrelationId = $"overview-terminal-{index}",
                CreatedAt = DateTimeOffset.UtcNow.AddSeconds(index),
                CompletedAt = DateTimeOffset.UtcNow.AddSeconds(index)
            });
            database.Jobs.AddRange(recentTerminalJobs);
            database.Jobs.Add(new Job
            {
                Id = Guid.NewGuid(),
                TenantId = McopConstants.MockTenantId,
                ActionRunId = Guid.NewGuid(),
                JobType = "overview-active-fixture",
                Status = "waiting",
                Provider = McopConstants.MockProviderCode,
                OperationCode = "overview.waiting",
                OperationVersion = 1,
                ParametersJson = "{}",
                IdempotencyKey = $"overview-waiting-{Guid.NewGuid():N}",
                ProgressJson = "{}",
                CorrelationId = "overview-old-waiting",
                CreatedAt = oldWaitingAt
            });
            await database.SaveChangesAsync();
        }

        var overview = await client.GetFromJsonAsync<OperationsOverviewDto>(
            "/api/v1/operations/overview",
            JsonOptions);

        Assert.NotNull(overview);
        Assert.Equal(expectedWaiting, overview.JobCounts["waiting"]);
        Assert.Equal(expectedSucceeded, overview.JobCounts["succeeded"]);
        Assert.NotNull(overview.OldestQueuedAt);
        Assert.True(overview.OldestQueuedAt <= oldWaitingAt);

        var repeatedOverview = await client.GetFromJsonAsync<OperationsOverviewDto>(
            "/api/v1/operations/overview",
            JsonOptions);
        Assert.NotNull(repeatedOverview);
        Assert.Equal(overview.AuditIntegrity.CheckedAt, repeatedOverview.AuditIntegrity.CheckedAt);
    }

    [Fact]
    public async Task ControlledExport_IsRedactedHashedExpiringAndOneTimeDownload()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        const string fakeSensitiveValue = "sensitive-fixture-value";
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var target = await database.ManagedObjects.FirstAsync(item =>
                item.TenantId == McopConstants.MockTenantId);
            database.ChangeRecords.Add(new ChangeRecord
            {
                Id = Guid.NewGuid(),
                TenantId = McopConstants.MockTenantId,
                ActorId = McopConstants.MockActorId,
                ActionRunId = Guid.NewGuid(),
                TargetObjectId = target.Id,
                ActionCode = McopConstants.UpdateUserProfileActionCode,
                Risk = "medium",
                BeforeStateJson = JsonSerializer.Serialize(new
                {
                    displayName = "=unsafe-sheet-value",
                    accessToken = fakeSensitiveValue
                }),
                ProposedStateJson = """{"displayName":"Safe value"}""",
                AfterStateJson = """{"displayName":"Safe value"}""",
                ExecutionResult = "succeeded",
                ValidationResult = "succeeded",
                CorrelationId = "m9-export-fixture",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await database.SaveChangesAsync();
        }

        var export = await CreateExportAsync(
            client,
            csrf,
            "m9-export-one",
            new
            {
                format = "csv",
                purpose = "M9 controlled export acceptance",
                selection = new { dataset = "changes", correlationId = "m9-export-fixture" },
                fields = new[] { "actionCode", "beforeState", "correlationId" }
            });
        using var unsafeSelection = await CreateExportResponseAsync(
            client,
            csrf,
            "m9-export-unsafe-selection",
            new
            {
                format = "json",
                purpose = "M9 selectie allowlist acceptance",
                selection = new
                {
                    dataset = "changes",
                    accessToken = fakeSensitiveValue
                }
            });
        Assert.Equal(HttpStatusCode.BadRequest, unsafeSelection.StatusCode);
        var duplicate = await CreateExportAsync(
            client,
            csrf,
            "m9-export-one",
            new
            {
                format = "csv",
                purpose = "M9 controlled export acceptance",
                selection = new { dataset = "changes", correlationId = "m9-export-fixture" },
                fields = new[] { "actionCode", "beforeState", "correlationId" }
            });
        Assert.Equal(export.Id, duplicate.Id);
        export = await WaitReadyAsync(client, export.Id);
        Assert.Equal("confidential", export.Classification);
        Assert.Equal("operational-v1", export.RedactionProfile);
        Assert.Equal(64, export.Sha256!.Length);
        Assert.True(export.SizeBytes > 0);

        var token = await CreateDownloadTokenAsync(client, csrf, export.Id);
        using var downloadRequestOne = DownloadRequest(token, csrf);
        using var downloadRequestTwo = DownloadRequest(token, csrf);
        var concurrentDownloads = await Task.WhenAll(
            client.SendAsync(downloadRequestOne),
            client.SendAsync(downloadRequestTwo));
        Assert.Equal(
            [HttpStatusCode.OK, HttpStatusCode.Forbidden],
            concurrentDownloads.Select(item => item.StatusCode).Order().ToArray());
        using var download = concurrentDownloads.Single(item => item.StatusCode == HttpStatusCode.OK);
        using var deniedDownload = concurrentDownloads.Single(item => item.StatusCode == HttpStatusCode.Forbidden);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("no-store", download.Headers.CacheControl!.ToString());
        Assert.Equal(export.Sha256, download.Headers.GetValues("X-Content-SHA256").Single());
        var text = await download.Content.ReadAsStringAsync();
        Assert.Contains("[REDACTED]", text, StringComparison.Ordinal);
        Assert.DoesNotContain(fakeSensitiveValue, text, StringComparison.Ordinal);
        Assert.Contains("unsafe-sheet-value", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\n=", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\n+", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\n-", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\n@", text, StringComparison.Ordinal);

        var rawToken = token.DownloadGrant;
        using var verificationScope = factory.Services.CreateScope();
        var verificationDatabase = verificationScope.ServiceProvider.GetRequiredService<McopDbContext>();
        var grant = await verificationDatabase.ExportDownloadGrants.SingleAsync(item =>
            item.ExportId == export.Id);
        Assert.NotEqual(rawToken, grant.TokenHash);
        Assert.NotNull(grant.UsedAt);
        var serializedAudit = string.Join(
            '\n',
            await verificationDatabase.AuditEvents
                .Where(item => item.TargetId == export.Id.ToString("D"))
                .Select(item => item.PayloadJson)
                .ToListAsync());
        Assert.DoesNotContain(rawToken, serializedAudit, StringComparison.Ordinal);
        Assert.DoesNotContain(fakeSensitiveValue, serializedAudit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SupportBundle_ContainsOnlySafeOperationalDiagnostics()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await SessionAsync(client);
        ExportRecordDto bundle;
        using (var request = new HttpRequestMessage(
                   HttpMethod.Post,
                   "/api/v1/operations/support-bundles"))
        {
            request.Headers.Add("X-CSRF-Token", csrf);
            request.Headers.Add("Idempotency-Key", "m9-support-bundle");
            request.Content = JsonContent.Create(new
            {
                purpose = "M9 supportdiagnostiek voor acceptatietest"
            });
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            bundle = (await response.Content.ReadFromJsonAsync<ExportRecordDto>(JsonOptions))!;
        }

        bundle = await WaitReadyAsync(client, bundle.Id);
        Assert.Equal("supportBundle", bundle.Dataset);
        Assert.Equal("support-safe-v1", bundle.RedactionProfile);
        var token = await CreateDownloadTokenAsync(client, csrf, bundle.Id);
        using var downloadRequest = DownloadRequest(token, csrf);
        using var download = await client.SendAsync(downloadRequest);
        download.EnsureSuccessStatusCode();
        var bytes = await download.Content.ReadAsByteArrayAsync();
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var names = archive.Entries.Select(item => item.FullName).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("manifest.json", names);
        Assert.Contains("providers.json", names);
        Assert.Contains("workers.json", names);
        Assert.Contains("sync-runs.json", names);
        Assert.Contains("job-counts.json", names);
        Assert.Contains("audit-integrity.json", names);
        var allText = string.Join('\n', archive.Entries.Select(ReadEntry));
        Assert.Contains("authorization-headers", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("alex.admin@northwind.example", allText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("northwind-cloud-lab.example", allText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EncryptedTokenCache", allText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("access_token", allText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh_token", allText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RolesAndTenantBoundary_AreEnforcedServerSide()
    {
        using var factory = new McopWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<M9OperationsService>();
        using (actorScope.Push(new ActorContext(
                   McopConstants.MockActorId,
                   McopConstants.MockActorDirectoryExternalId,
                   "Alex Auditor",
                   "alex.auditor@northwind.example",
                   [McopConstants.AuditorRole])))
        {
            var integrity = await service.GetAuditIntegrityAsync(CancellationToken.None);
            Assert.Equal("healthy", integrity.Status);
            var denied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.ListOperationsAsync(null, null, 20, CancellationToken.None));
            Assert.Equal(403, denied.Status);
            var supportDenied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.CreateSupportBundleAsync(
                    new SupportBundleRequestDto("Auditor mag geen supportbundel maken"),
                    "m9-auditor-support",
                    "m9-auditor-support",
                    CancellationToken.None));
            Assert.Equal(403, supportDenied.Status);
        }

        using (actorScope.Push(new ActorContext(
                   McopConstants.MockActorId,
                   McopConstants.MockActorDirectoryExternalId,
                   "Alex Reader",
                   "alex.reader@northwind.example",
                   [])))
        {
            var denied = await Assert.ThrowsAsync<McopProblemException>(() =>
                service.GetAuditIntegrityAsync(CancellationToken.None));
            Assert.Equal(403, denied.Status);
        }
    }

    private static async Task<string> SessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task<ExportRecordDto> CreateExportAsync(
        HttpClient client,
        string csrf,
        string idempotencyKey,
        object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/exports")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ExportRecordDto>(JsonOptions))!;
    }

    private static async Task<ExportRecordDto> WaitReadyAsync(HttpClient client, Guid id)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var export = await client.GetFromJsonAsync<ExportRecordDto>(
                $"/api/v1/exports/{id:D}",
                JsonOptions);
            if (export!.Status == "ready")
            {
                return export;
            }

            Assert.NotEqual("failed", export.Status);
            await Task.Delay(50);
        }

        throw new TimeoutException("Export did not reach ready state.");
    }

    private static async Task<ExportDownloadTokenDto> CreateDownloadTokenAsync(
        HttpClient client,
        string csrf,
        Guid id)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/exports/{id:D}/download-token");
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Contains("no-cache", response.Headers.Pragma.Select(item => item.Name));
        return (await response.Content.ReadFromJsonAsync<ExportDownloadTokenDto>(JsonOptions))!;
    }

    private static async Task<HttpResponseMessage> CreateExportResponseAsync(
        HttpClient client,
        string csrf,
        string idempotencyKey,
        object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/exports")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client.SendAsync(request);
    }

    private static AuditEvent CorrectAudit(
        Guid tenantId,
        string correlationId,
        string eventType,
        string summary)
    {
        var payload = JsonSerializer.Serialize(new { safe = "fixture" }, JsonOptions);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = tenantId == McopConstants.MockTenantId ? McopConstants.MockActorId : null,
            OccurredAt = DateTimeOffset.UtcNow,
            EventType = eventType,
            CorrelationId = correlationId,
            Classification = "internal",
            Summary = summary,
            PayloadJson = payload,
            PayloadHash = Hash(payload)
        };
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static HttpRequestMessage DownloadRequest(ExportDownloadTokenDto token, string csrf)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, token.DownloadUrl);
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Headers.Add("X-Export-Download-Grant", token.DownloadGrant);
        return request;
    }

    private static string ReadEntry(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Leest schema en tabelnaam uit het EF-model, zodat een test nooit een
    /// providerspecifieke naam hardcodeert.
    /// </summary>
    private static string QualifiedTable(McopDbContext database, string dbSetName)
    {
        var property = typeof(McopDbContext).GetProperty(dbSetName)
            ?? throw new InvalidOperationException($"DbSet {dbSetName} bestaat niet.");
        var clrType = property.PropertyType.GetGenericArguments()[0];
        var entity = database.Model.FindEntityType(clrType)
            ?? throw new InvalidOperationException($"{clrType.Name} staat niet in het model.");
        var table = entity.GetTableName()
            ?? throw new InvalidOperationException($"{clrType.Name} heeft geen tabelnaam.");
        var schema = entity.GetSchema();
        return schema is null ? $"\"{table}\"" : $"\"{schema}\".\"{table}\"";
    }

}
