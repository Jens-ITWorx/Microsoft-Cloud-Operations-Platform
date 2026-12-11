using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class ConfigurationRecoveryAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SnapshotBaselineManifestAndDrift_AreEncryptedImmutableAndNoiseFree()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await SeedConditionalAccessAsync(factory);
        await SetModeAsync(client, csrf, "change");

        var baselineSnapshot = await CaptureAsync(client, csrf, "current");
        Assert.Equal("identity-access", baselineSnapshot.ProfileCode);
        Assert.Equal("mockControlled", baselineSnapshot.RestoreSupport);
        Assert.Equal(64, baselineSnapshot.ContentHash.Length);

        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var stored = await database.ConfigurationSnapshots.AsNoTracking()
                .SingleAsync(item => item.Id == baselineSnapshot.Id);
            var encryptedText = Encoding.UTF8.GetString(stored.EncryptedPayload);
            Assert.DoesNotContain("Require resilient MFA", encryptedText, StringComparison.Ordinal);
            Assert.DoesNotContain("must-never-leak", encryptedText, StringComparison.Ordinal);
            Assert.NotEqual(stored.ContentHash, Convert.ToHexString(stored.EncryptedPayload));
        }

        var baseline = await CreateBaselineAsync(client, csrf, baselineSnapshot.Id);
        baseline = await ApproveBaselineAsync(client, csrf, baseline);
        Assert.Equal("approved", baseline.Status);
        Assert.NotNull(baseline.ApprovedBy);

        using (var immutableScope = factory.Services.CreateScope())
        {
            var database = immutableScope.ServiceProvider.GetRequiredService<McopDbContext>();
            var approved = await database.ConfigurationBaselines.SingleAsync(
                item => item.Id == baseline.Id);
            approved.Name = "Mutation must fail";
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => database.SaveChangesAsync());
        }

        var noiseOnly = await CaptureAsync(client, csrf, "current");
        var inSync = await EvaluateAsync(client, csrf, baseline.Id, noiseOnly.Id);
        Assert.Equal("inSync", inSync.Status);
        Assert.Empty(inSync.Changes);

        var driftSnapshot = await CaptureAsync(client, csrf, "configurationDrift");
        var drift = await EvaluateAsync(client, csrf, baseline.Id, driftSnapshot.Id);
        Assert.Equal("driftDetected", drift.Status);
        Assert.Equal("unapprovedDrift", drift.Classification);
        Assert.NotEmpty(drift.Changes);
        Assert.All(drift.Changes, change =>
        {
            Assert.Equal(64, change.PreviousHash?.Length ?? change.CurrentHash?.Length);
            Assert.DoesNotContain("must-never-leak", change.Path, StringComparison.Ordinal);
        });

        using var manifestResponse = await client.GetAsync(
            $"/api/v1/configuration/baselines/{baseline.Id:D}/manifest");
        manifestResponse.EnsureSuccessStatusCode();
        var manifest = (await manifestResponse.Content
            .ReadFromJsonAsync<ConfigurationBaselineManifestDto>(JsonOptions))!;
        var serializedManifest = JsonSerializer.Serialize(manifest, JsonOptions);
        Assert.Equal("mcop.configurationBaseline.v1", manifest.SchemaVersion);
        Assert.Equal(baseline.ContentHash, manifest.ContentHash);
        Assert.DoesNotContain(McopConstants.MockTenantId.ToString("D"), serializedManifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("config-ca-policy-001", serializedManifest, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", serializedManifest, StringComparison.OrdinalIgnoreCase);

        var imported = await PostAsync<ConfigurationBaselineDto>(
            client,
            csrf,
            "/api/v1/configuration/baselines/import",
            new
            {
                manifest,
                reviewAt = DateTimeOffset.UtcNow.AddDays(45)
            },
            HttpStatusCode.Created);
        Assert.Equal("draft", imported.Status);
        Assert.Equal(baseline.ContentHash, imported.ContentHash);

        using var auditScope = factory.Services.CreateScope();
        var auditDatabase = auditScope.ServiceProvider.GetRequiredService<McopDbContext>();
        var auditPayloads = await auditDatabase.AuditEvents.AsNoTracking()
            .Where(item => item.EventType.StartsWith("Configuration"))
            .Select(item => item.PayloadJson)
            .ToListAsync();
        Assert.NotEmpty(auditPayloads);
        Assert.All(auditPayloads, payload =>
        {
            Assert.DoesNotContain("must-never-leak", payload, StringComparison.Ordinal);
            Assert.DoesNotContain("\"encryptedPayload\"", payload, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"properties\"", payload, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task ControlledRestore_FailsClosedCompensatesRetriesAndIsIdempotent()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await SeedConditionalAccessAsync(factory);
        await SetModeAsync(client, csrf, "change");

        var desired = await CaptureAsync(client, csrf, "current");
        var baseline = await CreateBaselineAsync(client, csrf, desired.Id);
        baseline = await ApproveBaselineAsync(client, csrf, baseline);
        var current = await CaptureAsync(client, csrf, "configurationDrift");
        var drift = await EvaluateAsync(client, csrf, baseline.Id, current.Id);
        var preview = await PreviewAsync(client, csrf, drift.Id);

        using (var wrong = Request(
                   HttpMethod.Post,
                   "/api/v1/configuration/recovery/runs",
                   csrf,
                   new
                   {
                       previewId = preview.Id,
                       fingerprint = preview.Fingerprint,
                       confirmationText = "WRONG",
                       scenario = "standard",
                       idempotencyKey = "configuration-wrong-confirmation"
                   }))
        using (var response = await client.SendAsync(wrong))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal("configuration.confirmationMismatch", problem.GetProperty("code").GetString());
        }

        var failed = await PostAsync<ConfigurationRecoveryRunDto>(
            client,
            csrf,
            "/api/v1/configuration/recovery/runs",
            new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmationText = preview.ConfirmationText,
                scenario = "canaryFailure",
                idempotencyKey = "configuration-canary-failure-0001"
            },
            HttpStatusCode.Accepted);
        Assert.Equal("failed", failed.Status);
        Assert.Equal("compensated", failed.Stage);
        Assert.Equal("configuration.canaryValidationFailed", failed.FailureCode);
        Assert.Equal("passed", failed.Steps.Single(item => item.Code == "compensation").Result);
        Assert.Equal("disabled", await CurrentPolicyStateAsync(factory));

        var repeated = await PostAsync<ConfigurationRecoveryRunDto>(
            client,
            csrf,
            "/api/v1/configuration/recovery/runs",
            new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmationText = preview.ConfirmationText,
                scenario = "canaryFailure",
                idempotencyKey = "configuration-canary-failure-0001"
            },
            HttpStatusCode.Accepted);
        Assert.Equal(failed.Id, repeated.Id);

        var retried = await PostAsync<ConfigurationRecoveryRunDto>(
            client,
            csrf,
            $"/api/v1/configuration/recovery/runs/{failed.Id:D}/retry",
            new
            {
                rowVersion = failed.RowVersion,
                reason = "Retry after verified mock canary compensation."
            });
        Assert.Equal("succeeded", retried.Status);
        Assert.Equal(2, retried.Attempt);
        Assert.Equal(failed.Id, retried.RetryOfRunId);
        Assert.NotNull(retried.ResultSnapshotId);
        Assert.Equal("enabled", await CurrentPolicyStateAsync(factory));
        Assert.Equal(64, retried.ReportHash?.Length);
    }

    [Fact]
    public async Task CanaryCheckpoint_SurvivesRestartAndCancellationRestoresBeforeState()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"mcop-config-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "mcop.db");
        var keyPath = Path.Combine(directory, "data-protection.key");
        await File.WriteAllTextAsync(
            keyPath,
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        try
        {
            Guid waitingRunId;
            long waitingRowVersion;
            using (var first = new McopWebApplicationFactory(
                       "healthy",
                       databasePath,
                       dataProtectionKeyFile: keyPath))
            using (var client = Client(first))
            {
                var csrf = await SessionAsync(client);
                await SeedConditionalAccessAsync(first);
                await SetModeAsync(client, csrf, "change");
                var desired = await CaptureAsync(client, csrf, "current");
                var baseline = await CreateBaselineAsync(client, csrf, desired.Id);
                baseline = await ApproveBaselineAsync(client, csrf, baseline);
                var current = await CaptureAsync(client, csrf, "configurationDrift");
                var drift = await EvaluateAsync(client, csrf, baseline.Id, current.Id);
                var preview = await PreviewAsync(client, csrf, drift.Id);
                var waiting = await PostAsync<ConfigurationRecoveryRunDto>(
                    client,
                    csrf,
                    "/api/v1/configuration/recovery/runs",
                    new
                    {
                        previewId = preview.Id,
                        fingerprint = preview.Fingerprint,
                        confirmationText = preview.ConfirmationText,
                        scenario = "pauseAfterCanary",
                        idempotencyKey = "configuration-persisted-canary-0001"
                    },
                    HttpStatusCode.Accepted);
                Assert.Equal("waiting", waiting.Status);
                Assert.Equal("canaryValidated", waiting.Stage);
                waitingRunId = waiting.Id;
                waitingRowVersion = waiting.RowVersion;
            }

            using (var second = new McopWebApplicationFactory(
                       "healthy",
                       databasePath,
                       dataProtectionKeyFile: keyPath))
            using (var client = Client(second))
            {
                var csrf = await SessionAsync(client);
                await SetModeAsync(client, csrf, "change");
                var overview = await client.GetFromJsonAsync<ConfigurationRecoverySnapshotDto>(
                    "/api/v1/configuration/recovery",
                    JsonOptions);
                var persisted = overview!.RecoveryRuns.Single(item => item.Id == waitingRunId);
                Assert.Equal("waiting", persisted.Status);
                Assert.Equal(waitingRowVersion, persisted.RowVersion);

                var cancelled = await PostAsync<ConfigurationRecoveryRunDto>(
                    client,
                    csrf,
                    $"/api/v1/configuration/recovery/runs/{waitingRunId:D}/cancel",
                    new
                    {
                        rowVersion = persisted.RowVersion,
                        reason = "Cancel at persisted safe canary checkpoint."
                    });
                Assert.Equal("cancelled", cancelled.Status);
                Assert.Equal("passed", cancelled.Steps.Single(item => item.Code == "compensation").Result);
                Assert.Equal("disabled", await CurrentPolicyStateAsync(second));
            }
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RecoveryPlaybooks_AreSequentialAuditedAndContainNoExecutor()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await SetModeAsync(client, csrf, "change");

        var overview = await client.GetFromJsonAsync<ConfigurationRecoverySnapshotDto>(
            "/api/v1/configuration/recovery",
            JsonOptions);
        Assert.Equal(3, overview!.Playbooks.Count);
        Assert.All(overview.Playbooks, playbook => Assert.False(playbook.ExecutesProviderWrites));

        var run = await PostAsync<RecoveryPlaybookRunDto>(
            client,
            csrf,
            "/api/v1/recovery/playbook-runs",
            new
            {
                playbookCode = McopConstants.PlatformRestorePlaybookCode,
                rtoMinutes = 60,
                rpoMinutes = 15
            },
            HttpStatusCode.Created);
        Assert.Equal("running", run.Status);

        using (var outOfOrder = Request(
                   HttpMethod.Put,
                   $"/api/v1/recovery/playbook-runs/{run.Id:D}/checkpoint",
                   csrf,
                   new
                   {
                       stepCode = "health",
                       result = "passed",
                       evidenceReference = "run:out-of-order",
                       note = "This must be rejected server-side.",
                       rowVersion = run.RowVersion
                   }))
        using (var response = await client.SendAsync(outOfOrder))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }

        foreach (var step in run.Steps)
        {
            run = await PutAsync<RecoveryPlaybookRunDto>(
                client,
                csrf,
                $"/api/v1/recovery/playbook-runs/{run.Id:D}/checkpoint",
                new
                {
                    stepCode = step.Code,
                    result = "passed",
                    evidenceReference = $"run:{run.Id:D}:{step.Code}",
                    note = "Checkpoint uitgevoerd met fictieve, niet-gevoelige acceptance-evidence.",
                    actualRecoveryMinutes = step.Code == "report" ? 42 : (int?)null,
                    rowVersion = run.RowVersion
                });
        }
        Assert.Equal("succeeded", run.Status);
        Assert.Equal("passedWithinRto", run.Result);
        Assert.Equal(64, run.ReportHash?.Length);
        Assert.All(run.Steps, step => Assert.Equal("succeeded", step.Status));
    }

    [Fact]
    public async Task ConfigurationArtifacts_AreTenantIsolatedServerSide()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = Client(factory);
        var csrf = await SessionAsync(client);
        await SetModeAsync(client, csrf, "change");
        var foreignTenantId = Guid.NewGuid();
        var foreignSnapshotId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            database.Tenants.Add(new Tenant
            {
                Id = foreignTenantId,
                ExternalTenantId = "configuration-other.example",
                DisplayName = "Other configuration tenant",
                PrimaryDomain = "configuration-other.example",
                Environment = "test",
                Mode = "change",
                Cloud = "public",
                CreatedAt = DateTimeOffset.UtcNow,
                ConcurrencyVersion = 1
            });
            database.ConfigurationSnapshots.Add(new ConfigurationSnapshot
            {
                Id = foreignSnapshotId,
                TenantId = foreignTenantId,
                CapturedBy = McopConstants.MockActorId,
                ProfileCode = "identity-access",
                ProviderCode = McopConstants.GraphProviderCode,
                SchemaVersion = "mcop.configurationSnapshot.v1",
                SourceMode = "current",
                Status = "complete",
                EncryptedPayload = RandomNumberGenerator.GetBytes(96),
                KeyId = "foreign-test-key",
                ContentHash = new string('a', 64),
                ContentSize = 64,
                ItemCount = 1,
                RestoreSupport = "mockControlled",
                ProviderState = "connected",
                CorrelationId = "foreign-configuration-snapshot",
                CapturedAt = DateTimeOffset.UtcNow,
                FreshUntil = DateTimeOffset.UtcNow.AddMinutes(30),
                RetainUntil = DateTimeOffset.UtcNow.AddDays(30)
            });
            await database.SaveChangesAsync();
        }

        using var request = Request(
            HttpMethod.Post,
            "/api/v1/configuration/baselines",
            csrf,
            new
            {
                snapshotId = foreignSnapshotId,
                name = "Cross tenant baseline must fail",
                reviewAt = DateTimeOffset.UtcNow.AddDays(30)
            });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        var overview = await client.GetFromJsonAsync<ConfigurationRecoverySnapshotDto>(
            "/api/v1/configuration/recovery",
            JsonOptions);
        Assert.NotNull(overview);
        Assert.DoesNotContain(overview.Snapshots, item => item.Id == foreignSnapshotId);
    }

    private static HttpClient Client(McopWebApplicationFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

    private static async Task<string> SessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task SetModeAsync(HttpClient client, string csrf, string mode)
    {
        _ = await PutAsync<JsonElement>(
            client,
            csrf,
            "/api/v1/context/mode",
            new
            {
                mode,
                reason = "Configuration and Recovery integration acceptance."
            });
    }

    private static async Task SeedConditionalAccessAsync(McopWebApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        if (await database.ManagedObjects.AnyAsync(item =>
                item.TenantId == McopConstants.MockTenantId
                && item.ExternalId == "config-ca-policy-001"))
        {
            return;
        }
        var now = DateTimeOffset.UtcNow;
        database.ManagedObjects.Add(new ManagedObject
        {
            Id = DeterministicGuid.Create("mcop:configuration-test:ca-policy-001"),
            TenantId = McopConstants.MockTenantId,
            ProviderCode = McopConstants.GraphProviderCode,
            ExternalId = "config-ca-policy-001",
            ObjectType = "identity.conditionalAccessPolicy",
            DisplayName = "Require resilient MFA",
            CanonicalName = "Require resilient MFA",
            Status = "active",
            SourceOfAuthority = "microsoftGraph",
            Risk = "low",
            Health = "healthy",
            AccountEnabled = true,
            IsPrivileged = true,
            PropertiesJson = JsonSerializer.Serialize(new
            {
                state = "enabled",
                createdDateTime = now.AddDays(-100),
                modifiedDateTime = now.AddMinutes(-5),
                conditions = new
                {
                    users = new
                    {
                        includeRoles = new[] { "role-global-admin" },
                        excludeUsers = new[] { "emergency-access" }
                    }
                },
                grantControls = new { builtInControls = new[] { "mfa" } },
                secretText = "must-never-leak"
            }, JsonOptions),
            ProviderVersion = 1,
            InventoryVersion = 1,
            CollectionMethod = "configuration-acceptance-fixture",
            CoverageJson = "{}",
            CollectedAt = now,
            FreshUntil = now.AddMinutes(30)
        });
        await database.SaveChangesAsync();
    }

    private static async Task<ConfigurationSnapshotMetadataDto> CaptureAsync(
        HttpClient client,
        string csrf,
        string scenario) =>
        await PostAsync<ConfigurationSnapshotMetadataDto>(
            client,
            csrf,
            "/api/v1/configuration/snapshots",
            new
            {
                profileCode = "identity-access",
                scenario,
                retainUntil = DateTimeOffset.UtcNow.AddDays(90)
            },
            HttpStatusCode.Created);

    private static async Task<ConfigurationBaselineDto> CreateBaselineAsync(
        HttpClient client,
        string csrf,
        Guid snapshotId) =>
        await PostAsync<ConfigurationBaselineDto>(
            client,
            csrf,
            "/api/v1/configuration/baselines",
            new
            {
                snapshotId,
                name = "Identity access production baseline",
                reviewAt = DateTimeOffset.UtcNow.AddDays(30)
            },
            HttpStatusCode.Created);

    private static async Task<ConfigurationBaselineDto> ApproveBaselineAsync(
        HttpClient client,
        string csrf,
        ConfigurationBaselineDto baseline) =>
        await PutAsync<ConfigurationBaselineDto>(
            client,
            csrf,
            $"/api/v1/configuration/baselines/{baseline.Id:D}/approval",
            new
            {
                reason = "Approved after provider, impact and emergency-access review.",
                rowVersion = baseline.RowVersion
            });

    private static async Task<ConfigurationDriftDto> EvaluateAsync(
        HttpClient client,
        string csrf,
        Guid baselineId,
        Guid currentSnapshotId) =>
        await PostAsync<ConfigurationDriftDto>(
            client,
            csrf,
            "/api/v1/configuration/drifts",
            new { baselineId, currentSnapshotId },
            HttpStatusCode.Created);

    private static async Task<ConfigurationRecoveryPreviewDto> PreviewAsync(
        HttpClient client,
        string csrf,
        Guid driftId) =>
        await PostAsync<ConfigurationRecoveryPreviewDto>(
            client,
            csrf,
            "/api/v1/configuration/recovery/previews",
            new { driftId, canaryPercent = 25 },
            HttpStatusCode.Created);

    private static async Task<string?> CurrentPolicyStateAsync(
        McopWebApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var item = await database.ManagedObjects.AsNoTracking().SingleAsync(
            value => value.TenantId == McopConstants.MockTenantId
                && value.ExternalId == "config-ca-policy-001");
        using var document = JsonDocument.Parse(item.PropertiesJson);
        return document.RootElement.GetProperty("state").GetString();
    }

    private static HttpRequestMessage Request(
        HttpMethod method,
        string path,
        string csrf,
        object body)
    {
        var request = new HttpRequestMessage(method, path)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        return request;
    }

    private static async Task<T> PostAsync<T>(
        HttpClient client,
        string csrf,
        string path,
        object body,
        HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var request = Request(HttpMethod.Post, path, csrf, body);
        using var response = await client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>(JsonOptions))!;
    }

    private static async Task<T> PutAsync<T>(
        HttpClient client,
        string csrf,
        string path,
        object body)
    {
        using var request = Request(HttpMethod.Put, path, csrf, body);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(JsonOptions))!;
    }
}
