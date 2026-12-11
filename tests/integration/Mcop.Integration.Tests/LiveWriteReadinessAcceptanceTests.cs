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

public sealed class LiveWriteReadinessAcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task AuditorCannotReadWriteAuthorizationMetadata()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        await LoadSessionAsync(client);
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var auditorId = Guid.NewGuid();
        database.PlatformUsers.Add(new PlatformUser
        {
            Id = auditorId,
            TenantId = McopConstants.MockTenantId,
            DisplayName = "Fictional Readiness Auditor",
            Email = "readiness-auditor@northwind.example",
            DirectoryExternalId = "mock-readiness-auditor",
            RolesJson = JsonSerializer.Serialize(
                new[] { McopConstants.AuditorRole },
                JsonOptions)
        });
        await database.SaveChangesAsync();
        var actorScope = scope.ServiceProvider.GetRequiredService<IActorContextScope>();
        var service = scope.ServiceProvider.GetRequiredService<IWriteReadinessService>();
        using (actorScope.Push(new ActorContext(
                   auditorId,
                   "mock-readiness-auditor",
                   "Fictional Readiness Auditor",
                   "readiness-auditor@northwind.example",
                   [McopConstants.AuditorRole])))
        {
            var forbidden = await Assert.ThrowsAsync<McopProblemException>(
                () => service.GetAsync(CancellationToken.None));
            Assert.Equal("authorization.role", forbidden.Code);
        }
    }

    [Fact]
    public async Task MissingOrWrongTenantControl_FailsClosedWithoutChangingModeOrPermissions()
    {
        var directory = CreateTemporaryDirectory();
        var controlPath = Path.Combine(directory, "live-write-control.json");
        try
        {
            await File.WriteAllTextAsync(
                controlPath,
                SerializeControl(
                    "staged",
                    Guid.NewGuid().ToString("D"),
                    readOnly: true,
                    writesAuthorized: false,
                    null,
                    null,
                    []));
            using var factory = Factory(controlPath);
            using var client = factory.CreateClient();
            var csrf = await LoadSessionAsync(client);
            var target = await PrepareTargetAsync(factory, "MCOP-E2E-WrongTenant");
            await SetModeAsync(client, csrf, "planning");

            var readiness = await client.GetFromJsonAsync<WriteReadinessDto>(
                "/api/v1/write-readiness",
                JsonOptions);
            Assert.NotNull(readiness);
            Assert.Equal("blocked", readiness.Status);
            Assert.False(readiness.TenantMatches);
            Assert.DoesNotContain(readiness.Authorizations, _ => true);

            using var preview = PreviewRequest(target.Id, csrf);
            var response = await client.SendAsync(preview);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal("liveWrite.tenantMismatch", problem.GetProperty("code").GetString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ExactAllowlistModeCapabilityWindowAndBeforeHash_AreAllRequired()
    {
        var directory = CreateTemporaryDirectory();
        var controlPath = Path.Combine(directory, "live-write-control.json");
        try
        {
            await File.WriteAllTextAsync(
                controlPath,
                SerializeControl("template", null, true, false, null, null, []));
            using var factory = Factory(controlPath);
            using var client = factory.CreateClient();
            var csrf = await LoadSessionAsync(client);
            var session = await client.GetFromJsonAsync<SessionContextDto>(
                "/api/v1/session",
                JsonOptions);
            Assert.NotNull(session);
            var target = await PrepareTargetAsync(factory, "MCOP-E2E-AllowlistedUser");
            var other = await PrepareTargetAsync(factory, "MCOP-E2E-NotAllowlistedUser", target.Id);
            var allowlist = new[]
            {
                new AllowlistEntry(
                    McopConstants.DisableUserActionCode,
                    target.ObjectType,
                    target.ExternalId,
                    target.DisplayName,
                    null)
            };
            await File.WriteAllTextAsync(
                controlPath,
                SerializeControl(
                    "staged",
                    session.Context.ExternalTenantId,
                    readOnly: true,
                    writesAuthorized: false,
                    null,
                    null,
                    allowlist));
            await SetModeAsync(client, csrf, "planning");

            using (var deniedPreview = PreviewRequest(other.Id, csrf))
            {
                var denied = await client.SendAsync(deniedPreview);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                var problem = await denied.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
                Assert.Equal("liveWrite.targetNotAllowlisted", problem.GetProperty("code").GetString());
            }

            ActionPreviewDto preview;
            using (var allowedPreview = PreviewRequest(target.Id, csrf))
            {
                var previewResponse = await client.SendAsync(allowedPreview);
                previewResponse.EnsureSuccessStatusCode();
                preview = (await previewResponse.Content.ReadFromJsonAsync<ActionPreviewDto>(
                    JsonOptions))!;
            }

            Assert.Matches("^[a-f0-9]{64}$", preview.BeforeStateHash);
            var planning = await client.GetFromJsonAsync<WriteReadinessDto>(
                "/api/v1/write-readiness",
                JsonOptions);
            Assert.NotNull(planning);
            Assert.Equal("planning", planning.Status);
            Assert.Single(planning.Authorizations);
            Assert.False(planning.Authorizations[0].BeforeStateHashConfigured);
            Assert.DoesNotContain(target.ExternalId, JsonSerializer.Serialize(planning, JsonOptions));

            var now = DateTimeOffset.UtcNow;
            await File.WriteAllTextAsync(
                controlPath,
                SerializeControl(
                    "approved",
                    session.Context.ExternalTenantId,
                    readOnly: false,
                    writesAuthorized: true,
                    now.AddMinutes(-1),
                    now.AddMinutes(15),
                    [allowlist[0] with { ExpectedBeforeHash = new string('0', 64) }]));
            await SetModeAsync(client, csrf, "change");

            using (var mismatchedExecute = ExecuteRequest(preview, csrf))
            {
                var mismatch = await client.SendAsync(mismatchedExecute);
                Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
                var problem = await mismatch.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
                Assert.Equal("liveWrite.beforeStateMismatch", problem.GetProperty("code").GetString());
            }

            await File.WriteAllTextAsync(
                controlPath,
                SerializeControl(
                    "approved",
                    session.Context.ExternalTenantId,
                    readOnly: false,
                    writesAuthorized: true,
                    now.AddMinutes(-1),
                    now.AddMinutes(15),
                    [allowlist[0] with { ExpectedBeforeHash = preview.BeforeStateHash }]));

            var ready = await client.GetFromJsonAsync<WriteReadinessDto>(
                "/api/v1/write-readiness",
                JsonOptions);
            Assert.NotNull(ready);
            Assert.Equal("ready", ready.Status);
            Assert.All(ready.Checks, check => Assert.NotEqual("blocked", check.Status));
            Assert.True(ready.Authorizations[0].BeforeStateHashConfigured);

            using var execute = ExecuteRequest(preview, csrf);
            var executeResponse = await client.SendAsync(execute);
            Assert.Equal(HttpStatusCode.Accepted, executeResponse.StatusCode);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static McopWebApplicationFactory Factory(string controlPath) =>
        new(
            "healthy",
            configurationOverrides: new Dictionary<string, string?>
            {
                ["MCOP_LIVE_WRITE_CONTROL_FILE"] = controlPath
            });

    private static async Task<string> LoadSessionAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task SetModeAsync(
        HttpClient client,
        string csrf,
        string mode)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
        {
            Content = JsonContent.Create(new OperatingModeRequest(
                mode,
                mode == "change" ? "Gecontroleerde live-write readiness integrationtest" : null))
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        (await client.SendAsync(request)).EnsureSuccessStatusCode();
    }

    private static HttpRequestMessage PreviewRequest(Guid targetId, string csrf)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/actions/preview")
        {
            Content = JsonContent.Create(new ActionPreviewRequest(
                McopConstants.DisableUserActionCode,
                McopConstants.DisableUserActionVersion,
                [targetId],
                new Dictionary<string, JsonElement>
                {
                    ["reason"] = JsonSerializer.SerializeToElement(
                        "Gecontroleerde live-write readiness integrationtest")
                }))
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        return request;
    }

    private static HttpRequestMessage ExecuteRequest(
        ActionPreviewDto preview,
        string csrf)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action-runs")
        {
            Content = JsonContent.Create(new ActionRunCreate(
                preview.Id,
                preview.Fingerprint,
                new Dictionary<string, JsonElement>
                {
                    ["confirmed"] = JsonSerializer.SerializeToElement(true)
                }))
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Headers.Add("Idempotency-Key", $"live-write-{Guid.NewGuid():N}");
        return request;
    }

    private static async Task<ManagedObject> PrepareTargetAsync(
        McopWebApplicationFactory factory,
        string name,
        Guid? excludedId = null)
    {
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var target = await database.ManagedObjects
            .Where(item => item.TenantId == McopConstants.MockTenantId
                && item.ObjectType == "identity.user"
                && (!excludedId.HasValue || item.Id != excludedId.Value))
            .OrderBy(item => item.Id)
            .FirstAsync();
        target.DisplayName = name;
        target.CanonicalName = $"{name}@northwind.example";
        await database.SaveChangesAsync();
        return target;
    }

    private static string SerializeControl(
        string status,
        string? tenantId,
        bool readOnly,
        bool writesAuthorized,
        DateTimeOffset? startsAt,
        DateTimeOffset? endsAt,
        IReadOnlyList<AllowlistEntry> allowlist) =>
        JsonSerializer.Serialize(
            new
            {
                schemaVersion = 1,
                status,
                tenantId,
                publicOrigin = (string?)null,
                operatorUpn = (string?)null,
                approverUpn = (string?)null,
                testObjectPrefix = "MCOP-E2E-",
                readOnly,
                writesAuthorized,
                azureSubscriptionId = (string?)null,
                azureResourceGroup = "MCOP-E2E-RG",
                protectedObjectIds = Array.Empty<string>(),
                writeWindow = startsAt is null || endsAt is null
                    ? null
                    : new { startsAt, endsAt },
                writeAllowlist = allowlist
            },
            JsonOptions);

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"mcop-live-write-readiness-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed record AllowlistEntry(
        string ActionCode,
        string TargetType,
        string TargetId,
        string TargetName,
        string? ExpectedBeforeHash);
}
