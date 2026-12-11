using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class M3AcceptanceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task UserAndGroupInventory_FullDeltaTombstonesAndRelationships_AreDistinctAndPersistent()
    {
        using var factory = new McopWebApplicationFactory("delta-add-update-delete");
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAsync(client);

        var groupFull = await StartRunAsync(client, csrf, "groups", "full");
        var groupResult = await WaitForRunAsync(client, groupFull.Id, "succeeded");
        Assert.True(groupResult.Counts.GetValueOrDefault("upserted") >= 6);

        var groups = await client.GetFromJsonAsync<ObjectCollectionDto>(
            "/api/v1/groups?q=Cloud&pageSize=10",
            JsonOptions);
        var cloudOperations = Assert.Single(groups!.Items, item => item.DisplayName == "Cloud Operations");
        var detail = await client.GetFromJsonAsync<IdentityObjectDetailDto>(
            $"/api/v1/identity/objects/{cloudOperations.Id:D}",
            JsonOptions);
        Assert.Contains(detail!.Relationships, item =>
            item.RelationshipType == "HAS_MEMBER" && item.ProjectionType == "direct");
        Assert.Contains(detail.Actions, item => item.Code == McopConstants.AddGroupMemberActionCode);

        var nested = (await client.GetFromJsonAsync<ObjectCollectionDto>(
            "/api/v1/groups?q=Nested%20Access%20Portfolio&pageSize=10",
            JsonOptions))!.Items.Single();
        var nestedDetail = await client.GetFromJsonAsync<IdentityObjectDetailDto>(
            $"/api/v1/identity/objects/{nested.Id:D}",
            JsonOptions);
        Assert.Contains(nestedDetail!.Relationships, item => item.ProjectionType == "direct");
        Assert.Contains(nestedDetail.Relationships, item => item.ProjectionType == "transitive");

        var firstDelta = await StartRunAsync(client, csrf, "users", "delta");
        await WaitForRunAsync(client, firstDelta.Id, "succeeded");
        var secondDelta = await StartRunAsync(client, csrf, "users", "delta");
        var deltaResult = await WaitForRunAsync(client, secondDelta.Id, "succeeded");
        Assert.Equal(1, deltaResult.Counts.GetValueOrDefault("deltaCursorUpdated"));

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.NotNull(await database.ManagedObjects.SingleOrDefaultAsync(item =>
            item.TenantId == McopConstants.MockTenantId && item.ExternalId == "mock-delta-added-user"));
        Assert.Contains(
            await database.ManagedObjects.Where(item => item.TenantId == McopConstants.MockTenantId).ToListAsync(),
            item => item.ObjectType == "identity.user" && item.DeletedAt is not null);
    }

    [Fact]
    public async Task SevenDotNetIdentityActions_AndLegacyDisable_RunThroughOnePersistedPipeline()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAndSetChangeAsync(client);
        var mila = await FindAsync(client, "/api/v1/users?q=Mila%20Jansen", "Mila Jansen");
        var disabled = await FindAsync(client, "/api/v1/users?q=mock-user-004", null);
        var group = await FindAsync(client, "/api/v1/groups?q=Cloud%20Operations", "Cloud Operations");

        var enable = await ExecuteAsync(
            client,
            csrf,
            McopConstants.EnableUserActionCode,
            disabled.Id,
            new { reason = "Goedgekeurd herstel van de aanmelding" });
        Assert.Equal("succeeded", enable.Status);

        var revoke = await ExecuteAsync(
            client,
            csrf,
            McopConstants.RevokeSessionsActionCode,
            mila.Id,
            new { reason = "Beveiligingsverzoek voor actieve sessies" });
        Assert.Equal("pendingExternal", revoke.Status);
        Assert.Equal("pendingExternal", JsonString(revoke.Validation, "state"));

        var location = await ExecuteAsync(
            client,
            csrf,
            McopConstants.SetUsageLocationActionCode,
            mila.Id,
            new { reason = "Correctie volgens HR-bronrecord", usageLocation = "NL" });
        Assert.Equal("succeeded", location.Status);

        var profile = await ExecuteAsync(
            client,
            csrf,
            McopConstants.UpdateUserProfileActionCode,
            mila.Id,
            new
            {
                reason = "Goedgekeurde profielcorrectie uit HR",
                department = "Platform Engineering",
                jobTitle = "Senior Cloud Specialist",
                officeLocation = "Brussels",
                managerObjectId = disabled.Id
            });
        Assert.Equal("succeeded", profile.Status);

        var add = await ExecuteAsync(
            client,
            csrf,
            McopConstants.AddGroupMemberActionCode,
            group.Id,
            new { reason = "Goedgekeurde directe toegangstoekenning", memberObjectId = mila.Id });
        Assert.Equal("succeeded", add.Status);

        var remove = await ExecuteAsync(
            client,
            csrf,
            McopConstants.RemoveGroupMemberActionCode,
            group.Id,
            new { reason = "Goedgekeurde directe toegangsintrekking", memberObjectId = mila.Id },
            group.DisplayName);
        Assert.Equal("succeeded", remove.Status);

        var refresh = await ExecuteAsync(
            client,
            csrf,
            McopConstants.RefreshObjectActionCode,
            group.Id,
            new { },
            confirmationRequired: false);
        Assert.Equal("succeeded", refresh.Status);
        Assert.Equal("noOp", refresh.TargetResults.Single().Status);

        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        var actionCodes = await database.ChangeRecords
            .Where(item => item.TenantId == McopConstants.MockTenantId)
            .Select(item => item.ActionCode)
            .ToListAsync();
        Assert.Contains(McopConstants.EnableUserActionCode, actionCodes);
        Assert.Contains(McopConstants.RevokeSessionsActionCode, actionCodes);
        Assert.Contains(McopConstants.SetUsageLocationActionCode, actionCodes);
        Assert.Contains(McopConstants.UpdateUserProfileActionCode, actionCodes);
        Assert.Contains(McopConstants.AddGroupMemberActionCode, actionCodes);
        Assert.Contains(McopConstants.RemoveGroupMemberActionCode, actionCodes);
        Assert.Contains(McopConstants.RefreshObjectActionCode, actionCodes);
        Assert.All(
            await database.Jobs.Where(item => item.JobType == "dotnetProviderOperation").ToListAsync(),
            job => Assert.StartsWith("Graph.Identity.ACT-", job.OperationCode, StringComparison.Ordinal));
        Assert.Equal(
            disabled.Id,
            (await database.MockProviderUsers.SingleAsync(item => item.ObjectId == mila.Id)).ManagerObjectId);
    }

    [Fact]
    public async Task ReplicationDelay_UsesBoundedRereadEvidenceWithoutLeakingProviderState()
    {
        using var factory = new McopWebApplicationFactory("replication-delay");
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAndSetChangeAsync(client);
        var user = await FindAsync(client, "/api/v1/users?q=Mila%20Jansen", "Mila Jansen");

        var result = await ExecuteAsync(
            client,
            csrf,
            McopConstants.SetUsageLocationActionCode,
            user.Id,
            new { reason = "Replication-delay contractcontrole", usageLocation = "LU" });

        Assert.Equal("succeeded", result.Status);
        Assert.Equal(2, result.TargetResults.Single().ProviderRequestIds.Count);
        Assert.All(result.TargetResults.Single().ProviderRequestIds, value => Assert.StartsWith("mock-graph-", value, StringComparison.Ordinal));
        Assert.DoesNotContain("token", JsonSerializer.Serialize(result, JsonOptions), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SourceProtectionGroupTypeStaleIdempotencyAndDegradedGuardrails_FailClosed()
    {
        using var factory = new McopWebApplicationFactory();
        using var client = factory.CreateClient();
        var csrf = await LoadSessionAndSetChangeAsync(client);
        var hybrid = await FindAsync(client, "/api/v1/users?sourceOfAuthority=hybridOnPremises&pageSize=5", null);
        var unknown = await FindAsync(client, "/api/v1/users?sourceOfAuthority=unknown&pageSize=5", null);
        var protectedUser = await FindAsync(client, "/api/v1/users?q=Emergency%20Access%2001", "Emergency Access 01");
        var dynamicGroup = await FindAsync(client, "/api/v1/groups?q=Dynamic%20Belgium%20Users", "Dynamic Belgium Users");
        var readOnlyGroup = await FindAsync(client, "/api/v1/groups?q=Legacy%20Distribution", "Legacy Distribution");
        var member = await FindAsync(client, "/api/v1/users?q=Mila%20Jansen", "Mila Jansen");

        Assert.Equal("blocked", (await PreviewAsync(client, csrf, McopConstants.SetUsageLocationActionCode, hybrid.Id, new { reason = "Controle hybrid guardrail", usageLocation = "BE" })).Status);
        Assert.Equal("blocked", (await PreviewAsync(client, csrf, McopConstants.UpdateUserProfileActionCode, unknown.Id, new { reason = "Controle unknown guardrail", department = "Test" })).Status);
        Assert.Equal("blocked", (await PreviewAsync(client, csrf, McopConstants.RevokeSessionsActionCode, protectedUser.Id, new { reason = "Controle protected guardrail" })).Status);
        Assert.Equal("blocked", (await PreviewAsync(client, csrf, McopConstants.AddGroupMemberActionCode, dynamicGroup.Id, new { reason = "Controle dynamic group guardrail", memberObjectId = member.Id })).Status);
        Assert.Equal("blocked", (await PreviewAsync(client, csrf, McopConstants.AddGroupMemberActionCode, readOnlyGroup.Id, new { reason = "Controle readonly group guardrail", memberObjectId = member.Id })).Status);

        var preview = await PreviewAsync(
            client,
            csrf,
            McopConstants.SetUsageLocationActionCode,
            member.Id,
            new { reason = "Stale preview negative contract", usageLocation = "DE" });
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
            var provider = await database.MockProviderUsers.SingleAsync(item => item.ObjectId == member.Id);
            provider.Version++;
            provider.LastChangedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync();
        }

        var stale = await SendRunAsync(client, csrf, preview, Guid.NewGuid().ToString("N"), null);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var fresh = await PreviewAsync(
            client,
            csrf,
            McopConstants.SetUsageLocationActionCode,
            member.Id,
            new { reason = "Idempotency contract verification", usageLocation = "FR" });
        var key = Guid.NewGuid().ToString("N");
        var first = await SendRunAsync(client, csrf, fresh, key, null);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var second = await SendRunAsync(client, csrf, fresh, key, null);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        var firstRun = await first.Content.ReadFromJsonAsync<ActionRunDto>(JsonOptions);
        var secondRun = await second.Content.ReadFromJsonAsync<ActionRunDto>(JsonOptions);
        Assert.Equal(firstRun!.Id, secondRun!.Id);

        using var degradedFactory = new McopWebApplicationFactory("provider-unavailable");
        using var degradedClient = degradedFactory.CreateClient();
        var degradedCsrf = await LoadSessionAndSetChangeAsync(degradedClient);
        var cached = await degradedClient.GetAsync("/api/v1/users?q=Mila&pageSize=5");
        cached.EnsureSuccessStatusCode();
        var degradedUser = await FindAsync(degradedClient, "/api/v1/users?q=Mila%20Jansen", "Mila Jansen");
        using var degradedPreview = new HttpRequestMessage(HttpMethod.Post, "/api/v1/actions/preview")
        {
            Content = JsonContent.Create(new
            {
                actionCode = McopConstants.SetUsageLocationActionCode,
                actionVersion = 1,
                targetIds = new[] { degradedUser.Id },
                parameters = new { reason = "Degraded provider guardrail", usageLocation = "BE" }
            })
        };
        degradedPreview.Headers.Add("X-CSRF-Token", degradedCsrf);
        var degradedResponse = await degradedClient.SendAsync(degradedPreview);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, degradedResponse.StatusCode);
    }

    private static async Task<string> LoadSessionAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/session");
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("X-CSRF-Token").Single();
    }

    private static async Task<string> LoadSessionAndSetChangeAsync(HttpClient client)
    {
        var csrf = await LoadSessionAsync(client);
        using var mode = new HttpRequestMessage(HttpMethod.Put, "/api/v1/context/mode")
        {
            Content = JsonContent.Create(new { mode = "change", reason = "M3 integration acceptance" })
        };
        mode.Headers.Add("X-CSRF-Token", csrf);
        (await client.SendAsync(mode)).EnsureSuccessStatusCode();
        return csrf;
    }

    private static async Task<ManagedObjectSummaryDto> FindAsync(
        HttpClient client,
        string url,
        string? exactName)
    {
        var result = await client.GetFromJsonAsync<ObjectCollectionDto>(url, JsonOptions);
        Assert.NotNull(result);
        return exactName is null
            ? Assert.Single(result.Items.Take(1))
            : result.Items.Single(item => item.DisplayName == exactName);
    }

    private static async Task<ActionPreviewDto> PreviewAsync(
        HttpClient client,
        string csrf,
        string actionCode,
        Guid targetId,
        object parameters)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/actions/preview")
        {
            Content = JsonContent.Create(new { actionCode, actionVersion = 1, targetIds = new[] { targetId }, parameters })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ActionPreviewDto>(JsonOptions))!;
    }

    private static async Task<ActionRunDto> ExecuteAsync(
        HttpClient client,
        string csrf,
        string actionCode,
        Guid targetId,
        object parameters,
        string? strongText = null,
        bool confirmationRequired = true)
    {
        var preview = await PreviewAsync(client, csrf, actionCode, targetId, parameters);
        Assert.Equal("ready", preview.Status);
        using var response = await SendRunAsync(
            client,
            csrf,
            preview,
            Guid.NewGuid().ToString("N"),
            strongText,
            confirmationRequired);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = await response.Content.ReadFromJsonAsync<ActionRunDto>(JsonOptions);
        return await WaitForActionAsync(client, queued!.Id);
    }

    private static async Task<HttpResponseMessage> SendRunAsync(
        HttpClient client,
        string csrf,
        ActionPreviewDto preview,
        string key,
        string? strongText,
        bool confirmationRequired = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/action-runs")
        {
            Content = JsonContent.Create(new
            {
                previewId = preview.Id,
                fingerprint = preview.Fingerprint,
                confirmation = confirmationRequired
                    ? new { confirmed = true, confirmationText = strongText }
                    : (object)new { }
            })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static async Task<ActionRunDto> WaitForActionAsync(HttpClient client, Guid runId)
    {
        ActionRunDto? latest = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            latest = await client.GetFromJsonAsync<ActionRunDto>($"/api/v1/action-runs/{runId:D}", JsonOptions);
            if (latest!.Status is "succeeded" or "pendingExternal" or "failed")
            {
                return latest;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException($"Action {runId:D} bleef {latest?.Status ?? "onbekend"}.");
    }

    private static async Task<OperationReferenceDto> StartRunAsync(
        HttpClient client,
        string csrf,
        string scope,
        string mode)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sync-runs")
        {
            Content = JsonContent.Create(new { provider = "graph", mode, scope })
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OperationReferenceDto>(JsonOptions))!;
    }

    private static async Task<SyncRunDto> WaitForRunAsync(HttpClient client, Guid runId, string status)
    {
        SyncRunDto? latest = null;
        for (var attempt = 0; attempt < 150; attempt++)
        {
            latest = await client.GetFromJsonAsync<SyncRunDto>($"/api/v1/sync-runs/{runId:D}", JsonOptions);
            if (latest!.Status == status)
            {
                return latest;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException($"Sync {runId:D} bleef {latest?.Status ?? "onbekend"}.");
    }

    private static string? JsonString(IReadOnlyDictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out var value)
            ? value is JsonElement element ? element.GetString() : value?.ToString()
            : null;
}
