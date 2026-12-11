using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;

namespace Mcop.Infrastructure;

public sealed class GraphRestProviderAdapter(
    IGraphTokenProvider tokenProvider,
    IHttpClientFactory httpClientFactory,
    TimeSpan? reportDownloadTimeout = null) : ILicensingProviderAdapter
{
    private static readonly Uri GraphOrigin = new("https://graph.microsoft.com");
    private static readonly Uri GraphBatchUri = new(GraphOrigin, "/v1.0/$batch");

    /// <summary>Microsoft Graph accepteert maximaal twintig subrequests per JSON-batch.</summary>
    private const int GraphBatchSize = 20;

    /// <summary>Maximale paginagrootte voor directory-relaties; beperkt vervolgpagina's.</summary>
    private const string RelationshipPageSize = "$top=999";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> Microsoft365ServicePlans = new(
        [
            "TEAMS1",
            "SHAREPOINTSTANDARD",
            "SHAREPOINTENTERPRISE",
            "ONEDRIVESTANDARD",
            "ONEDRIVE_BASIC_P2",
            "ONEDRIVEENTERPRISE",
            "EXCHANGE_S_STANDARD",
            "EXCHANGE_S_ENTERPRISE"
        ],
        StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> IntuneServicePlans = new(
        ["INTUNE_A", "INTUNE_A_VL", "INTUNE_B", "INTUNE_SMBIZ"],
        StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan reportDownloadTimeout = reportDownloadTimeout is { } configuredTimeout
        && configuredTimeout > TimeSpan.Zero
            ? configuredTimeout
            : TimeSpan.FromSeconds(45);

    public ProviderDefinition Definition { get; } = new(
        McopConstants.GraphProviderCode,
        "Microsoft Graph",
        "v1.0-rest",
        true,
        true,
        false);

    public async Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken)
    {
        var observed = CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson);
        try
        {
            var token = await tokenProvider.AcquireAccessTokenAsync(
                context,
                ["Organization.Read.All", "User.Read.All"],
                cancellationToken);
            using var organization = await SendAsync(
                token,
                new Uri(GraphOrigin, "/v1.0/organization?$select=id,displayName"),
                cancellationToken);
            if (!organization.IsSuccessStatusCode)
            {
                return DiagnosticFailure(observed, organization);
            }

            using var users = await SendAsync(
                token,
                new Uri(GraphOrigin, "/v1.0/users?$top=1&$select=id,displayName,accountEnabled"),
                cancellationToken);
            if (!users.IsSuccessStatusCode)
            {
                return DiagnosticFailure(observed, users);
            }

            var permissions = DeserializeStringArray(context.Session?.GrantedScopesJson);
            var roles = DeserializeStringArray(context.Session?.ObservedRolesJson);
            var licenses = Array.Empty<string>();
            var diagnostics = new List<string>
            {
                "Graph organization, user-readpermission en v1.0-bereik zijn live gevalideerd."
            };
            if (permissions.Contains("RoleManagement.Read.Directory", StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var roleToken = await tokenProvider.AcquireAccessTokenAsync(
                        context,
                        ["RoleManagement.Read.Directory", "User.Read"],
                        cancellationToken);
                    using var me = await SendAsync(
                        roleToken,
                        new Uri(GraphOrigin, "/v1.0/me?$select=id"),
                        cancellationToken);
                    if (!me.IsSuccessStatusCode)
                    {
                        diagnostics.Add(
                            "De delegated actor kon niet voor role-evidence worden gevalideerd; rolgebonden capabilities blijven fail-closed.");
                    }
                    else
                    {
                        await using var meStream = await me.Content.ReadAsStreamAsync(cancellationToken);
                        using var meDocument = await JsonDocument.ParseAsync(
                            meStream,
                            cancellationToken: cancellationToken);
                        var principalId = meDocument.RootElement.TryGetProperty("id", out var idValue)
                            ? idValue.GetString()
                            : null;
                        if (!Guid.TryParse(principalId, out _))
                        {
                            diagnostics.Add(
                                "Graph gaf geen geldige actor-ID voor role-evidence; rolgebonden capabilities blijven fail-closed.");
                        }
                        else
                        {
                            var encodedFilter = Uri.EscapeDataString($"principalId eq '{principalId}'");
                            using var assignments = await SendAsync(
                                roleToken,
                                new Uri(
                                    GraphOrigin,
                                    $"/v1.0/roleManagement/directory/roleAssignments?$filter={encodedFilter}&$select=roleDefinitionId"),
                                cancellationToken);
                            using var definitions = await SendAsync(
                                roleToken,
                                new Uri(
                                    GraphOrigin,
                                    "/v1.0/roleManagement/directory/roleDefinitions?$select=id,displayName"),
                                cancellationToken);
                            if (assignments.IsSuccessStatusCode && definitions.IsSuccessStatusCode)
                            {
                                await using var assignmentsStream =
                                    await assignments.Content.ReadAsStreamAsync(cancellationToken);
                                using var assignmentsDocument = await JsonDocument.ParseAsync(
                                    assignmentsStream,
                                    cancellationToken: cancellationToken);
                                await using var definitionsStream =
                                    await definitions.Content.ReadAsStreamAsync(cancellationToken);
                                using var definitionsDocument = await JsonDocument.ParseAsync(
                                    definitionsStream,
                                    cancellationToken: cancellationToken);
                                roles = ObserveDirectDirectoryRoles(
                                    assignmentsDocument.RootElement,
                                    definitionsDocument.RootElement);
                                diagnostics.Add(
                                    $"{roles.Count} directe actieve Entra-rol(len) voor de delegated actor live gevalideerd.");
                            }
                            else
                            {
                                diagnostics.Add(
                                    "Graph role assignments of definitions leverden geen volledige evidence; rolgebonden capabilities blijven fail-closed.");
                            }
                        }
                    }
                }
                catch (ProviderAuthenticationException)
                {
                    diagnostics.Add(
                        "Graph role-evidence vereist opnieuw consent of aanmelden; rolgebonden capabilities blijven fail-closed.");
                }
                catch (HttpRequestException)
                {
                    diagnostics.Add(
                        "Graph role-evidence was niet bereikbaar; rolgebonden capabilities blijven fail-closed.");
                }
                catch (JsonException)
                {
                    diagnostics.Add(
                        "Graph role-evidence gaf een ongeldig contract; rolgebonden capabilities blijven fail-closed.");
                }
            }
            else
            {
                diagnostics.Add(
                    "RoleManagement.Read.Directory ontbreekt; rolgebonden capabilities blijven fail-closed.");
            }

            if (permissions.Contains("LicenseAssignment.Read.All", StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var licenseToken = await tokenProvider.AcquireAccessTokenAsync(
                        context,
                        ["LicenseAssignment.Read.All"],
                        cancellationToken);
                    using var subscribedSkus = await SendAsync(
                        licenseToken,
                        new Uri(
                            GraphOrigin,
                            "/v1.0/subscribedSkus?$select=skuPartNumber,capabilityStatus,servicePlans"),
                        cancellationToken);
                    if (subscribedSkus.IsSuccessStatusCode)
                    {
                        await using var stream = await subscribedSkus.Content.ReadAsStreamAsync(
                            cancellationToken);
                        using var document = await JsonDocument.ParseAsync(
                            stream,
                            cancellationToken: cancellationToken);
                        licenses = ObserveTenantLicenses(document.RootElement);
                        diagnostics.Add("Graph subscribedSkus is live gevalideerd voor licentie-evidence.");
                    }
                    else
                    {
                        diagnostics.Add(
                            "Graph subscribedSkus kon geen actuele licentie-evidence leveren; licentiegebonden capabilities blijven fail-closed.");
                    }
                }
                catch (ProviderAuthenticationException)
                {
                    diagnostics.Add(
                        "Graph subscribedSkus vereist opnieuw consent of aanmelden; licentiegebonden capabilities blijven fail-closed.");
                }
                catch (HttpRequestException)
                {
                    diagnostics.Add(
                        "Graph subscribedSkus was niet bereikbaar; licentiegebonden capabilities blijven fail-closed.");
                }
                catch (JsonException)
                {
                    diagnostics.Add(
                        "Graph subscribedSkus gaf een ongeldig contract; licentiegebonden capabilities blijven fail-closed.");
                }
            }
            else
            {
                diagnostics.Add(
                    "LicenseAssignment.Read.All ontbreekt; licentiegebonden capabilities blijven fail-closed.");
            }

            return new ProviderDiagnosticResult(
                "connected",
                Definition.Version,
                observed with
                {
                    GrantedPermissions = permissions,
                    DirectoryRoles = roles,
                    Licenses = licenses,
                    LiveWritesEnabled = observed.LiveWritesEnabled
                        && permissions.Any(permission => permission is
                            "User.EnableDisableAccount.All"
                            or "User.ReadUpdate.All"
                            or "User.RevokeSessions.All"
                            or "GroupMember.ReadWrite.All"
                            or "DeviceManagementManagedDevices.PrivilegedOperations.All")
                },
                diagnostics,
                DateTimeOffset.UtcNow);
        }
        catch (ProviderAuthenticationException exception)
        {
            return new ProviderDiagnosticResult(
                exception.ConnectionStatus,
                Definition.Version,
                observed with { LiveWritesEnabled = false },
                [$"{exception.Code}: {exception.SafeMessage}"],
                DateTimeOffset.UtcNow);
        }
    }

    private static string[] ObserveDirectDirectoryRoles(
        JsonElement assignmentsRoot,
        JsonElement definitionsRoot)
    {
        if (!assignmentsRoot.TryGetProperty("value", out var assignments)
            || assignments.ValueKind != JsonValueKind.Array
            || !definitionsRoot.TryGetProperty("value", out var definitions)
            || definitions.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var assignedDefinitionIds = assignments
            .EnumerateArray()
            .Select(item => item.TryGetProperty("roleDefinitionId", out var roleDefinitionId)
                ? roleDefinitionId.GetString()
                : null)
            .Where(id => Guid.TryParse(id, out _))
            .Select(id => id!)
            .Take(64)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return definitions
            .EnumerateArray()
            .Where(item =>
                item.TryGetProperty("id", out var id)
                && assignedDefinitionIds.Contains(id.GetString() ?? string.Empty))
            .Select(item => item.TryGetProperty("displayName", out var displayName)
                ? displayName.GetString()
                : null)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToArray();
    }

    private static string[] ObserveTenantLicenses(JsonElement root)
    {
        var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        foreach (var sku in value.EnumerateArray())
        {
            var status = sku.TryGetProperty("capabilityStatus", out var statusValue)
                ? statusValue.GetString()
                : null;
            if (!string.Equals(status, "Enabled", StringComparison.OrdinalIgnoreCase)
                || !sku.TryGetProperty("servicePlans", out var plans)
                || plans.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var servicePlanNames = plans
                .EnumerateArray()
                .Select(plan => plan.TryGetProperty("servicePlanName", out var name)
                    ? name.GetString()
                    : null)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (servicePlanNames.Overlaps(Microsoft365ServicePlans))
            {
                observed.Add("Microsoft 365");
            }

            if (servicePlanNames.Contains("AAD_PREMIUM"))
            {
                observed.Add("Microsoft Entra ID P1");
            }

            if (servicePlanNames.Contains("AAD_PREMIUM_P2"))
            {
                observed.Add("Microsoft Entra ID P1");
                observed.Add("Microsoft Entra ID P2");
            }

            if (servicePlanNames.Overlaps(IntuneServicePlans))
            {
                observed.Add("Microsoft Intune");
            }
        }

        return observed.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (McopConstants.DeviceInventoryScopes.Contains(request.Scope))
        {
            return await GetDeviceInventoryPageAsync(context, request, cancellationToken);
        }

        if (McopConstants.GraphCollaborationInventoryScopes.Contains(request.Scope))
        {
            return await GetCollaborationInventoryPageAsync(context, request, cancellationToken);
        }

        if (McopConstants.IdentityGovernanceInventoryScopes.Contains(request.Scope))
        {
            return await GetGovernanceInventoryPageAsync(context, request, cancellationToken);
        }

        if (McopConstants.GraphSecurityOperationsInventoryScopes.Contains(request.Scope))
        {
            return await GetGovernanceInventoryPageAsync(context, request, cancellationToken);
        }

        if (request.Scope is not (McopConstants.DefaultInventoryScope or McopConstants.GroupInventoryScope))
        {
            return Error(
                "unsupported",
                "inventory.scopeUnsupported",
                "Graph identity inventory ondersteunt alleen de users- en groups-scope.",
                false);
        }

        Uri requestUri;
        try
        {
            requestUri = ResolveRequestUri(request);
        }
        catch (InvalidOperationException)
        {
            return Error(
                "security",
                "inventory.cursorOriginInvalid",
                "De Graph paging- of delta-URL is niet toegestaan.",
                false);
        }

        try
        {
            var token = await tokenProvider.AcquireAccessTokenAsync(
                context,
                request.Scope == McopConstants.GroupInventoryScope
                    ? ["GroupMember.Read.All"]
                    : ["User.Read.All", "GroupMember.Read.All"],
                cancellationToken);
            using var response = await SendAsync(token, requestUri, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Gone)
            {
                return new ProviderInventoryPage(
                    [],
                    null,
                    null,
                    new NormalizedProviderError(
                        "provider",
                        "syncStateNotFound",
                        "Microsoft Graph vereist een gecontroleerde full resynchronisatie.",
                        false,
                        null,
                        McopConstants.GraphProviderCode,
                        RequestReference(response)),
                    true,
                    true);
            }

            if (!response.IsSuccessStatusCode)
            {
                return await ErrorFromResponseAsync(response, cancellationToken);
            }

            if (response.Content.Headers.ContentLength is > 10_000_000)
            {
                return Error(
                    "provider",
                    "provider.responseTooLarge",
                    "De Graph response overschrijdt de veilige paginalimiet.",
                    false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(
                stream,
                new JsonDocumentOptions { MaxDepth = 32 },
                cancellationToken);
            var root = document.RootElement;
            var mappedItems = root.GetProperty("value")
                .EnumerateArray()
                .Select(item => request.Scope == McopConstants.GroupInventoryScope ? MapGroup(item) : MapUser(item))
                .ToArray();
            var items = new List<ProviderInventoryObject>(mappedItems);
            var enrichPositions = new List<int>(mappedItems.Length);
            var enrichSources = new List<ProviderInventoryObject>(mappedItems.Length);
            for (var position = 0; position < mappedItems.Length; position++)
            {
                if (mappedItems[position].Removed)
                {
                    continue;
                }

                enrichPositions.Add(position);
                enrichSources.Add(mappedItems[position]);
            }

            var enriched = await EnrichRelationshipsAsync(token, enrichSources, cancellationToken);
            for (var position = 0; position < enrichPositions.Count; position++)
            {
                items[enrichPositions[position]] = enriched[position];
            }

            var next = root.TryGetProperty("@odata.nextLink", out var nextProperty)
                ? nextProperty.GetString()
                : null;
            var delta = root.TryGetProperty("@odata.deltaLink", out var deltaProperty)
                ? deltaProperty.GetString()
                : null;
            if (next is not null)
            {
                _ = ValidateGraphUri(next);
            }

            if (delta is not null)
            {
                _ = ValidateGraphUri(delta);
            }

            return new ProviderInventoryPage(
                items,
                next,
                delta,
                null,
                false,
                next is null && delta is not null);
        }
        catch (ProviderAuthenticationException exception)
        {
            return Error(
                "authentication",
                exception.Code,
                exception.SafeMessage,
                exception.ConnectionStatus == "reauthenticationRequired");
        }
        catch (HttpRequestException)
        {
            return Error(
                "provider",
                "providerUnavailable",
                "Microsoft Graph is niet bereikbaar.",
                true);
        }
    }

    private async Task<ProviderInventoryPage> GetDeviceInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Mode == "delta")
        {
            return Error(
                "unsupported",
                "inventory.deltaUnsupported",
                "Deze Devices-collectie gebruikt een volledige reconciliation; voor deze samengestelde Intune-bronnen is geen stabiel gezamenlijk deltacontract geregistreerd.",
                false);
        }

        Uri requestUri;
        try
        {
            requestUri = string.IsNullOrWhiteSpace(request.Continuation)
                ? DeviceInventoryUri(request.Scope)
                : ValidateGraphUri(request.Continuation);
        }
        catch (InvalidOperationException)
        {
            return Error(
                "security",
                "inventory.cursorOriginInvalid",
                "De Graph Devices paging-URL is niet toegestaan.",
                false);
        }

        try
        {
            var token = await tokenProvider.AcquireAccessTokenAsync(
                context,
                DeviceInventoryPermissions(request.Scope),
                cancellationToken);
            using var response = await SendAsync(token, requestUri, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return await ErrorFromResponseAsync(response, cancellationToken);
            }

            if (response.Content.Headers.ContentLength is > 10_000_000)
            {
                return Error(
                    "provider",
                    "provider.responseTooLarge",
                    "De Graph Devices response overschrijdt de veilige paginalimiet.",
                    false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(
                stream,
                new JsonDocumentOptions { MaxDepth = 32 },
                cancellationToken);
            var items = document.RootElement.GetProperty("value")
                .EnumerateArray()
                .Select(item => MapDeviceInventoryObject(request.Scope, item))
                .ToArray();
            var next = document.RootElement.TryGetProperty("@odata.nextLink", out var nextProperty)
                ? nextProperty.GetString()
                : null;
            if (next is not null)
            {
                _ = ValidateGraphUri(next);
            }

            return new ProviderInventoryPage(items, next, null, null, false, next is null);
        }
        catch (ProviderAuthenticationException exception)
        {
            return Error(
                "authentication",
                exception.Code,
                exception.SafeMessage,
                exception.ConnectionStatus == "reauthenticationRequired");
        }
        catch (HttpRequestException)
        {
            return Error(
                "provider",
                "providerUnavailable",
                "Microsoft Graph Devices is niet bereikbaar.",
                true);
        }
        catch (JsonException)
        {
            return Error(
                "provider",
                "provider.responseInvalid",
                "Microsoft Graph gaf geen geldig Devices-contract terug.",
                false);
        }
    }

    private async Task<ProviderInventoryPage> GetGovernanceInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Mode == "delta")
        {
            return Error(
                "unsupported",
                "inventory.deltaUnsupported",
                "Deze Graph governancecollectie ondersteunt full of scoped reconciliation, geen delta.",
                false);
        }

        Uri requestUri;
        try
        {
            requestUri = string.IsNullOrWhiteSpace(request.Continuation)
                ? GovernanceUri(request.Scope)
                : ValidateGraphUri(request.Continuation);
        }
        catch (InvalidOperationException)
        {
            return Error(
                "security",
                "inventory.cursorOriginInvalid",
                "De Graph paging-URL is niet toegestaan.",
                false);
        }

        try
        {
            var token = await tokenProvider.AcquireAccessTokenAsync(
                context,
                GovernancePermissions(request.Scope),
                cancellationToken);
            using var response = await SendAsync(token, requestUri, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return await ErrorFromResponseAsync(response, cancellationToken);
            }

            if (response.Content.Headers.ContentLength is > 10_000_000)
            {
                return Error(
                    "provider",
                    "provider.responseTooLarge",
                    "De Graph response overschrijdt de veilige paginalimiet.",
                    false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(
                stream,
                new JsonDocumentOptions { MaxDepth = 32 },
                cancellationToken);
            var items = document.RootElement.GetProperty("value")
                .EnumerateArray()
                .SelectMany(item => MapGovernanceItem(request.Scope, item))
                .ToArray();
            var next = document.RootElement.TryGetProperty("@odata.nextLink", out var nextProperty)
                ? nextProperty.GetString()
                : null;
            if (next is not null)
            {
                _ = ValidateGraphUri(next);
            }

            return new ProviderInventoryPage(items, next, null, null, false, next is null);
        }
        catch (ProviderAuthenticationException exception)
        {
            return Error(
                "authentication",
                exception.Code,
                exception.SafeMessage,
                exception.ConnectionStatus == "reauthenticationRequired");
        }
        catch (HttpRequestException)
        {
            return Error(
                "provider",
                "providerUnavailable",
                "Microsoft Graph is niet bereikbaar.",
                true);
        }
        catch (JsonException)
        {
            return Error(
                "provider",
                "provider.responseInvalid",
                "Microsoft Graph gaf geen geldig governancecontract terug.",
                false);
        }
    }

    private async Task<ProviderInventoryPage> GetCollaborationInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Mode == "delta")
        {
            return Error(
                "unsupported",
                "inventory.deltaUnsupported",
                "Collaborationmetadata gebruikt een volledige reconciliation; Graph biedt voor deze bronnen geen gezamenlijk deltacontract.",
                false);
        }

        if (request.Scope is McopConstants.SharePointInventoryScope
            or McopConstants.OneDriveInventoryScope)
        {
            return await GetCollaborationReportAsync(context, request.Scope, cancellationToken);
        }

        Uri requestUri;
        try
        {
            requestUri = string.IsNullOrWhiteSpace(request.Continuation)
                ? CollaborationGroupUri(request.Scope)
                : ValidateGraphUri(request.Continuation);
        }
        catch (InvalidOperationException)
        {
            return Error(
                "security",
                "inventory.cursorOriginInvalid",
                "De Graph Collaboration paging-URL is niet toegestaan.",
                false);
        }

        try
        {
            var token = await tokenProvider.AcquireAccessTokenAsync(
                context,
                CollaborationPermissions(request.Scope),
                cancellationToken);
            using var response = await SendAsync(token, requestUri, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return await ErrorFromResponseAsync(response, cancellationToken);
            }

            if (response.Content.Headers.ContentLength is > 10_000_000)
            {
                return Error(
                    "provider",
                    "provider.responseTooLarge",
                    "De Graph response overschrijdt de veilige paginalimiet.",
                    false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(
                stream,
                new JsonDocumentOptions { MaxDepth = 32 },
                cancellationToken);
            var groups = document.RootElement.GetProperty("value")
                .EnumerateArray()
                .Where(IsTeamBackedGroup)
                .ToArray();
            var items = request.Scope == McopConstants.TeamsInventoryScope
                ? await MapTeamsAsync(token, groups, cancellationToken)
                : await MapChannelsAsync(token, groups, cancellationToken);
            var next = document.RootElement.TryGetProperty("@odata.nextLink", out var nextProperty)
                ? nextProperty.GetString()
                : null;
            if (next is not null)
            {
                _ = ValidateGraphUri(next);
            }

            return new ProviderInventoryPage(items, next, null, null, false, next is null);
        }
        catch (ProviderAuthenticationException exception)
        {
            return Error(
                "authentication",
                exception.Code,
                exception.SafeMessage,
                exception.ConnectionStatus == "reauthenticationRequired");
        }
        catch (HttpRequestException)
        {
            return Error(
                "provider",
                "providerUnavailable",
                "Microsoft Graph Collaboration is niet bereikbaar.",
                true);
        }
    }

    private async Task<IReadOnlyList<ProviderInventoryObject>> MapTeamsAsync(
        string token,
        IReadOnlyList<JsonElement> groups,
        CancellationToken cancellationToken)
    {
        var result = new List<ProviderInventoryObject>(groups.Count * 2);
        foreach (var group in groups)
        {
            var id = RequiredGraphId(group);
            JsonElement? team = null;
            using var response = await SendAsync(
                token,
                new Uri(
                    GraphOrigin,
                    $"/v1.0/teams/{Uri.EscapeDataString(id)}?$select=id,displayName,description,visibility,isArchived,webUrl,createdDateTime,memberSettings,guestSettings,messagingSettings,funSettings,discoverySettings"),
                cancellationToken);
            if (response.IsSuccessStatusCode
                && response.Content.Headers.ContentLength is not > 1_000_000)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var document = await JsonDocument.ParseAsync(
                    stream,
                    new JsonDocumentOptions { MaxDepth = 24 },
                    cancellationToken);
                team = document.RootElement.Clone();
            }

            JsonElement? site = null;
            using var siteResponse = await SendAsync(
                token,
                new Uri(
                    GraphOrigin,
                    $"/v1.0/groups/{Uri.EscapeDataString(id)}/sites/root?$select=id,displayName,name,webUrl"),
                cancellationToken);
            if (siteResponse.IsSuccessStatusCode
                && siteResponse.Content.Headers.ContentLength is not > 1_000_000)
            {
                await using var siteStream = await siteResponse.Content.ReadAsStreamAsync(cancellationToken);
                using var siteDocument = await JsonDocument.ParseAsync(
                    siteStream,
                    new JsonDocumentOptions { MaxDepth = 16 },
                    cancellationToken);
                site = siteDocument.RootElement.Clone();
            }

            result.Add(MapTeam(group, team, site));
            result.Add(MapTeamPolicy(group, team));
        }

        return result;
    }

    private async Task<IReadOnlyList<ProviderInventoryObject>> MapChannelsAsync(
        string token,
        IReadOnlyList<JsonElement> groups,
        CancellationToken cancellationToken)
    {
        var result = new List<ProviderInventoryObject>();
        foreach (var group in groups.Take(5))
        {
            var teamId = RequiredGraphId(group);
            using var channelsResponse = await SendAsync(
                token,
                new Uri(
                    GraphOrigin,
                    $"/v1.0/teams/{Uri.EscapeDataString(teamId)}/channels?$top=25&$select=id,displayName,description,membershipType,email,webUrl,isFavoriteByDefault"),
                cancellationToken);
            if (!channelsResponse.IsSuccessStatusCode
                || channelsResponse.Content.Headers.ContentLength is > 2_000_000)
            {
                continue;
            }

            await using var channelsStream = await channelsResponse.Content.ReadAsStreamAsync(cancellationToken);
            using var channelsDocument = await JsonDocument.ParseAsync(
                channelsStream,
                new JsonDocumentOptions { MaxDepth = 24 },
                cancellationToken);
            var channelCoverage = channelsDocument.RootElement.TryGetProperty("@odata.nextLink", out _)
                ? "partial"
                : "complete";
            foreach (var channel in channelsDocument.RootElement.GetProperty("value").EnumerateArray())
            {
                var channelId = RequiredGraphId(channel);
                var channelName = ReadString(channel, "displayName") ?? channelId;
                var properties = SelectProperties(
                    channel,
                    ["description", "membershipType", "email", "webUrl", "isFavoriteByDefault"]);
                properties["teamId"] = teamId;
                properties["channelId"] = channelId;
                properties["contentRetrieved"] = false;
                properties["channelCoverage"] = channelCoverage;
                result.Add(GovernanceObject(
                    channelId,
                    "collaboration.channel",
                    $"{ReadString(group, "displayName") ?? teamId} / {channelName}",
                    false,
                    string.Equals(ReadString(channel, "membershipType"), "standard", StringComparison.OrdinalIgnoreCase)
                        ? "low"
                        : "medium",
                    properties));

                using var membersResponse = await SendAsync(
                    token,
                    new Uri(
                        GraphOrigin,
                        $"/v1.0/teams/{Uri.EscapeDataString(teamId)}/channels/{Uri.EscapeDataString(channelId)}/allMembers?$top=100&$select=id,displayName,userId,email,roles,tenantId"),
                    cancellationToken);
                if (!membersResponse.IsSuccessStatusCode
                    || membersResponse.Content.Headers.ContentLength is > 2_000_000)
                {
                    continue;
                }

                await using var membersStream = await membersResponse.Content.ReadAsStreamAsync(cancellationToken);
                using var membersDocument = await JsonDocument.ParseAsync(
                    membersStream,
                    new JsonDocumentOptions { MaxDepth = 24 },
                    cancellationToken);
                var membershipCoverage = membersDocument.RootElement.TryGetProperty("@odata.nextLink", out _)
                    ? "partial"
                    : "complete";
                foreach (var member in membersDocument.RootElement.GetProperty("value").EnumerateArray())
                {
                    var memberId = RequiredGraphId(member);
                    var memberProperties = SelectProperties(
                        member,
                        ["userId", "email", "roles", "tenantId"]);
                    memberProperties["teamId"] = teamId;
                    memberProperties["channelId"] = channelId;
                    memberProperties["memberId"] = memberId;
                    memberProperties["membershipSource"] = "channelEndpoint";
                    memberProperties["membershipCoverage"] = membershipCoverage;
                    result.Add(GovernanceObject(
                        $"{channelId}:{memberId}",
                        "collaboration.channelMembership",
                        $"{channelName} — {ReadString(member, "displayName") ?? memberId}",
                        false,
                        "low",
                        memberProperties));
                }
            }
        }

        return result;
    }

    private async Task<ProviderInventoryPage> GetCollaborationReportAsync(
        ProviderAdapterContext context,
        string scope,
        CancellationToken cancellationToken)
    {
        using var reportCancellationSource =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        reportCancellationSource.CancelAfter(reportDownloadTimeout);
        var reportCancellationToken = reportCancellationSource.Token;
        try
        {
            var token = await tokenProvider.AcquireAccessTokenAsync(
                context,
                scope == McopConstants.SharePointInventoryScope
                    ? ["Sites.Read.All", "Reports.Read.All"]
                    : ["Reports.Read.All"],
                reportCancellationToken);
            var reportPath = scope == McopConstants.SharePointInventoryScope
                ? "/v1.0/reports/getSharePointSiteUsageDetail(period='D7')"
                : "/v1.0/reports/getOneDriveUsageAccountDetail(period='D7')";
            using var graphRequest = new HttpRequestMessage(
                HttpMethod.Get,
                new Uri(GraphOrigin, reportPath));
            graphRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            graphRequest.Headers.Accept.ParseAdd("text/csv");
            using var graphResponse = await httpClientFactory
                .CreateClient("mcop-graph-reports")
                .SendAsync(
                    graphRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    reportCancellationToken);
            HttpResponseMessage reportResponse;
            if (graphResponse.StatusCode is HttpStatusCode.Found
                or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect)
            {
                var location = graphResponse.Headers.Location;
                if (location is null || !IsAllowedReportUri(location))
                {
                    return Error(
                        "security",
                        "report.redirectOriginInvalid",
                        "De Graph report-downloadlocatie valt buiten de allowlist.",
                        false);
                }

                using var downloadRequest = new HttpRequestMessage(HttpMethod.Get, location);
                downloadRequest.Headers.Accept.ParseAdd("text/csv");
                reportResponse = await httpClientFactory
                    .CreateClient("mcop-graph-reports")
                    .SendAsync(
                        downloadRequest,
                        HttpCompletionOption.ResponseHeadersRead,
                        reportCancellationToken);
            }
            else
            {
                reportResponse = graphResponse;
            }

            if (!reportResponse.IsSuccessStatusCode)
            {
                if (ReferenceEquals(reportResponse, graphResponse))
                {
                    return await ErrorFromResponseAsync(graphResponse, reportCancellationToken);
                }

                reportResponse.Dispose();
                return Error(
                    "provider",
                    "report.downloadFailed",
                    "De tijdelijke Microsoft 365 report-download is mislukt.",
                    true);
            }

            using (reportResponse)
            {
                if (reportResponse.Content.Headers.ContentLength is > 10_000_000)
                {
                    return Error(
                        "provider",
                        "provider.responseTooLarge",
                        "Het Microsoft 365 report overschrijdt de veilige limiet.",
                        false);
                }

                var rows = await ReadCsvRowsAsync(
                    reportResponse.Content,
                    reportCancellationToken);
                var items = rows.Select(row =>
                    scope == McopConstants.SharePointInventoryScope
                        ? MapSharePointReportRow(row)
                        : MapOneDriveReportRow(row))
                    .GroupBy(item => (item.ObjectType, item.ExternalId))
                    .Select(group => group.Last())
                    .ToArray();
                return new ProviderInventoryPage(items, null, null, null, false, true);
            }
        }
        catch (ProviderAuthenticationException exception)
        {
            return Error(
                "authentication",
                exception.Code,
                exception.SafeMessage,
                exception.ConnectionStatus == "reauthenticationRequired");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error(
                "provider",
                "report.downloadTimeout",
                "Het Microsoft 365 usage report overschreed de veilige downloadtijd.",
                true);
        }
        catch (HttpRequestException)
        {
            return Error(
                "provider",
                "report.providerUnavailable",
                "Microsoft 365 usage reports zijn niet bereikbaar.",
                true);
        }
    }

    public async Task<ProviderLicenseInventoryPage> GetLicenseInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Scope != McopConstants.LicenseInventoryScope)
        {
            return LicenseError(
                "unsupported",
                "licenseScopeInvalid",
                "Graph licentie-inventory accepteert uitsluitend scope licenses.",
                false);
        }

        if (request.Mode == "delta")
        {
            return LicenseError(
                "unsupported",
                "licenseDeltaUnsupported",
                "Graph user delta volgt wijzigingen in licenseAssignmentStates niet; gebruik full of incremental polling.",
                false);
        }

        try
        {
            var token = await tokenProvider.AcquireAccessTokenAsync(
                context,
                ["LicenseAssignment.Read.All", "User.Read.All"],
                cancellationToken);
            var skuResult = string.IsNullOrWhiteSpace(request.Continuation)
                ? await FetchSubscribedSkusAsync(token, cancellationToken)
                : new LicenseSkuResult([], null);
            if (skuResult.Error is not null)
            {
                return new ProviderLicenseInventoryPage([], [], null, skuResult.Error, true);
            }

            var pageUri = string.IsNullOrWhiteSpace(request.Continuation)
                ? new Uri(
                    GraphOrigin,
                    "/v1.0/users?$top=20&$select=id,displayName,userPrincipalName,mail,userType,accountEnabled,department,jobTitle,officeLocation,usageLocation,onPremisesSyncEnabled,assignedLicenses,licenseAssignmentStates")
                : ValidateGraphUri(request.Continuation);
            using var response = await SendAsync(token, pageUri, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return LicenseError(NormalizeStatus(response));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(
                stream,
                new JsonDocumentOptions { MaxDepth = 32 },
                cancellationToken);
            var assignments = new List<ProviderLicenseAssignment>();
            NormalizedProviderError? partialError = null;
            foreach (var user in document.RootElement.GetProperty("value").EnumerateArray())
            {
                var userId = ReadString(user, "id");
                if (userId is null)
                {
                    continue;
                }

                var details = await FetchLicenseDetailsAsync(token, userId, cancellationToken);
                if (details.Error is not null)
                {
                    partialError = details.Error;
                    continue;
                }

                assignments.AddRange(MapLicenseAssignments(user, details.BySkuId));
            }

            var next = document.RootElement.TryGetProperty("@odata.nextLink", out var nextProperty)
                ? nextProperty.GetString()
                : null;
            if (next is not null)
            {
                _ = ValidateGraphUri(next);
            }

            return new ProviderLicenseInventoryPage(
                skuResult.Skus,
                assignments,
                partialError is null ? next : null,
                partialError,
                partialError is not null || next is null);
        }
        catch (ProviderAuthenticationException exception)
        {
            return LicenseError(
                "authentication",
                exception.Code,
                exception.SafeMessage,
                exception.ConnectionStatus == "reauthenticationRequired");
        }
        catch (HttpRequestException)
        {
            return LicenseError(
                "provider",
                "providerUnavailable",
                "Microsoft Graph is niet bereikbaar.",
                true);
        }
        catch (JsonException)
        {
            return LicenseError(
                "provider",
                "providerResponseInvalid",
                "Microsoft Graph leverde een ongeldige licentieresponse.",
                false);
        }
        catch (InvalidOperationException)
        {
            return LicenseError(
                "security",
                "licenseCursorOriginInvalid",
                "De Graph paging-URL voor licentie-inventory is niet toegestaan.",
                false);
        }
    }

    public async Task<ProviderLicenseSnapshot> RefreshLicensingAsync(
        ProviderAdapterContext context,
        string userExternalId,
        CancellationToken cancellationToken)
    {
        var user = await RefreshObjectAsync(
            context,
            userExternalId,
            "identity.user",
            cancellationToken)
            ?? throw new ProviderIdentityActionException(
                "targetNotFound",
                "De gebruiker bestaat niet meer bij Microsoft Graph.");
        var token = await tokenProvider.AcquireAccessTokenAsync(
            context,
            ["LicenseAssignment.Read.All", "User.Read.All"],
            cancellationToken);
        var skus = await FetchSubscribedSkusAsync(token, cancellationToken);
        if (skus.Error is not null)
        {
            throw ProviderException(skus.Error);
        }

        var escaped = Uri.EscapeDataString(userExternalId);
        using var assignmentResponse = await SendAsync(
            token,
            new Uri(
                GraphOrigin,
                $"/v1.0/users/{escaped}?$select=id,displayName,userPrincipalName,mail,userType,accountEnabled,department,jobTitle,officeLocation,usageLocation,onPremisesSyncEnabled,assignedLicenses,licenseAssignmentStates"),
            cancellationToken);
        EnsureActionSucceeded(assignmentResponse);
        await using var assignmentStream = await assignmentResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var assignmentDocument = await JsonDocument.ParseAsync(
            assignmentStream,
            cancellationToken: cancellationToken);
        var details = await FetchLicenseDetailsAsync(token, userExternalId, cancellationToken);
        if (details.Error is not null)
        {
            throw ProviderException(details.Error);
        }

        return new ProviderLicenseSnapshot(
            user,
            skus.Skus,
            MapLicenseAssignments(assignmentDocument.RootElement, details.BySkuId),
            DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Verrijkt een volledige inventorypagina in JSON-batches van twintig
    /// subrequests. Een pagina van honderd gebruikers kostte hiervoor
    /// driehonderd seriële Graph-calls; nu zijn dat vijftien batchrequests.
    /// Iedere subrequest die throttlet, transportfouten geeft of buiten de batch
    /// valt, valt terug op het losse pad met eigen Retry-After-afhandeling, zodat
    /// de coverage- en reasonsemantiek exact gelijk blijft.
    /// </summary>
    private async Task<IReadOnlyList<ProviderInventoryObject>> EnrichRelationshipsAsync(
        string accessToken,
        IReadOnlyList<ProviderInventoryObject> sources,
        CancellationToken cancellationToken)
    {
        if (sources.Count == 0)
        {
            return sources;
        }

        var queries = new List<RelationshipQuery>(sources.Count * 3);
        for (var index = 0; index < sources.Count; index++)
        {
            var source = sources[index];
            var escaped = Uri.EscapeDataString(source.ExternalId);
            if (source.ObjectType == "identity.user")
            {
                queries.Add(new RelationshipQuery(
                    index,
                    RelationshipSlots.Manager,
                    $"/users/{escaped}/manager?$select=id",
                    null));
                queries.Add(new RelationshipQuery(
                    index,
                    RelationshipSlots.DirectMembership,
                    $"/users/{escaped}/memberOf/microsoft.graph.group?$select=id&{RelationshipPageSize}",
                    "identity.group"));
                queries.Add(new RelationshipQuery(
                    index,
                    RelationshipSlots.TransitiveMembership,
                    $"/users/{escaped}/transitiveMemberOf/microsoft.graph.group?$select=id&{RelationshipPageSize}",
                    "identity.group"));
            }
            else
            {
                queries.Add(new RelationshipQuery(
                    index,
                    RelationshipSlots.Owners,
                    $"/groups/{escaped}/owners/microsoft.graph.user?$select=id&{RelationshipPageSize}",
                    "identity.user"));
                queries.Add(new RelationshipQuery(
                    index,
                    RelationshipSlots.DirectMembership,
                    $"/groups/{escaped}/members?$select=id&{RelationshipPageSize}",
                    null));
                queries.Add(new RelationshipQuery(
                    index,
                    RelationshipSlots.TransitiveMembership,
                    $"/groups/{escaped}/transitiveMembers?$select=id&{RelationshipPageSize}",
                    null));
            }
        }

        var outcomes = await ExecuteRelationshipBatchesAsync(accessToken, queries, cancellationToken);
        var managers = new Dictionary<int, ManagerCollectionResult>();
        var collections = new Dictionary<(int Source, string Slot), RelationshipCollectionResult>();
        for (var position = 0; position < queries.Count; position++)
        {
            var query = queries[position];
            outcomes.TryGetValue(position, out var outcome);
            if (query.Slot == RelationshipSlots.Manager)
            {
                managers[query.SourceIndex] = await ResolveManagerAsync(
                    accessToken,
                    query,
                    outcome,
                    cancellationToken);
                continue;
            }

            collections[(query.SourceIndex, query.Slot)] = await ResolveCollectionAsync(
                accessToken,
                query,
                outcome,
                cancellationToken);
        }

        var enriched = new List<ProviderInventoryObject>(sources.Count);
        for (var index = 0; index < sources.Count; index++)
        {
            enriched.Add(AssembleRelationships(sources[index], index, managers, collections));
        }

        return enriched;
    }

    private static ProviderInventoryObject AssembleRelationships(
        ProviderInventoryObject source,
        int index,
        IReadOnlyDictionary<int, ManagerCollectionResult> managers,
        IReadOnlyDictionary<(int Source, string Slot), RelationshipCollectionResult> collections)
    {
        var coverage = new Dictionary<string, string>(
            source.Coverage ?? new Dictionary<string, string>(),
            StringComparer.Ordinal);
        var relationships = new List<ProviderInventoryRelationship>();
        var direct = collections[(index, RelationshipSlots.DirectMembership)];
        var transitive = collections[(index, RelationshipSlots.TransitiveMembership)];
        if (source.ObjectType == "identity.user")
        {
            var manager = managers[index];
            coverage["manager"] = manager.Complete ? "complete" : "partial";
            if (manager.Item is { } managerItem)
            {
                relationships.Add(Relationship(
                    source,
                    managerItem,
                    "MANAGED_BY",
                    "direct",
                    coverage["manager"],
                    manager.Reason));
            }

            AddRelationships(source, relationships, direct, "MEMBER_OF", "direct");
            coverage["directMembership"] = direct.Complete ? "complete" : "partial";
            AddRelationships(source, relationships, transitive, "MEMBER_OF", "transitive");
            coverage["transitiveMembership"] = transitive.Complete ? "complete" : "partial";
        }
        else
        {
            var owners = collections[(index, RelationshipSlots.Owners)];
            var ownersReason = owners.Reason ?? "servicePrincipalOwnerNotReturnedByV1";
            var ownerProjection = owners with { Complete = false, Reason = ownersReason };
            AddRelationships(source, relationships, ownerProjection, "OWNED_BY", "direct");
            coverage["owners"] = "partial";
            AddRelationships(source, relationships, direct, "HAS_MEMBER", "direct");
            coverage["directMembership"] = direct.Complete ? "complete" : "partial";
            AddRelationships(source, relationships, transitive, "HAS_MEMBER", "transitive");
            coverage["transitiveMembership"] = transitive.Complete ? "complete" : "partial";
        }

        return source with { Coverage = coverage, Relationships = relationships };
    }

    private async Task<ManagerCollectionResult> ResolveManagerAsync(
        string accessToken,
        RelationshipQuery query,
        BatchOutcome? outcome,
        CancellationToken cancellationToken)
    {
        if (outcome is null || RequiresSingleRequestFallback(outcome.Status))
        {
            return await FetchManagerAsync(accessToken, query.AbsoluteUri, cancellationToken);
        }

        if (outcome.Status == (int)HttpStatusCode.NotFound)
        {
            return new ManagerCollectionResult(null, true, null);
        }

        if (outcome.Status is < 200 or > 299 || outcome.Body is not { } body)
        {
            return new ManagerCollectionResult(null, false, RelationshipFailureReason(outcome.Status));
        }

        var id = ReadString(body, "id");
        var type = NormalizeIdentityType(ReadString(body, "@odata.type")) ?? "identity.user";
        return id is null || type != "identity.user"
            ? new ManagerCollectionResult(null, false, "managerTargetTypeNotInventoried")
            : new ManagerCollectionResult(new DirectoryReference(id, type), true, null);
    }

    private async Task<RelationshipCollectionResult> ResolveCollectionAsync(
        string accessToken,
        RelationshipQuery query,
        BatchOutcome? outcome,
        CancellationToken cancellationToken)
    {
        if (outcome is null || RequiresSingleRequestFallback(outcome.Status))
        {
            return await FetchDirectoryCollectionAsync(
                accessToken,
                query.AbsoluteUri,
                query.AssumedType,
                cancellationToken);
        }

        if (outcome.Status is < 200 or > 299 || outcome.Body is not { } body)
        {
            return new RelationshipCollectionResult(
                [],
                false,
                RelationshipFailureReason(outcome.Status));
        }

        var items = new List<DirectoryReference>();
        if (!body.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return new RelationshipCollectionResult(items, false, "providerResponseInvalid");
        }

        foreach (var item in value.EnumerateArray())
        {
            var id = ReadString(item, "id");
            var type = NormalizeIdentityType(ReadString(item, "@odata.type")) ?? query.AssumedType;
            if (id is not null && type is "identity.user" or "identity.group")
            {
                items.Add(new DirectoryReference(id, type));
            }
        }

        var next = body.TryGetProperty("@odata.nextLink", out var nextProperty)
            ? nextProperty.GetString()
            : null;
        if (next is null)
        {
            return new RelationshipCollectionResult(items, true, null);
        }

        try
        {
            // Vervolgpagina's houden hun eigen bound aan; de eerste pagina telt mee.
            return await FetchDirectoryCollectionAsync(
                accessToken,
                ValidateGraphUri(next),
                query.AssumedType,
                cancellationToken,
                items,
                startingPageNumber: 2);
        }
        catch (InvalidOperationException)
        {
            return new RelationshipCollectionResult(items, false, "relationshipCursorOriginInvalid");
        }
    }

    /// <summary>
    /// Throttling en serviceonbeschikbaarheid worden bewust niet binnen de batch
    /// afgehandeld: het losse pad kent de Retry-After-header en de retrybound.
    /// </summary>
    private static bool RequiresSingleRequestFallback(int status) =>
        status is (int)HttpStatusCode.TooManyRequests or (int)HttpStatusCode.ServiceUnavailable;

    private async Task<IReadOnlyDictionary<int, BatchOutcome>> ExecuteRelationshipBatchesAsync(
        string accessToken,
        IReadOnlyList<RelationshipQuery> queries,
        CancellationToken cancellationToken)
    {
        var outcomes = new Dictionary<int, BatchOutcome>();
        for (var offset = 0; offset < queries.Count; offset += GraphBatchSize)
        {
            var length = Math.Min(GraphBatchSize, queries.Count - offset);
            var payload = new
            {
                requests = Enumerable.Range(0, length)
                    .Select(position => new
                    {
                        id = (offset + position).ToString(CultureInfo.InvariantCulture),
                        method = "GET",
                        url = queries[offset + position].RelativeUrl
                    })
                    .ToArray()
            };
            try
            {
                using var response = await SendActionAsync(
                    accessToken,
                    HttpMethod.Post,
                    GraphBatchUri,
                    payload,
                    cancellationToken);
                if (!response.IsSuccessStatusCode
                    || response.Content.Headers.ContentLength is > 10_000_000)
                {
                    continue;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var document = await JsonDocument.ParseAsync(
                    stream,
                    new JsonDocumentOptions { MaxDepth = 64 },
                    cancellationToken);
                if (!document.RootElement.TryGetProperty("responses", out var responses)
                    || responses.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var item in responses.EnumerateArray())
                {
                    if (!int.TryParse(
                            ReadString(item, "id"),
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out var index)
                        || index < offset
                        || index >= offset + length)
                    {
                        continue;
                    }

                    var status = item.TryGetProperty("status", out var statusProperty)
                        && statusProperty.TryGetInt32(out var parsed)
                        ? parsed
                        : 0;
                    var body = item.TryGetProperty("body", out var bodyProperty)
                        && bodyProperty.ValueKind == JsonValueKind.Object
                        ? bodyProperty.Clone()
                        : (JsonElement?)null;
                    outcomes[index] = new BatchOutcome(status, body);
                }
            }
            catch (HttpRequestException)
            {
                // Zonder batchresultaat valt elke subrequest terug op het losse pad.
            }
            catch (JsonException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        return outcomes;
    }

    private static class RelationshipSlots
    {
        public const string Manager = "manager";
        public const string Owners = "owners";
        public const string DirectMembership = "directMembership";
        public const string TransitiveMembership = "transitiveMembership";
    }

    private sealed record RelationshipQuery(
        int SourceIndex,
        string Slot,
        string RelativeUrl,
        string? AssumedType)
    {
        public Uri AbsoluteUri { get; } = new(GraphOrigin, $"/v1.0{RelativeUrl}");
    }

    private sealed record BatchOutcome(int Status, JsonElement? Body);

    private async Task<ManagerCollectionResult> FetchManagerAsync(
        string accessToken,
        Uri requestUri,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(accessToken, requestUri, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new ManagerCollectionResult(null, true, null);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new ManagerCollectionResult(null, false, RelationshipFailureReason(response));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var id = ReadString(document.RootElement, "id");
            var type = NormalizeIdentityType(ReadString(document.RootElement, "@odata.type")) ?? "identity.user";
            return id is null || type != "identity.user"
                ? new ManagerCollectionResult(null, false, "managerTargetTypeNotInventoried")
                : new ManagerCollectionResult(new DirectoryReference(id, type), true, null);
        }
        catch (HttpRequestException)
        {
            return new ManagerCollectionResult(null, false, "providerUnavailable");
        }
        catch (JsonException)
        {
            return new ManagerCollectionResult(null, false, "providerResponseInvalid");
        }
    }

    private async Task<RelationshipCollectionResult> FetchDirectoryCollectionAsync(
        string accessToken,
        Uri firstPage,
        string? assumedType,
        CancellationToken cancellationToken,
        List<DirectoryReference>? seed = null,
        int startingPageNumber = 1)
    {
        var items = seed ?? [];
        var page = firstPage;
        try
        {
            for (var pageNumber = startingPageNumber; pageNumber <= 20; pageNumber++)
            {
                using var response = await SendAsync(accessToken, page, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    return new RelationshipCollectionResult(items, false, RelationshipFailureReason(response));
                }

                if (response.Content.Headers.ContentLength is > 10_000_000)
                {
                    return new RelationshipCollectionResult(items, false, "providerResponseTooLarge");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var document = await JsonDocument.ParseAsync(
                    stream,
                    new JsonDocumentOptions { MaxDepth = 32 },
                    cancellationToken);
                foreach (var item in document.RootElement.GetProperty("value").EnumerateArray())
                {
                    var id = ReadString(item, "id");
                    var type = NormalizeIdentityType(ReadString(item, "@odata.type")) ?? assumedType;
                    if (id is not null && type is "identity.user" or "identity.group")
                    {
                        items.Add(new DirectoryReference(id, type));
                    }
                }

                if (items.Count > 10_000)
                {
                    return new RelationshipCollectionResult(items.Take(10_000).ToArray(), false, "relationshipItemLimit");
                }

                var root = document.RootElement;
                var next = root.TryGetProperty("@odata.nextLink", out var nextProperty)
                    ? nextProperty.GetString()
                    : null;
                if (next is null)
                {
                    return new RelationshipCollectionResult(items, true, null);
                }

                page = ValidateGraphUri(next);
            }

            return new RelationshipCollectionResult(items, false, "relationshipPageLimit");
        }
        catch (HttpRequestException)
        {
            return new RelationshipCollectionResult(items, false, "providerUnavailable");
        }
        catch (JsonException)
        {
            return new RelationshipCollectionResult(items, false, "providerResponseInvalid");
        }
        catch (InvalidOperationException)
        {
            return new RelationshipCollectionResult(items, false, "relationshipCursorOriginInvalid");
        }
    }

    private static void AddRelationships(
        ProviderInventoryObject source,
        ICollection<ProviderInventoryRelationship> destination,
        RelationshipCollectionResult result,
        string relationshipType,
        string projectionType)
    {
        var coverage = result.Complete ? "complete" : "partial";
        foreach (var target in result.Items)
        {
            destination.Add(Relationship(
                source,
                target,
                relationshipType,
                projectionType,
                coverage,
                result.Reason));
        }
    }

    private static ProviderInventoryRelationship Relationship(
        ProviderInventoryObject source,
        DirectoryReference target,
        string relationshipType,
        string projectionType,
        string coverage,
        string? coverageReason) =>
        new(
            source.ExternalId,
            source.ObjectType,
            target.ExternalId,
            target.ObjectType,
            relationshipType,
            projectionType,
            coverage,
            coverageReason,
            new Dictionary<string, object?>());

    private static string RelationshipFailureReason(HttpResponseMessage response) =>
        RelationshipFailureReason((int)response.StatusCode);

    private static string RelationshipFailureReason(int status) => status switch
    {
        (int)HttpStatusCode.Forbidden => "missingRelationshipPermission",
        (int)HttpStatusCode.Unauthorized => "tokenExpired",
        (int)HttpStatusCode.TooManyRequests => "relationshipThrottled",
        _ => "relationshipProviderFailure"
    };

    private static string? NormalizeIdentityType(string? graphType) => graphType switch
    {
        "#microsoft.graph.user" => "identity.user",
        "#microsoft.graph.group" => "identity.group",
        _ => null
    };

    public async Task<ProviderInventoryObject?> RefreshObjectAsync(
        ProviderAdapterContext context,
        string externalId,
        string objectType,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(externalId) || externalId.Length > 256)
        {
            throw new ProviderIdentityActionException("objectIdInvalid", "Het providerobject-id is ongeldig.");
        }

        var isGroup = objectType == "identity.group";
        var isManagedDevice = objectType == "device.managed";
        if (!isGroup && !isManagedDevice && objectType != "identity.user")
        {
            throw new ProviderIdentityActionException("targetTypeUnsupported", "Het doeltype wordt niet ondersteund.");
        }

        var path = isManagedDevice
            ? $"/v1.0/deviceManagement/managedDevices/{Uri.EscapeDataString(externalId)}?$select=id,deviceName,managedDeviceName,managedDeviceOwnerType,managementState,enrolledDateTime,lastSyncDateTime,operatingSystem,osVersion,complianceState,model,manufacturer,serialNumber,userId,userDisplayName,userPrincipalName,azureADDeviceId,deviceEnrollmentType,isEncrypted,partnerReportedThreatState,managementAgent,deviceActionResults"
            : isGroup
                ? $"/v1.0/groups/{Uri.EscapeDataString(externalId)}?$select=id,displayName,mail,mailEnabled,securityEnabled,groupTypes,membershipRule,membershipRuleProcessingState,onPremisesSyncEnabled"
                : $"/v1.0/users/{Uri.EscapeDataString(externalId)}?$select=id,displayName,userPrincipalName,mail,userType,accountEnabled,department,jobTitle,officeLocation,usageLocation,onPremisesSyncEnabled";
        var token = await tokenProvider.AcquireAccessTokenAsync(
            context,
            isManagedDevice
                ? ["DeviceManagementManagedDevices.Read.All"]
                : isGroup
                    ? ["GroupMember.Read.All"]
                    : ["User.Read.All"],
            cancellationToken);
        using var response = await SendAsync(token, new Uri(GraphOrigin, path), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var error = NormalizeStatus(response);
            throw new ProviderIdentityActionException(error.Code, error.SafeMessage, error.Retryable, error.RetryAfterSeconds);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return isManagedDevice
            ? MapManagedDevice(document.RootElement)
            : isGroup
                ? MapGroup(document.RootElement)
                : MapUser(document.RootElement);
    }

    public async Task<ProviderIdentityActionResult> ExecuteIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ActionCode == McopConstants.RefreshObjectActionCode)
        {
            var refreshedOnly = await RefreshObjectAsync(
                context,
                request.TargetExternalId,
                request.TargetObjectType,
                cancellationToken)
                ?? throw new ProviderIdentityActionException("objectNotFound", "Het providerobject bestaat niet meer.");
            return new ProviderIdentityActionResult(
                "noOp",
                refreshedOnly,
                refreshedOnly.Relationships ?? [],
                [],
                "succeeded",
                "Het object is live vernieuwd zonder providerwrite.");
        }

        if (request.ActionCode == McopConstants.UpdateUserProfileActionCode)
        {
            return await ExecuteProfileUpdateAsync(context, request, cancellationToken);
        }

        if (request.ActionCode is McopConstants.SyncDeviceActionCode or McopConstants.RestartDeviceActionCode)
        {
            return await ExecuteDeviceActionAsync(context, request, cancellationToken);
        }

        if (request.ActionCode is McopConstants.AssignLicenseActionCode or McopConstants.RemoveLicenseActionCode)
        {
            return await ExecuteLicenseActionAsync(context, request, cancellationToken);
        }

        var (method, path, scopes, body, eventual) = BuildActionRequest(request);
        var token = await tokenProvider.AcquireAccessTokenAsync(context, scopes, cancellationToken);
        using var response = await SendActionAsync(
            token,
            method,
            new Uri(GraphOrigin, path),
            body,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var error = NormalizeStatus(response);
            throw new ProviderIdentityActionException(error.Code, error.SafeMessage, error.Retryable, error.RetryAfterSeconds);
        }

        var refreshed = await RefreshObjectAsync(
            context,
            request.TargetExternalId,
            request.TargetObjectType,
            cancellationToken)
            ?? throw new ProviderIdentityActionException("validationFailed", "Het gewijzigde object kon niet live worden herlezen.");
        return new ProviderIdentityActionResult(
            eventual ? "accepted" : "succeeded",
            refreshed,
            refreshed.Relationships ?? [],
            RequestReference(response) is { } requestId ? [requestId] : [],
            eventual ? "pendingExternal" : "succeeded",
            eventual
                ? "Microsoft accepteerde de sessie-intrekking; propagatie is eventual en kan enkele minuten duren."
                : "De providerwrite is geaccepteerd en de doelstate is live herlezen.");
    }

    private async Task<ProviderIdentityActionResult> ExecuteDeviceActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken)
    {
        if (request.TargetObjectType != "device.managed")
        {
            throw new ProviderIdentityActionException(
                "targetTypeUnsupported",
                "Device remote actions ondersteunen uitsluitend Intune managed devices.");
        }

        var target = Uri.EscapeDataString(request.TargetExternalId);
        var action = request.ActionCode == McopConstants.SyncDeviceActionCode
            ? "syncDevice"
            : "rebootNow";
        var token = await tokenProvider.AcquireAccessTokenAsync(
            context,
            ["DeviceManagementManagedDevices.PrivilegedOperations.All"],
            cancellationToken);
        using var response = await SendActionAsync(
            token,
            HttpMethod.Post,
            new Uri(GraphOrigin, $"/v1.0/deviceManagement/managedDevices/{target}/{action}"),
            null,
            cancellationToken);
        if (response.StatusCode != HttpStatusCode.NoContent)
        {
            var error = NormalizeStatus(response);
            throw new ProviderIdentityActionException(
                error.Code,
                error.SafeMessage,
                error.Retryable,
                error.RetryAfterSeconds);
        }

        var refreshed = await RefreshObjectAsync(
            context,
            request.TargetExternalId,
            request.TargetObjectType,
            cancellationToken)
            ?? throw new ProviderIdentityActionException(
                "validationFailed",
                "Het managed device kon na provideracceptatie niet live worden herlezen.");
        return new ProviderIdentityActionResult(
            "accepted",
            refreshed,
            [],
            RequestReference(response) is { } requestId ? [requestId] : [],
            "pendingExternal",
            request.ActionCode == McopConstants.SyncDeviceActionCode
                ? "Microsoft Graph accepteerde de syncopdracht; fysiek devicecontact is eventual en nog niet als voltooid bewezen."
                : "Microsoft Graph accepteerde de herstartopdracht; een 204 bewijst geen fysieke deviceherstart.");
    }

    private async Task<ProviderIdentityActionResult> ExecuteProfileUpdateAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken)
    {
        var target = Uri.EscapeDataString(request.TargetExternalId);
        var requestIds = new List<string>();
        var profile = ApprovedProfileBody(request.Parameters, allowEmpty: true);
        if (profile.Count > 0)
        {
            var profileToken = await tokenProvider.AcquireAccessTokenAsync(
                context,
                ["User.ReadUpdate.All"],
                cancellationToken);
            using var profileResponse = await SendActionAsync(
                profileToken,
                HttpMethod.Patch,
                new Uri(GraphOrigin, $"/v1.0/users/{target}"),
                profile,
                cancellationToken);
            EnsureActionSucceeded(profileResponse);
            AddRequestReference(requestIds, profileResponse);
        }

        if (request.Parameters.TryGetValue("managerExternalId", out var managerValue))
        {
            var managerExternalId = OptionalString(managerValue, "managerExternalId");
            var managerToken = await tokenProvider.AcquireAccessTokenAsync(
                context,
                ["User.ReadWrite.All"],
                cancellationToken);
            var method = managerExternalId is null ? HttpMethod.Delete : HttpMethod.Put;
            object? body = managerExternalId is null
                ? null
                : new Dictionary<string, string>
                {
                    ["@odata.id"] = $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(managerExternalId)}"
                };
            using var managerResponse = await SendActionAsync(
                managerToken,
                method,
                new Uri(GraphOrigin, $"/v1.0/users/{target}/manager/$ref"),
                body,
                cancellationToken);
            if (managerExternalId is not null || managerResponse.StatusCode != HttpStatusCode.NotFound)
            {
                EnsureActionSucceeded(managerResponse);
            }
            AddRequestReference(requestIds, managerResponse);
            await ValidateManagerAsync(
                managerToken,
                request.TargetExternalId,
                managerExternalId,
                cancellationToken);
        }

        if (profile.Count == 0 && !request.Parameters.ContainsKey("managerExternalId"))
        {
            throw new ProviderIdentityActionException("parameterInvalid", "Geef ten minste Ã©Ã©n goedgekeurd profielveld op.");
        }

        var refreshed = await RefreshObjectAsync(
            context,
            request.TargetExternalId,
            request.TargetObjectType,
            cancellationToken)
            ?? throw new ProviderIdentityActionException("validationFailed", "Het gewijzigde object kon niet live worden herlezen.");
        return new ProviderIdentityActionResult(
            "succeeded",
            refreshed,
            refreshed.Relationships ?? [],
            requestIds,
            "succeeded",
            request.Parameters.ContainsKey("managerExternalId")
                ? "De profielvelden en managerrelatie zijn met afzonderlijke allowlisted Graphreads live gevalideerd."
                : "De providerwrite is geaccepteerd en de goedgekeurde profielvelden zijn live herlezen.");
    }

    private async Task ValidateManagerAsync(
        string accessToken,
        string targetExternalId,
        string? expectedManagerExternalId,
        CancellationToken cancellationToken)
    {
        var target = Uri.EscapeDataString(targetExternalId);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var response = await SendAsync(
                accessToken,
                new Uri(GraphOrigin, $"/v1.0/users/{target}/manager?$select=id"),
                cancellationToken);
            if (expectedManagerExternalId is null && response.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                var observed = ReadString(document.RootElement, "id");
                if (string.Equals(observed, expectedManagerExternalId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            else if (response.StatusCode != HttpStatusCode.NotFound)
            {
                EnsureActionSucceeded(response);
            }

            if (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
            }
        }

        throw new ProviderIdentityActionException(
            "validationPending",
            "De managerwrite is geaccepteerd, maar de doelrelatie was na begrensde herleescontroles nog niet zichtbaar.",
            true,
            2);
    }

    private async Task<ProviderIdentityActionResult> ExecuteLicenseActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken)
    {
        if (request.TargetObjectType != "identity.user")
        {
            throw new ProviderIdentityActionException(
                "targetTypeUnsupported",
                "Licentieacties ondersteunen uitsluitend gebruikers.");
        }

        var skuId = RequiredGuidString(request.Parameters, "skuId");
        var before = await RefreshLicensingAsync(
            context,
            request.TargetExternalId,
            cancellationToken);
        if (request.ActionCode == McopConstants.RemoveLicenseActionCode
            && !before.Assignments.Any(item =>
                item.IsDirect
                && string.Equals(item.ExternalSkuId, skuId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ProviderIdentityActionException(
                "licenseNotDirect",
                "Deze licentie is niet direct toegewezen en kan niet via een userwrite worden verwijderd.");
        }

        var disabledPlans = request.ActionCode == McopConstants.AssignLicenseActionCode
            ? OptionalGuidStringArray(request.Parameters, "disabledPlanIds")
            : [];
        object body = request.ActionCode == McopConstants.AssignLicenseActionCode
            ? (object)new
            {
                addLicenses = new[]
                {
                    new
                    {
                        skuId,
                        disabledPlans
                    }
                },
                removeLicenses = Array.Empty<string>()
            }
            : new
            {
                addLicenses = Array.Empty<object>(),
                removeLicenses = new[] { skuId }
            };
        var token = await tokenProvider.AcquireAccessTokenAsync(
            context,
            ["LicenseAssignment.ReadWrite.All"],
            cancellationToken);
        using var response = await SendActionAsync(
            token,
            HttpMethod.Post,
            new Uri(
                GraphOrigin,
                $"/v1.0/users/{Uri.EscapeDataString(request.TargetExternalId)}/assignLicense"),
            body,
            cancellationToken);
        EnsureActionSucceeded(response);

        var after = await RefreshLicensingAsync(
            context,
            request.TargetExternalId,
            cancellationToken);
        var direct = after.Assignments.FirstOrDefault(item =>
            item.IsDirect
            && string.Equals(item.ExternalSkuId, skuId, StringComparison.OrdinalIgnoreCase));
        var pending = direct is not null
            && (direct.AssignmentState == "ActiveWithError"
                || direct.ServicePlanStatuses.Any(item =>
                    item.ProvisioningStatus is "PendingProvisioning" or "PendingInput"));
        var validated = request.ActionCode == McopConstants.AssignLicenseActionCode
            ? direct is not null && direct.AssignmentState != "Error"
            : direct is null;
        if (!validated)
        {
            throw new ProviderIdentityActionException(
                "licenseValidationFailed",
                "De licentiewrite is geaccepteerd, maar de vereiste directe assignmentstate is niet aangetroffen.");
        }

        return new ProviderIdentityActionResult(
            pending ? "accepted" : "succeeded",
            after.User,
            after.User.Relationships ?? [],
            RequestReference(response) is { } requestId ? [requestId] : [],
            pending ? "pendingExternal" : "succeeded",
            pending
                ? "Microsoft accepteerde de licentiewijziging; ten minste één serviceplan wacht nog op provisioning."
                : request.ActionCode == McopConstants.AssignLicenseActionCode
                    ? "De directe licentietoewijzing is live herlezen en gevalideerd."
                    : "De directe licentietoewijzing is na de write niet meer aanwezig; geërfde assignments blijven onaangetast.",
            after);
    }

    private async Task<LicenseSkuResult> FetchSubscribedSkusAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            accessToken,
            new Uri(
                GraphOrigin,
                "/v1.0/subscribedSkus?$select=id,skuId,skuPartNumber,appliesTo,capabilityStatus,consumedUnits,prepaidUnits,servicePlans"),
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new LicenseSkuResult([], NormalizeStatus(response));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(
            stream,
            new JsonDocumentOptions { MaxDepth = 32 },
            cancellationToken);
        var skus = document.RootElement.GetProperty("value")
            .EnumerateArray()
            .Select(MapLicenseSku)
            .ToArray();
        return new LicenseSkuResult(skus, null);
    }

    private async Task<LicenseDetailResult> FetchLicenseDetailsAsync(
        string accessToken,
        string userExternalId,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            accessToken,
            new Uri(
                GraphOrigin,
                $"/v1.0/users/{Uri.EscapeDataString(userExternalId)}/licenseDetails?$select=skuId,skuPartNumber,servicePlans"),
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new LicenseDetailResult(
                new Dictionary<string, IReadOnlyList<ProviderLicenseServicePlan>>(StringComparer.OrdinalIgnoreCase),
                NormalizeStatus(response));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(
            stream,
            new JsonDocumentOptions { MaxDepth = 32 },
            cancellationToken);
        var result = new Dictionary<string, IReadOnlyList<ProviderLicenseServicePlan>>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var detail in document.RootElement.GetProperty("value").EnumerateArray())
        {
            var skuId = ReadString(detail, "skuId");
            if (skuId is null)
            {
                continue;
            }

            result[skuId] = detail.TryGetProperty("servicePlans", out var plans)
                && plans.ValueKind == JsonValueKind.Array
                    ? plans.EnumerateArray().Select(MapServicePlan).ToArray()
                    : [];
        }

        return new LicenseDetailResult(result, null);
    }

    private static IReadOnlyList<ProviderLicenseAssignment> MapLicenseAssignments(
        JsonElement user,
        IReadOnlyDictionary<string, IReadOnlyList<ProviderLicenseServicePlan>> detailsBySkuId)
    {
        var userId = ReadString(user, "id") ?? throw new JsonException("Graph user id is missing.");
        if (!user.TryGetProperty("licenseAssignmentStates", out var states)
            || states.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return states.EnumerateArray()
            .Select(state =>
            {
                var skuId = ReadString(state, "skuId")
                    ?? throw new JsonException("Graph license assignment skuId is missing.");
                var assignedByGroup = ReadString(state, "assignedByGroup");
                var disabledPlans = state.TryGetProperty("disabledPlans", out var disabled)
                    && disabled.ValueKind == JsonValueKind.Array
                        ? disabled.EnumerateArray()
                            .Where(item => item.ValueKind == JsonValueKind.String)
                            .Select(item => item.GetString()!)
                            .ToArray()
                        : [];
                return new ProviderLicenseAssignment(
                    userId,
                    skuId,
                    string.IsNullOrWhiteSpace(assignedByGroup),
                    assignedByGroup,
                    disabledPlans,
                    ReadString(state, "state") ?? "Unknown",
                    ReadString(state, "error"),
                    detailsBySkuId.GetValueOrDefault(skuId) ?? [],
                    1);
            })
            .ToArray();
    }

    private static ProviderLicenseSku MapLicenseSku(JsonElement sku)
    {
        var skuId = ReadString(sku, "skuId")
            ?? ReadString(sku, "id")
            ?? throw new JsonException("Graph subscribedSku id is missing.");
        var prepaid = sku.TryGetProperty("prepaidUnits", out var value)
            && value.ValueKind == JsonValueKind.Object
                ? value
                : default;
        var plans = sku.TryGetProperty("servicePlans", out var servicePlans)
            && servicePlans.ValueKind == JsonValueKind.Array
                ? servicePlans.EnumerateArray().Select(MapServicePlan).ToArray()
                : [];
        return new ProviderLicenseSku(
            skuId,
            ReadString(sku, "skuPartNumber") ?? skuId,
            ReadString(sku, "capabilityStatus") ?? "Unknown",
            ReadString(sku, "appliesTo") ?? "User",
            ReadInt(prepaid, "enabled"),
            ReadInt(prepaid, "warning"),
            ReadInt(prepaid, "suspended"),
            ReadInt(prepaid, "lockedOut"),
            ReadInt(sku, "consumedUnits"),
            plans,
            1);
    }

    private static ProviderLicenseServicePlan MapServicePlan(JsonElement plan) =>
        new(
            ReadString(plan, "servicePlanId") ?? string.Empty,
            ReadString(plan, "servicePlanName") ?? "Unknown",
            ReadString(plan, "provisioningStatus") ?? "Unknown",
            ReadString(plan, "appliesTo") ?? "User");

    private static int ReadInt(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(property, out var result)
        && result.TryGetInt32(out var parsed)
            ? parsed
            : 0;

    private static ProviderIdentityActionException ProviderException(NormalizedProviderError error) =>
        new(error.Code, error.SafeMessage, error.Retryable, error.RetryAfterSeconds);

    private static void EnsureActionSucceeded(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var error = NormalizeStatus(response);
        throw new ProviderIdentityActionException(error.Code, error.SafeMessage, error.Retryable, error.RetryAfterSeconds);
    }

    private static void AddRequestReference(ICollection<string> requestIds, HttpResponseMessage response)
    {
        if (RequestReference(response) is { } requestId)
        {
            requestIds.Add(requestId);
        }
    }

    private static (HttpMethod Method, string Path, IReadOnlyList<string> Scopes, object? Body, bool Eventual)
        BuildActionRequest(ProviderIdentityActionRequest request)
    {
        var target = Uri.EscapeDataString(request.TargetExternalId);
        return request.ActionCode switch
        {
            McopConstants.DisableUserActionCode => (
                HttpMethod.Patch,
                $"/v1.0/users/{target}",
                ["User.EnableDisableAccount.All", "User.Read.All"],
                new { accountEnabled = false },
                false),
            McopConstants.EnableUserActionCode => (
                HttpMethod.Patch,
                $"/v1.0/users/{target}",
                ["User.EnableDisableAccount.All", "User.Read.All"],
                new { accountEnabled = true },
                false),
            McopConstants.RevokeSessionsActionCode => (
                HttpMethod.Post,
                $"/v1.0/users/{target}/revokeSignInSessions",
                ["User.RevokeSessions.All"],
                new { },
                true),
            McopConstants.SetUsageLocationActionCode => (
                HttpMethod.Patch,
                $"/v1.0/users/{target}",
                ["User.ReadUpdate.All"],
                new { usageLocation = RequiredString(request.Parameters, "usageLocation") },
                false),
            McopConstants.AddGroupMemberActionCode => (
                HttpMethod.Post,
                $"/v1.0/groups/{target}/members/$ref",
                ["GroupMember.ReadWrite.All"],
                new Dictionary<string, string>
                {
                    ["@odata.id"] = $"https://graph.microsoft.com/v1.0/directoryObjects/{Uri.EscapeDataString(RequiredString(request.Parameters, "memberExternalId"))}"
                },
                false),
            McopConstants.RemoveGroupMemberActionCode => (
                HttpMethod.Delete,
                $"/v1.0/groups/{target}/members/{Uri.EscapeDataString(RequiredString(request.Parameters, "memberExternalId"))}/$ref",
                ["GroupMember.ReadWrite.All"],
                null,
                false),
            _ => throw new ProviderIdentityActionException("actionUnsupported", "De Graphoperation is niet allowlisted.")
        };
    }

    private async Task<HttpResponseMessage> SendActionAsync(
        string accessToken,
        HttpMethod method,
        Uri requestUri,
        object? body,
        CancellationToken cancellationToken)
    {
        _ = ValidateGraphUri(requestUri.ToString());
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var request = new HttpRequestMessage(method, requestUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.ParseAdd("application/json");
            if (body is not null)
            {
                request.Content = JsonContent.Create(body, options: JsonOptions);
            }

            var response = await httpClientFactory.CreateClient("mcop-graph").SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                || attempt == 3)
            {
                return response;
            }

            var delay = RetryDelay(response, attempt);
            response.Dispose();
            await Task.Delay(delay, cancellationToken);
        }

        throw new InvalidOperationException("Unreachable retry state.");
    }

    private async Task<HttpResponseMessage> SendAsync(
        string accessToken,
        Uri requestUri,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.ParseAdd("application/json");
            var response = await httpClientFactory.CreateClient("mcop-graph").SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                || attempt == 3)
            {
                return response;
            }

            var delay = RetryDelay(response, attempt);
            response.Dispose();
            await Task.Delay(delay, cancellationToken);
        }

        throw new InvalidOperationException("Unreachable retry state.");
    }

    private static TimeSpan RetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter?.Delta
            ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow);
        if (retryAfter is { } requested && requested > TimeSpan.Zero)
        {
            return requested > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : requested;
        }

        return TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
    }

    private static Uri ResolveRequestUri(ProviderInventoryRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Continuation))
        {
            return ValidateGraphUri(request.Continuation);
        }

        if (request.Mode == "delta" && !string.IsNullOrWhiteSpace(request.Cursor))
        {
            return ValidateGraphUri(request.Cursor);
        }

        return request.Scope == McopConstants.GroupInventoryScope
            ? new Uri(
                GraphOrigin,
                "/v1.0/groups/delta?$select=id,displayName,mail,mailEnabled,securityEnabled,groupTypes,membershipRule,membershipRuleProcessingState,onPremisesSyncEnabled")
            : new Uri(
                GraphOrigin,
                "/v1.0/users/delta?$select=id,displayName,userPrincipalName,mail,userType,accountEnabled,department,jobTitle,officeLocation,usageLocation,onPremisesSyncEnabled");
    }

    private static Uri DeviceInventoryUri(string scope) =>
        scope switch
        {
            McopConstants.ManagedDevicesInventoryScope =>
                new Uri(
                    GraphOrigin,
                    "/v1.0/deviceManagement/managedDevices?$top=100&$select=id,deviceName,managedDeviceName,managedDeviceOwnerType,managementState,enrolledDateTime,lastSyncDateTime,operatingSystem,osVersion,complianceState,model,manufacturer,serialNumber,userId,userDisplayName,userPrincipalName,azureADDeviceId,deviceEnrollmentType,isEncrypted,partnerReportedThreatState,managementAgent,deviceActionResults"),
            McopConstants.DirectoryDevicesInventoryScope =>
                new Uri(
                    GraphOrigin,
                    "/v1.0/devices?$top=100&$select=id,deviceId,displayName,accountEnabled,operatingSystem,operatingSystemVersion,trustType,isCompliant,isManaged,approximateLastSignInDateTime,registrationDateTime,profileType,deviceOwnership,onPremisesSyncEnabled"),
            McopConstants.AutopilotDevicesInventoryScope =>
                new Uri(
                    GraphOrigin,
                    "/v1.0/deviceManagement/windowsAutopilotDeviceIdentities?$top=100&$select=id,groupTag,serialNumber,manufacturer,model,enrollmentState,lastContactedDateTime,userPrincipalName,managedDeviceId,azureActiveDirectoryDeviceId,displayName"),
            McopConstants.DeviceComplianceInventoryScope =>
                new Uri(
                    GraphOrigin,
                    "/v1.0/deviceManagement/deviceCompliancePolicies?$top=100&$select=id,displayName,description,createdDateTime,lastModifiedDateTime,version"),
            McopConstants.DeviceConfigurationsInventoryScope =>
                new Uri(
                    GraphOrigin,
                    "/v1.0/deviceManagement/deviceConfigurations?$top=100&$select=id,displayName,description,createdDateTime,lastModifiedDateTime,version"),
            McopConstants.DeviceApplicationsInventoryScope =>
                new Uri(
                    GraphOrigin,
                    "/v1.0/deviceAppManagement/mobileApps?$top=100&$select=id,displayName,description,publisher,createdDateTime,lastModifiedDateTime,isFeatured,owner,developer,publishingState"),
            _ => throw new InvalidOperationException("Unknown Graph Devices scope.")
        };

    private static IReadOnlyList<string> DeviceInventoryPermissions(string scope) =>
        scope switch
        {
            McopConstants.ManagedDevicesInventoryScope =>
                ["DeviceManagementManagedDevices.Read.All"],
            McopConstants.DirectoryDevicesInventoryScope =>
                ["Device.Read.All"],
            McopConstants.AutopilotDevicesInventoryScope =>
                ["DeviceManagementServiceConfig.Read.All"],
            McopConstants.DeviceComplianceInventoryScope or
            McopConstants.DeviceConfigurationsInventoryScope =>
                ["DeviceManagementConfiguration.Read.All"],
            McopConstants.DeviceApplicationsInventoryScope =>
                ["DeviceManagementApps.Read.All"],
            _ => throw new InvalidOperationException("Unknown Graph Devices scope.")
        };

    private static Uri CollaborationGroupUri(string scope) =>
        scope switch
        {
            McopConstants.TeamsInventoryScope =>
                new Uri(
                    GraphOrigin,
                    "/v1.0/groups?$top=20&$select=id,displayName,description,mail,visibility,classification,createdDateTime,resourceProvisioningOptions"),
            McopConstants.ChannelsInventoryScope =>
                new Uri(
                    GraphOrigin,
                    "/v1.0/groups?$top=5&$select=id,displayName,resourceProvisioningOptions"),
            _ => throw new InvalidOperationException("Unknown Graph Collaboration scope.")
        };

    private static IReadOnlyList<string> CollaborationPermissions(string scope) =>
        scope switch
        {
            McopConstants.TeamsInventoryScope =>
                ["Group.Read.All", "Team.ReadBasic.All", "Sites.Read.All"],
            McopConstants.ChannelsInventoryScope =>
                ["Group.Read.All", "Channel.ReadBasic.All", "ChannelMember.Read.All"],
            McopConstants.SharePointInventoryScope =>
                ["Sites.Read.All", "Reports.Read.All"],
            McopConstants.OneDriveInventoryScope =>
                ["Reports.Read.All"],
            _ => throw new InvalidOperationException("Unknown Graph Collaboration scope.")
        };

    private static bool IsTeamBackedGroup(JsonElement group) =>
        ReadStringArray(group, "resourceProvisioningOptions")
            .Contains("Team", StringComparer.OrdinalIgnoreCase);

    private static ProviderInventoryObject MapDeviceInventoryObject(
        string scope,
        JsonElement item) =>
        scope switch
        {
            McopConstants.ManagedDevicesInventoryScope => MapManagedDevice(item),
            McopConstants.DirectoryDevicesInventoryScope => MapDirectoryDevice(item),
            McopConstants.AutopilotDevicesInventoryScope => MapAutopilotDevice(item),
            McopConstants.DeviceComplianceInventoryScope => MapDeviceMetadata(
                item,
                "device.compliancePolicy",
                ["description", "createdDateTime", "lastModifiedDateTime", "version"]),
            McopConstants.DeviceConfigurationsInventoryScope => MapDeviceMetadata(
                item,
                "device.configurationProfile",
                ["description", "createdDateTime", "lastModifiedDateTime", "version"]),
            McopConstants.DeviceApplicationsInventoryScope => MapDeviceMetadata(
                item,
                "device.application",
                [
                    "description",
                    "publisher",
                    "createdDateTime",
                    "lastModifiedDateTime",
                    "isFeatured",
                    "owner",
                    "developer",
                    "publishingState"
                ]),
            _ => throw new InvalidOperationException("Unknown Graph Devices scope.")
        };

    private static ProviderInventoryObject MapManagedDevice(JsonElement item)
    {
        var id = RequiredGraphId(item);
        var displayName = ReadString(item, "deviceName")
            ?? ReadString(item, "managedDeviceName")
            ?? id;
        var compliance = ReadString(item, "complianceState") ?? "unknown";
        var encrypted = ReadBoolean(item, "isEncrypted");
        var health = compliance.Equals("compliant", StringComparison.OrdinalIgnoreCase)
            && encrypted != false
                ? "healthy"
                : "attention";
        var risk = compliance.Equals("noncompliant", StringComparison.OrdinalIgnoreCase)
            || encrypted == false
                ? "high"
                : compliance.Equals("unknown", StringComparison.OrdinalIgnoreCase)
                    ? "medium"
                    : "low";
        var properties = SelectProperties(
            item,
            [
                "deviceName",
                "managedDeviceName",
                "managedDeviceOwnerType",
                "managementState",
                "enrolledDateTime",
                "lastSyncDateTime",
                "operatingSystem",
                "osVersion",
                "complianceState",
                "model",
                "manufacturer",
                "serialNumber",
                "userId",
                "userDisplayName",
                "userPrincipalName",
                "azureADDeviceId",
                "deviceEnrollmentType",
                "isEncrypted",
                "partnerReportedThreatState",
                "managementAgent",
                "deviceActionResults"
            ]);
        properties["recoveryKeyMaterialRetrieved"] = false;
        properties["hardwareHashRetrieved"] = false;
        properties["productKeyRetrieved"] = false;
        return new ProviderInventoryObject(
            id,
            "device.managed",
            displayName,
            displayName,
            ReadString(item, "managementState") ?? "managed",
            "intune",
            risk,
            health,
            true,
            false,
            properties,
            DeviceProviderVersion(item),
            false,
            "full",
            new Dictionary<string, string>
            {
                ["metadata"] = "complete",
                ["recoveryKeyMaterial"] = "notCollected",
                ["physicalActionCompletion"] = "unknown"
            });
    }

    private static ProviderInventoryObject MapDirectoryDevice(JsonElement item)
    {
        var id = RequiredGraphId(item);
        var enabled = ReadBoolean(item, "accountEnabled") != false;
        var compliant = ReadBoolean(item, "isCompliant");
        var properties = SelectProperties(
            item,
            [
                "deviceId",
                "accountEnabled",
                "operatingSystem",
                "operatingSystemVersion",
                "trustType",
                "isCompliant",
                "isManaged",
                "approximateLastSignInDateTime",
                "registrationDateTime",
                "profileType",
                "deviceOwnership",
                "onPremisesSyncEnabled"
            ]);
        return new ProviderInventoryObject(
            id,
            "device.directory",
            ReadString(item, "displayName") ?? id,
            ReadString(item, "deviceId"),
            enabled ? "active" : "disabled",
            ReadBoolean(item, "onPremisesSyncEnabled") == true ? "hybridOnPremises" : "entra",
            compliant == false ? "high" : "low",
            compliant == false ? "attention" : "healthy",
            enabled,
            false,
            properties,
            DeviceProviderVersion(item),
            false,
            "full",
            new Dictionary<string, string> { ["registrationMetadata"] = "complete" });
    }

    private static ProviderInventoryObject MapAutopilotDevice(JsonElement item)
    {
        var id = RequiredGraphId(item);
        var enrollmentState = ReadString(item, "enrollmentState") ?? "unknown";
        var properties = SelectProperties(
            item,
            [
                "groupTag",
                "serialNumber",
                "manufacturer",
                "model",
                "enrollmentState",
                "lastContactedDateTime",
                "userPrincipalName",
                "managedDeviceId",
                "azureActiveDirectoryDeviceId"
            ]);
        properties["hardwareHashRetrieved"] = false;
        properties["productKeyRetrieved"] = false;
        return new ProviderInventoryObject(
            id,
            "device.autopilotIdentity",
            ReadString(item, "displayName")
                ?? ReadString(item, "serialNumber")
                ?? id,
            ReadString(item, "serialNumber"),
            enrollmentState,
            "intune",
            enrollmentState.Equals("failed", StringComparison.OrdinalIgnoreCase) ? "high" : "low",
            enrollmentState.Equals("failed", StringComparison.OrdinalIgnoreCase) ? "attention" : "healthy",
            true,
            false,
            properties,
            DeviceProviderVersion(item),
            false,
            "full",
            new Dictionary<string, string>
            {
                ["enrollmentMetadata"] = "complete",
                ["sensitiveEnrollmentMaterial"] = "excluded"
            });
    }

    private static ProviderInventoryObject MapDeviceMetadata(
        JsonElement item,
        string objectType,
        IReadOnlyList<string> fields)
    {
        var id = RequiredGraphId(item);
        var properties = SelectProperties(item, fields);
        if (objectType == "device.application")
        {
            properties["packageContentRetrieved"] = false;
            properties["iconRetrieved"] = false;
        }

        return new ProviderInventoryObject(
            id,
            objectType,
            ReadString(item, "displayName") ?? id,
            null,
            objectType == "device.application"
                ? ReadString(item, "publishingState") ?? "unknown"
                : "active",
            "intune",
            "low",
            "healthy",
            true,
            false,
            properties,
            DeviceProviderVersion(item),
            false,
            "full",
            new Dictionary<string, string> { ["metadata"] = "complete" });
    }

    private static long DeviceProviderVersion(JsonElement item)
    {
        foreach (var field in new[] { "lastModifiedDateTime", "lastSyncDateTime", "lastContactedDateTime" })
        {
            if (ReadDateTimeOffset(item, field) is { } timestamp)
            {
                return Math.Max(1, timestamp.UtcDateTime.Ticks);
            }
        }

        return item.TryGetProperty("version", out var version)
            && version.ValueKind == JsonValueKind.Number
            && version.TryGetInt64(out var numeric)
                ? Math.Max(1, numeric)
                : 1;
    }

    private static ProviderInventoryObject MapTeam(
        JsonElement group,
        JsonElement? team,
        JsonElement? site)
    {
        var id = RequiredGraphId(group);
        var details = team;
        var visibility = details is { } value
            ? ReadString(value, "visibility")
            : ReadString(group, "visibility");
        var properties = SelectProperties(
            group,
            ["description", "mail", "classification", "createdDateTime", "resourceProvisioningOptions"]);
        properties["groupId"] = id;
        properties["visibility"] = visibility;
        properties["isArchived"] = details is { } archived
            ? ReadBoolean(archived, "isArchived")
            : null;
        properties["webUrl"] = details is { } web
            ? ReadString(web, "webUrl")
            : null;
        properties["settingsCoverage"] = team is null ? "partial" : "complete";
        properties["sharePointSiteId"] = site is { } linkedSite
            ? ReadString(linkedSite, "id")
            : null;
        properties["sharePointSiteUrl"] = site is { } linkedSiteUrl
            ? ReadString(linkedSiteUrl, "webUrl")
            : null;
        properties["sharePointLinkCoverage"] = site is null ? "unavailable" : "complete";
        properties["activityCoverage"] = "notCollected";
        properties["contentRetrieved"] = false;
        return GovernanceObject(
            id,
            "collaboration.team",
            details is { } display
                ? ReadString(display, "displayName") ?? ReadString(group, "displayName") ?? id
                : ReadString(group, "displayName") ?? id,
            false,
            string.Equals(visibility, "public", StringComparison.OrdinalIgnoreCase) ? "medium" : "low",
            properties);
    }

    private static ProviderInventoryObject MapTeamPolicy(
        JsonElement group,
        JsonElement? team)
    {
        var id = RequiredGraphId(group);
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["teamId"] = id,
            ["projectionType"] = "perTeamSettings",
            ["settingsCoverage"] = team is null ? "unavailable" : "complete",
            ["tenantPolicyCoverage"] = "unsupported",
            ["tenantPolicyReason"] = "Een actor-bound Microsoft Teams PowerShell-provider met twee resource-tokens is niet geconfigureerd."
        };
        if (team is { } details)
        {
            foreach (var property in new[]
                     {
                         "memberSettings",
                         "guestSettings",
                         "messagingSettings",
                         "funSettings",
                         "discoverySettings"
                     })
            {
                properties[property] = details.TryGetProperty(property, out var value)
                    ? value.Clone()
                    : null;
            }
        }

        return GovernanceObject(
            $"{id}:settings",
            "collaboration.teamPolicy",
            $"{ReadString(group, "displayName") ?? id} — team settings",
            false,
            team is null ? "medium" : "low",
            properties);
    }

    private static bool IsAllowedReportUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.Port != 443
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var host = uri.IdnHost;
        return host.Equals("graph.microsoft.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("reports.office.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".reports.office.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("reports.office365.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".reports.office365.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".office.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".office365.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> ReadCsvRowsAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var headerLine = await reader.ReadLineAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(headerLine) || headerLine.Length > 65_536)
        {
            return [];
        }

        var headers = ParseCsvLine(headerLine);
        var rows = new List<IReadOnlyDictionary<string, string>>();
        var reachedEnd = false;
        while (rows.Count < 100_000)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                reachedEnd = true;
                break;
            }

            if (line.Length > 65_536)
            {
                throw new InvalidDataException("Microsoft 365 report row exceeds the safe limit.");
            }

            var fields = ParseCsvLine(line);
            if (fields.Count == 1 && string.IsNullOrWhiteSpace(fields[0]))
            {
                continue;
            }

            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < headers.Count && index < fields.Count; index++)
            {
                row[headers[index]] = fields[index];
            }
            rows.Add(row);
        }

        if (!reachedEnd
            && await reader.ReadLineAsync(cancellationToken) is not null)
        {
            throw new InvalidDataException("Microsoft 365 report row limit exceeded.");
        }

        return rows;
    }

    private static IReadOnlyList<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"')
            {
                if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                {
                    current.Append('"');
                    index++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (character == ',' && !quoted)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(character);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }

    private static ProviderInventoryObject MapSharePointReportRow(
        IReadOnlyDictionary<string, string> row)
    {
        var siteUrl = ReportValue(row, "Site URL");
        var id = ReportValue(row, "Site Id")
            ?? siteUrl
            ?? DeterministicGuid.Create($"mcop:sharepoint-report:{string.Join('|', row.Values)}").ToString("D");
        var used = ReportLong(row, "Storage Used (Byte)");
        var allocated = ReportLong(row, "Storage Allocated (Byte)");
        var lastActivity = ReportDate(row, "Last Activity Date");
        var risk = allocated > 0 && used >= allocated * 9 / 10
            ? "high"
            : lastActivity < DateTimeOffset.UtcNow.AddDays(-90)
                ? "medium"
                : "low";
        return GovernanceObject(
            id,
            "collaboration.sharePointSite",
            ReportValue(row, "Site Name")
                ?? siteUrl
                ?? id,
            false,
            risk,
            new Dictionary<string, object?>
            {
                ["siteId"] = ReportValue(row, "Site Id"),
                ["siteUrl"] = siteUrl,
                ["ownerDisplayName"] = ReportValue(row, "Owner Display Name"),
                ["ownerPrincipalName"] = ReportValue(row, "Owner Principal Name"),
                ["isDeleted"] = ReportBoolean(row, "Is Deleted"),
                ["lastActivityDate"] = lastActivity,
                ["fileCount"] = ReportLong(row, "File Count"),
                ["activeFileCount"] = ReportLong(row, "Active File Count"),
                ["pageViewCount"] = ReportLong(row, "Page View Count"),
                ["storageUsedBytes"] = used,
                ["storageAllocatedBytes"] = allocated,
                ["template"] = ReportValue(row, "Root Web Template"),
                ["reportPeriod"] = ReportValue(row, "Report Period"),
                ["contentRetrieved"] = false
            });
    }

    private static ProviderInventoryObject MapOneDriveReportRow(
        IReadOnlyDictionary<string, string> row)
    {
        var siteUrl = ReportValue(row, "Site URL");
        var owner = ReportValue(row, "Owner Principal Name");
        var id = ReportValue(row, "Site Id")
            ?? siteUrl
            ?? owner
            ?? DeterministicGuid.Create($"mcop:onedrive-report:{string.Join('|', row.Values)}").ToString("D");
        var used = ReportLong(row, "Storage Used (Byte)");
        var allocated = ReportLong(row, "Storage Allocated (Byte)");
        var lastActivity = ReportDate(row, "Last Activity Date");
        var risk = allocated > 0 && used >= allocated * 9 / 10
            ? "high"
            : lastActivity < DateTimeOffset.UtcNow.AddDays(-90)
                ? "medium"
                : "low";
        return GovernanceObject(
            id,
            "collaboration.oneDriveAccount",
            $"{ReportValue(row, "Owner Display Name") ?? owner ?? id} — OneDrive",
            false,
            risk,
            new Dictionary<string, object?>
            {
                ["siteId"] = ReportValue(row, "Site Id"),
                ["siteUrl"] = siteUrl,
                ["ownerDisplayName"] = ReportValue(row, "Owner Display Name"),
                ["ownerPrincipalName"] = owner,
                ["isDeleted"] = ReportBoolean(row, "Is Deleted"),
                ["lastActivityDate"] = lastActivity,
                ["fileCount"] = ReportLong(row, "File Count"),
                ["activeFileCount"] = ReportLong(row, "Active File Count"),
                ["storageUsedBytes"] = used,
                ["storageAllocatedBytes"] = allocated,
                ["reportPeriod"] = ReportValue(row, "Report Period"),
                ["contentRetrieved"] = false
            });
    }

    private static string? ReportValue(
        IReadOnlyDictionary<string, string> row,
        string key) =>
        row.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static long ReportLong(
        IReadOnlyDictionary<string, string> row,
        string key) =>
        long.TryParse(
            ReportValue(row, key),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var value)
                ? value
                : 0;

    private static DateTimeOffset? ReportDate(
        IReadOnlyDictionary<string, string> row,
        string key) =>
        DateTimeOffset.TryParse(
            ReportValue(row, key),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var value)
                ? value
                : null;

    private static bool? ReportBoolean(
        IReadOnlyDictionary<string, string> row,
        string key) =>
        bool.TryParse(ReportValue(row, key), out var value)
            ? value
            : null;

    private static Uri GovernanceUri(string scope) =>
        new(
            GraphOrigin,
            scope switch
            {
                McopConstants.DirectoryRoleDefinitionsInventoryScope =>
                    "/v1.0/roleManagement/directory/roleDefinitions?$select=id,displayName,description,isBuiltIn,isEnabled,templateId,version",
                McopConstants.DirectoryRoleAssignmentsInventoryScope =>
                    "/v1.0/roleManagement/directory/roleAssignmentScheduleInstances?$select=id,principalId,roleDefinitionId,directoryScopeId,appScopeId,startDateTime,endDateTime,assignmentType,memberType,roleAssignmentOriginId,roleAssignmentScheduleId",
                McopConstants.DirectoryRoleEligibilitiesInventoryScope =>
                    "/v1.0/roleManagement/directory/roleEligibilityScheduleInstances?$select=id,principalId,roleDefinitionId,directoryScopeId,appScopeId,startDateTime,endDateTime,memberType,roleEligibilityScheduleId",
                McopConstants.AuthenticationMethodsInventoryScope =>
                    "/v1.0/reports/authenticationMethods/userRegistrationDetails?$select=id,userDisplayName,userPrincipalName,isAdmin,isMfaCapable,isMfaRegistered,isPasswordlessCapable,isSsprCapable,isSsprEnabled,isSsprRegistered,methodsRegistered,systemPreferredAuthenticationMethods",
                McopConstants.GuestsInventoryScope =>
                    "/v1.0/users?$filter=userType%20eq%20%27Guest%27&$select=id,displayName,userPrincipalName,mail,userType,accountEnabled,externalUserState,externalUserStateChangeDateTime,createdDateTime",
                McopConstants.ConditionalAccessInventoryScope =>
                    "/v1.0/identity/conditionalAccess/policies?$select=id,displayName,state,createdDateTime,modifiedDateTime,conditions,grantControls,sessionControls,templateId",
                McopConstants.AccessReviewsInventoryScope =>
                    "/v1.0/identityGovernance/accessReviews/definitions?$select=id,displayName,status,createdDateTime,lastModifiedDateTime,scope,reviewers,settings,instanceEnumerationScope",
                McopConstants.ApplicationsInventoryScope =>
                    "/v1.0/applications?$select=id,appId,displayName,signInAudience,publisherDomain,verifiedPublisher,createdDateTime,passwordCredentials,keyCredentials,requiredResourceAccess",
                McopConstants.ServicePrincipalsInventoryScope =>
                    "/v1.0/servicePrincipals?$select=id,appId,displayName,servicePrincipalType,accountEnabled,appOwnerOrganizationId,appRoleAssignmentRequired,createdDateTime&$expand=appRoleAssignments($select=id,principalId,resourceId,appRoleId,createdDateTime)",
                McopConstants.ConsentGrantsInventoryScope =>
                    "/v1.0/oauth2PermissionGrants",
                McopConstants.M365ServiceHealthInventoryScope =>
                    "/v1.0/admin/serviceAnnouncement/healthOverviews?$top=50&$select=id,service,status&$expand=issues($select=id,startDateTime,endDateTime,lastModifiedDateTime,title,impactDescription,classification,origin,status,service,feature,featureGroup,isResolved)",
                McopConstants.DefenderIncidentsInventoryScope =>
                    "/v1.0/security/incidents?$top=100&$select=id,displayName,createdDateTime,lastUpdateDateTime,status,severity,classification,determination,assignedTo,incidentWebUrl,redirectIncidentId,customTags,systemTags",
                McopConstants.DefenderAlertsInventoryScope =>
                    "/v1.0/security/alerts_v2?$top=100&$select=id,title,status,severity,category,serviceSource,detectionSource,createdDateTime,lastUpdateDateTime,resolvedDateTime,firstActivityDateTime,lastActivityDateTime,incidentWebUrl,alertWebUrl,mitreTechniques",
                McopConstants.PurviewCasesInventoryScope =>
                    "/v1.0/security/cases/ediscoveryCases?$top=100&$select=id,displayName,externalId,status,createdDateTime,lastModifiedDateTime,closedDateTime",
                McopConstants.PurviewRetentionInventoryScope =>
                    "/v1.0/security/labels/retentionLabels",
                _ => throw new InvalidOperationException("Unknown Graph governance scope.")
            });

    private static IReadOnlyList<string> GovernancePermissions(string scope) =>
        scope switch
        {
            McopConstants.DirectoryRoleDefinitionsInventoryScope => ["RoleManagement.Read.Directory"],
            McopConstants.DirectoryRoleAssignmentsInventoryScope => ["RoleAssignmentSchedule.Read.Directory"],
            McopConstants.DirectoryRoleEligibilitiesInventoryScope => ["RoleEligibilitySchedule.Read.Directory"],
            McopConstants.AuthenticationMethodsInventoryScope => ["AuditLog.Read.All"],
            McopConstants.GuestsInventoryScope => ["User.Read.All"],
            McopConstants.ConditionalAccessInventoryScope => ["Policy.Read.All"],
            McopConstants.AccessReviewsInventoryScope => ["AccessReview.Read.All"],
            McopConstants.ApplicationsInventoryScope or
            McopConstants.ServicePrincipalsInventoryScope => ["Application.Read.All"],
            McopConstants.ConsentGrantsInventoryScope => ["Directory.Read.All"],
            McopConstants.M365ServiceHealthInventoryScope => ["ServiceHealth.Read.All"],
            McopConstants.DefenderIncidentsInventoryScope => ["SecurityIncident.Read.All"],
            McopConstants.DefenderAlertsInventoryScope => ["SecurityAlert.Read.All"],
            McopConstants.PurviewCasesInventoryScope => ["eDiscovery.Read.All"],
            McopConstants.PurviewRetentionInventoryScope => ["RecordsManagement.Read.All"],
            _ => throw new InvalidOperationException("Unknown Graph governance scope.")
        };

    private static IReadOnlyList<ProviderInventoryObject> MapGovernanceItem(
        string scope,
        JsonElement item) =>
        scope switch
        {
            McopConstants.DirectoryRoleDefinitionsInventoryScope =>
                [MapGovernanceObject(item, "identity.directoryRole", ReadString(item, "displayName"), true,
                    ["description", "isBuiltIn", "isEnabled", "templateId", "version"])],
            McopConstants.DirectoryRoleAssignmentsInventoryScope =>
                [MapGovernanceObject(item, "identity.roleAssignment", "Active directory role assignment", true,
                    ["principalId", "roleDefinitionId", "directoryScopeId", "appScopeId", "startDateTime", "endDateTime", "assignmentType", "memberType", "roleAssignmentOriginId", "roleAssignmentScheduleId"])],
            McopConstants.DirectoryRoleEligibilitiesInventoryScope =>
                [MapGovernanceObject(item, "identity.roleEligibility", "Eligible directory role assignment", true,
                    ["principalId", "roleDefinitionId", "directoryScopeId", "appScopeId", "startDateTime", "endDateTime", "memberType", "roleEligibilityScheduleId"])],
            McopConstants.AuthenticationMethodsInventoryScope =>
                [MapAuthenticationRegistration(item)],
            McopConstants.GuestsInventoryScope =>
                [MapGuest(item)],
            McopConstants.ConditionalAccessInventoryScope =>
                [MapConditionalAccess(item)],
            McopConstants.AccessReviewsInventoryScope =>
                [MapGovernanceObject(item, "identity.accessReview", ReadString(item, "displayName"), false,
                    ["status", "createdDateTime", "lastModifiedDateTime", "scope", "reviewers", "settings", "instanceEnumerationScope"])],
            McopConstants.ApplicationsInventoryScope =>
                MapApplication(item),
            McopConstants.ServicePrincipalsInventoryScope =>
                MapServicePrincipal(item),
            McopConstants.ConsentGrantsInventoryScope =>
                [MapConsentGrant(item)],
            McopConstants.M365ServiceHealthInventoryScope =>
                MapM365ServiceHealth(item),
            McopConstants.DefenderIncidentsInventoryScope =>
                [MapSecurityMetadata(
                    item,
                    "security.defenderIncident",
                    ReadString(item, "displayName"),
                    [
                        "status",
                        "severity",
                        "classification",
                        "determination",
                        "createdDateTime",
                        "lastUpdateDateTime",
                        "redirectIncidentId",
                        "customTags",
                        "systemTags"
                    ],
                    "microsoftDefenderXdr")],
            McopConstants.DefenderAlertsInventoryScope =>
                [MapSecurityMetadata(
                    item,
                    "security.defenderAlert",
                    ReadString(item, "title"),
                    [
                        "status",
                        "severity",
                        "category",
                        "serviceSource",
                        "detectionSource",
                        "createdDateTime",
                        "lastUpdateDateTime",
                        "resolvedDateTime",
                        "firstActivityDateTime",
                        "lastActivityDateTime",
                        "mitreTechniques"
                    ],
                    "microsoftDefenderXdr")],
            McopConstants.PurviewCasesInventoryScope =>
                [MapSecurityMetadata(
                    item,
                    "security.purviewCase",
                    ReadString(item, "displayName"),
                    [
                        "externalId",
                        "status",
                        "createdDateTime",
                        "lastModifiedDateTime",
                        "closedDateTime"
                    ],
                    "microsoftPurview",
                    restricted: true)],
            McopConstants.PurviewRetentionInventoryScope =>
                [MapSecurityMetadata(
                    item,
                    "security.purviewRetentionLabel",
                    ReadString(item, "displayName"),
                    [
                        "descriptionForAdmins",
                        "behaviorDuringRetentionPeriod",
                        "actionAfterRetentionPeriod",
                        "retentionTrigger",
                        "retentionDuration",
                        "defaultRecordBehavior",
                        "createdDateTime",
                        "lastModifiedDateTime"
                    ],
                    "microsoftPurview",
                    restricted: true)],
            _ => []
        };

    private static IReadOnlyList<ProviderInventoryObject> MapM365ServiceHealth(
        JsonElement item)
    {
        var serviceId = RequiredGraphId(item);
        var service = ReadString(item, "service") ?? serviceId;
        var status = ReadString(item, "status") ?? "unknown";
        var result = new List<ProviderInventoryObject>
        {
            new(
                $"service:{serviceId}",
                "service.m365Health",
                service,
                service,
                status,
                "microsoft365ServiceHealth",
                ServiceRisk(status),
                ServiceHealth(status),
                true,
                false,
                new Dictionary<string, object?>
                {
                    ["kind"] = "serviceOverview",
                    ["service"] = service,
                    ["status"] = status,
                    ["sourceAuthority"] = "Microsoft 365 Service Health",
                    ["absenceIsProofOfHealth"] = false
                },
                1,
                CollectionMethod: "graph-v1-service-health",
                Coverage: new Dictionary<string, string>
                {
                    ["metadata"] = "complete",
                    ["vendorPosts"] = "notCollected"
                })
        };
        if (!item.TryGetProperty("issues", out var issues)
            || issues.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var issue in issues.EnumerateArray().Take(100))
        {
            var issueId = RequiredGraphId(issue);
            var issueStatus = ReadString(issue, "status") ?? "unknown";
            var properties = SelectProperties(
                issue,
                [
                    "startDateTime",
                    "endDateTime",
                    "lastModifiedDateTime",
                    "impactDescription",
                    "classification",
                    "origin",
                    "status",
                    "service",
                    "feature",
                    "featureGroup",
                    "isResolved"
                ]);
            properties["kind"] = "serviceIssue";
            properties["sourceAuthority"] = "Microsoft 365 Service Health";
            properties["vendorPostsCollected"] = false;
            result.Add(new ProviderInventoryObject(
                $"issue:{issueId}",
                "service.m365Health",
                ReadString(issue, "title") ?? issueId,
                issueId,
                issueStatus,
                "microsoft365ServiceHealth",
                ServiceRisk(issueStatus),
                ServiceHealth(issueStatus),
                true,
                false,
                properties,
                1,
                CollectionMethod: "graph-v1-service-health",
                Coverage: new Dictionary<string, string>
                {
                    ["metadata"] = "complete",
                    ["vendorPosts"] = "notCollected"
                }));
        }

        return result;
    }

    private static ProviderInventoryObject MapSecurityMetadata(
        JsonElement item,
        string objectType,
        string? displayName,
        IReadOnlyList<string> fields,
        string source,
        bool restricted = false)
    {
        var id = RequiredGraphId(item);
        var status = ReadString(item, "status") ?? "unknown";
        var severity = ReadString(item, "severity") ?? "unknown";
        var risk = SeverityRisk(severity);
        var properties = SelectProperties(item, fields);
        properties["sourceAuthority"] = source;
        properties["contentCollected"] = false;
        properties["classification"] = restricted ? "restricted" : "confidential";
        return new ProviderInventoryObject(
            id,
            objectType,
            displayName ?? id,
            id,
            status,
            source,
            risk,
            risk == "high" ? "attention" : "healthy",
            true,
            risk == "high",
            properties,
            1,
            CollectionMethod: "graph-v1-security-metadata",
            Coverage: new Dictionary<string, string>
            {
                ["metadata"] = "complete",
                ["content"] = "notCollected"
            });
    }

    private static string SeverityRisk(string severity) =>
        severity.ToLowerInvariant() switch
        {
            "high" or "critical" => "high",
            "medium" => "medium",
            _ => "low"
        };

    private static string ServiceRisk(string status) =>
        status.ToLowerInvariant() switch
        {
            "serviceinterruption" or "extendedrecovery" => "high",
            "servicedegradation" or "investigating" or "restoringservice" => "medium",
            _ => "low"
        };

    private static string ServiceHealth(string status) =>
        ServiceRisk(status) == "low" ? "healthy" : "attention";

    private static ProviderInventoryObject MapAuthenticationRegistration(JsonElement item)
    {
        var isAdmin = ReadBoolean(item, "isAdmin") == true;
        var strong = ReadBoolean(item, "isMfaCapable") == true
            && ReadBoolean(item, "isMfaRegistered") == true;
        return MapGovernanceObject(
            item,
            "identity.authenticationRegistration",
            ReadString(item, "userDisplayName"),
            isAdmin,
            [
                "userPrincipalName",
                "isAdmin",
                "isMfaCapable",
                "isMfaRegistered",
                "isPasswordlessCapable",
                "isSsprCapable",
                "isSsprEnabled",
                "isSsprRegistered",
                "methodsRegistered",
                "systemPreferredAuthenticationMethods"
            ],
            isAdmin && !strong ? "high" : "low");
    }

    private static ProviderInventoryObject MapGuest(JsonElement item)
    {
        var state = ReadString(item, "externalUserState");
        return MapGovernanceObject(
            item,
            "identity.guest",
            ReadString(item, "displayName"),
            false,
            [
                "userPrincipalName",
                "mail",
                "userType",
                "accountEnabled",
                "externalUserState",
                "externalUserStateChangeDateTime",
                "createdDateTime"
            ],
            string.Equals(state, "Accepted", StringComparison.OrdinalIgnoreCase) ? "low" : "medium");
    }

    private static ProviderInventoryObject MapConditionalAccess(JsonElement item)
    {
        var state = ReadString(item, "state");
        return MapGovernanceObject(
            item,
            "identity.conditionalAccessPolicy",
            ReadString(item, "displayName"),
            true,
            ["state", "createdDateTime", "modifiedDateTime", "conditions", "grantControls", "sessionControls", "templateId"],
            string.Equals(state, "enabled", StringComparison.OrdinalIgnoreCase) ? "low" : "medium");
    }

    private static IReadOnlyList<ProviderInventoryObject> MapApplication(JsonElement item)
    {
        var applicationId = RequiredGraphId(item);
        var result = new List<ProviderInventoryObject>
        {
            MapGovernanceObject(
                item,
                "identity.application",
                ReadString(item, "displayName"),
                false,
                ["appId", "signInAudience", "publisherDomain", "verifiedPublisher", "createdDateTime", "requiredResourceAccess"])
        };
        foreach (var (kind, property) in new[] { ("password", "passwordCredentials"), ("certificate", "keyCredentials") })
        {
            if (!item.TryGetProperty(property, out var credentials)
                || credentials.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var credential in credentials.EnumerateArray())
            {
                var keyId = ReadString(credential, "keyId");
                if (string.IsNullOrWhiteSpace(keyId))
                {
                    continue;
                }

                var end = ReadDateTimeOffset(credential, "endDateTime");
                var days = end is null ? null : (int?)Math.Floor((end.Value - DateTimeOffset.UtcNow).TotalDays);
                var risk = days is < 0 or <= 30 ? "high" : days <= 90 ? "medium" : "low";
                result.Add(new ProviderInventoryObject(
                    $"{applicationId}:{keyId}",
                    "identity.applicationCredential",
                    $"{ReadString(item, "displayName") ?? applicationId} — {ReadString(credential, "displayName") ?? kind}",
                    null,
                    "active",
                    "cloud",
                    risk,
                    risk == "high" ? "attention" : "healthy",
                    true,
                    false,
                    new Dictionary<string, object?>
                    {
                        ["applicationId"] = applicationId,
                        ["credentialType"] = kind,
                        ["keyId"] = keyId,
                        ["displayName"] = ReadString(credential, "displayName"),
                        ["startDateTime"] = ReadDateTimeOffset(credential, "startDateTime"),
                        ["endDateTime"] = end,
                        ["hint"] = ReadString(credential, "hint"),
                        ["daysRemaining"] = days,
                        ["lifecycleState"] = days is < 0 ? "expired" : days <= 30 ? "expiring" : "valid"
                    },
                    1,
                    false,
                    "full",
                    new Dictionary<string, string> { ["metadata"] = "complete", ["secretMaterial"] = "notCollected" }));
            }
        }

        return result;
    }

    private static ProviderInventoryObject MapConsentGrant(JsonElement item)
    {
        var properties = SelectProperties(
            item,
            ["clientId", "consentType", "principalId", "resourceId"]);
        properties["grantType"] = "delegated";
        properties["scopes"] = (ReadString(item, "scope") ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return GovernanceObject(
            RequiredGraphId(item),
            "identity.delegatedConsentGrant",
            "Delegated OAuth consent grant",
            string.Equals(ReadString(item, "consentType"), "AllPrincipals", StringComparison.OrdinalIgnoreCase),
            "medium",
            properties);
    }

    private static IReadOnlyList<ProviderInventoryObject> MapServicePrincipal(JsonElement item)
    {
        var servicePrincipalId = RequiredGraphId(item);
        var displayName = ReadString(item, "displayName") ?? servicePrincipalId;
        var result = new List<ProviderInventoryObject>
        {
            MapGovernanceObject(
                item,
                "identity.servicePrincipal",
                displayName,
                false,
                [
                    "appId",
                    "servicePrincipalType",
                    "accountEnabled",
                    "appOwnerOrganizationId",
                    "appRoleAssignmentRequired",
                    "createdDateTime",
                    "appRoleAssignments"
                ])
        };
        if (!item.TryGetProperty("appRoleAssignments", out var assignments)
            || assignments.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var assignment in assignments.EnumerateArray())
        {
            var assignmentId = ReadString(assignment, "id");
            if (string.IsNullOrWhiteSpace(assignmentId))
            {
                continue;
            }

            var properties = SelectProperties(
                assignment,
                ["principalId", "resourceId", "appRoleId", "createdDateTime"]);
            properties["grantType"] = "application";
            properties["clientId"] = servicePrincipalId;
            result.Add(GovernanceObject(
                assignmentId,
                "identity.applicationConsentGrant",
                $"{displayName} — application consent",
                true,
                "high",
                properties));
        }

        return result;
    }

    private static ProviderInventoryObject MapGovernanceObject(
        JsonElement item,
        string objectType,
        string? displayName,
        bool privileged,
        IReadOnlyList<string> fields,
        string risk = "low") =>
        GovernanceObject(
            RequiredGraphId(item),
            objectType,
            displayName ?? RequiredGraphId(item),
            privileged,
            risk,
            SelectProperties(item, fields));

    private static ProviderInventoryObject GovernanceObject(
        string externalId,
        string objectType,
        string displayName,
        bool privileged,
        string risk,
        IReadOnlyDictionary<string, object?> properties) =>
        new(
            externalId,
            objectType,
            displayName,
            null,
            "active",
            "cloud",
            risk,
            risk == "high" ? "attention" : "healthy",
            true,
            privileged,
            properties,
            1,
            false,
            "full",
            new Dictionary<string, string> { ["metadata"] = "complete" });

    private static Dictionary<string, object?> SelectProperties(
        JsonElement item,
        IReadOnlyList<string> fields)
    {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            properties[field] = item.TryGetProperty(field, out var value)
                ? value.Clone()
                : null;
        }
        return properties;
    }

    private static string RequiredGraphId(JsonElement item) =>
        ReadString(item, "id") ?? throw new JsonException("Graph object id is missing.");

    private static DateTimeOffset? ReadDateTimeOffset(JsonElement value, string property) =>
        value.TryGetProperty(property, out var element)
        && element.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(element.GetString(), out var parsed)
            ? parsed
            : null;

    private static Uri ValidateGraphUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(uri.Host, GraphOrigin.Host, StringComparison.OrdinalIgnoreCase)
            || uri.Port != 443
            || !uri.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Graph URL is outside the allowlist.");
        }

        return uri;
    }

    private static ProviderInventoryObject MapUser(JsonElement user)
    {
        var id = user.GetProperty("id").GetString() ?? throw new JsonException("Graph user id is missing.");
        var removed = user.TryGetProperty("@removed", out _);
        var accountEnabled = !removed
            && user.TryGetProperty("accountEnabled", out var accountEnabledProperty)
            && accountEnabledProperty.ValueKind is JsonValueKind.True;
        var displayName = ReadString(user, "displayName") ?? id;
        var upn = ReadString(user, "userPrincipalName");
        var userType = ReadString(user, "userType");
        var onPremisesSyncEnabled = ReadBoolean(user, "onPremisesSyncEnabled");
        var sourceOfAuthority = string.Equals(userType, "Guest", StringComparison.OrdinalIgnoreCase)
            ? "external"
            : onPremisesSyncEnabled == true
                ? "hybridOnPremises"
                : onPremisesSyncEnabled == false
                    ? "cloud"
                    : "unknown";
        var properties = new Dictionary<string, object?>
        {
            ["userPrincipalName"] = upn,
            ["mail"] = ReadString(user, "mail"),
            ["userType"] = userType,
            ["department"] = ReadString(user, "department"),
            ["jobTitle"] = ReadString(user, "jobTitle"),
            ["officeLocation"] = ReadString(user, "officeLocation"),
            ["usageLocation"] = ReadString(user, "usageLocation"),
            ["onPremisesSyncEnabled"] = onPremisesSyncEnabled,
            ["removed"] = removed
        };
        return new ProviderInventoryObject(
            id,
            "identity.user",
            displayName,
            upn,
            removed ? "deleted" : accountEnabled ? "active" : "disabled",
            sourceOfAuthority,
            null,
            removed ? "attention" : "healthy",
            accountEnabled,
            false,
            properties,
            1,
            removed,
            "delta",
            new Dictionary<string, string>
            {
                ["manager"] = "unknown",
                ["directMembership"] = "unknown",
                ["transitiveMembership"] = "unknown"
            });
    }

    private static ProviderInventoryObject MapGroup(JsonElement group)
    {
        var id = group.GetProperty("id").GetString() ?? throw new JsonException("Graph group id is missing.");
        var removed = group.TryGetProperty("@removed", out _);
        var groupTypes = ReadStringArray(group, "groupTypes");
        var mailEnabled = ReadBoolean(group, "mailEnabled") == true;
        var securityEnabled = ReadBoolean(group, "securityEnabled") == true;
        var membershipRule = ReadString(group, "membershipRule");
        var onPremisesSyncEnabled = ReadBoolean(group, "onPremisesSyncEnabled");
        var membershipType = string.IsNullOrWhiteSpace(membershipRule) ? "assigned" : "dynamic";
        var groupKind = groupTypes.Contains("Unified", StringComparer.OrdinalIgnoreCase)
            ? "microsoft365"
            : mailEnabled && !securityEnabled
                ? "distribution"
                : mailEnabled && securityEnabled
                    ? "mailEnabledSecurity"
                    : "security";
        var source = onPremisesSyncEnabled == true
            ? "hybridOnPremises"
            : onPremisesSyncEnabled == false
                ? "cloud"
                : "unknown";
        var readOnly = membershipType == "dynamic"
            || source != "cloud"
            || groupKind is "distribution" or "mailEnabledSecurity";
        var properties = new Dictionary<string, object?>
        {
            ["mail"] = ReadString(group, "mail"),
            ["mailEnabled"] = mailEnabled,
            ["securityEnabled"] = securityEnabled,
            ["groupTypes"] = groupTypes,
            ["groupKind"] = groupKind,
            ["membershipType"] = membershipType,
            ["membershipRuleProcessingState"] = ReadString(group, "membershipRuleProcessingState"),
            ["onPremisesSyncEnabled"] = onPremisesSyncEnabled,
            ["readOnly"] = readOnly,
            ["removed"] = removed
        };
        return new ProviderInventoryObject(
            id,
            "identity.group",
            ReadString(group, "displayName") ?? id,
            ReadString(group, "mail"),
            removed ? "deleted" : "active",
            source,
            null,
            removed || readOnly ? "attention" : "healthy",
            !removed,
            false,
            properties,
            1,
            removed,
            "delta",
            new Dictionary<string, string>
            {
                ["owners"] = "unknown",
                ["directMembership"] = group.TryGetProperty("members@delta", out _) ? "partial" : "unknown",
                ["transitiveMembership"] = "unknown"
            });
    }

    private static ProviderDiagnosticResult DiagnosticFailure(
        ProviderObservedState observed,
        HttpResponseMessage response)
    {
        var error = NormalizeStatus(response);
        return new ProviderDiagnosticResult(
            error.Code == "tokenExpired" ? "reauthenticationRequired" : "degraded",
            "v1.0-rest",
            observed with { LiveWritesEnabled = false },
            [$"{error.Code}: {error.SafeMessage}"],
            DateTimeOffset.UtcNow);
    }

    private static async Task<ProviderInventoryPage> ErrorFromResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeStatus(response);
        string? graphCode = null;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            graphCode = document.RootElement.GetProperty("error").GetProperty("code").GetString();
        }
        catch (JsonException)
        {
            // Status-based normalized error remains authoritative and safe.
        }

        var error = NormalizeGraphCode(normalized, graphCode) with
        {
            TechnicalReference = RequestReference(response)
        };
        return new ProviderInventoryPage([], null, null, error, false, true);
    }

    private static NormalizedProviderError NormalizeGraphCode(
        NormalizedProviderError normalized,
        string? graphCode) =>
        graphCode switch
        {
            "AadPremiumLicenseRequired"
                or "Authentication_RequestFromNonPremiumTenantOrB2CTenant" =>
                normalized with
                {
                    Category = "licensing",
                    Code = graphCode,
                    SafeMessage = "De vereiste Microsoft Entra-licentie ontbreekt voor deze providercollectie.",
                    Retryable = false
                },
            "Authorization_RequestDenied" or "Unauthorized" =>
                normalized with
                {
                    Category = "authorization",
                    Code = graphCode,
                    SafeMessage = "De vereiste Microsoftrol, providerpermission of workloadtoegang ontbreekt.",
                    Retryable = false
                },
            null or "" => normalized,
            _ => normalized with { Code = graphCode }
        };

    private static NormalizedProviderError NormalizeStatus(HttpResponseMessage response) =>
        response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new(
                "authentication",
                "tokenExpired",
                "Microsoft Graph vereist opnieuw aanmelden.",
                false,
                null,
                McopConstants.GraphProviderCode,
                RequestReference(response)),
            HttpStatusCode.Forbidden => new(
                "authorization",
                "missingPermission",
                "De vereiste Microsoft Graph-permission ontbreekt.",
                false,
                null,
                McopConstants.GraphProviderCode,
                RequestReference(response)),
            HttpStatusCode.TooManyRequests => new(
                "throttling",
                "TooManyRequests",
                "Microsoft Graph throttlet de request; Retry-After is toegepast.",
                true,
                RetryAfterSeconds(response),
                McopConstants.GraphProviderCode,
                RequestReference(response)),
            HttpStatusCode.ServiceUnavailable => new(
                "provider",
                "serviceUnavailable",
                "Microsoft Graph is tijdelijk niet beschikbaar.",
                true,
                RetryAfterSeconds(response),
                McopConstants.GraphProviderCode,
                RequestReference(response)),
            _ => new(
                "provider",
                "graphRequestFailed",
                "Microsoft Graph heeft de request geweigerd.",
                false,
                null,
                McopConstants.GraphProviderCode,
                RequestReference(response))
        };

    private static ProviderInventoryPage Error(
        string category,
        string code,
        string message,
        bool retryable) =>
        new(
            [],
            null,
            null,
            new NormalizedProviderError(
                category,
                code,
                message,
                retryable,
                null,
                McopConstants.GraphProviderCode,
                null),
            false,
            true);

    private static ProviderLicenseInventoryPage LicenseError(
        string category,
        string code,
        string message,
        bool retryable,
        int? retryAfterSeconds = null) =>
        new(
            [],
            [],
            null,
            new NormalizedProviderError(
                category,
                code,
                message,
                retryable,
                retryAfterSeconds,
                McopConstants.GraphProviderCode,
                null),
            true);

    private static ProviderLicenseInventoryPage LicenseError(NormalizedProviderError error) =>
        new([], [], null, error, true);

    private static int? RetryAfterSeconds(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return Math.Max(0, (int)Math.Ceiling(delta.TotalSeconds));
        }

        if (response.Headers.RetryAfter?.Date is { } date)
        {
            return Math.Max(0, (int)Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds));
        }

        return null;
    }

    private static string? RequestReference(HttpResponseMessage response) =>
        response.Headers.TryGetValues("request-id", out var values) ? values.FirstOrDefault() : null;

    private static IReadOnlyList<string> DeserializeStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? ReadString(JsonElement value, string property) =>
        value.TryGetProperty(property, out var result) && result.ValueKind == JsonValueKind.String
            ? result.GetString()
            : null;

    private static bool? ReadBoolean(JsonElement value, string property) =>
        value.TryGetProperty(property, out var result)
            ? result.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;

    private static IReadOnlyList<string> ReadStringArray(JsonElement value, string property) =>
        value.TryGetProperty(property, out var result) && result.ValueKind == JsonValueKind.Array
            ? result.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .ToArray()
            : [];

    private static string RequiredString(IReadOnlyDictionary<string, object?> values, string name)
    {
        if (!values.TryGetValue(name, out var value))
        {
            throw new ProviderIdentityActionException("parameterInvalid", $"Parameter {name} ontbreekt.");
        }

        var text = value is JsonElement element && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : value?.ToString();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ProviderIdentityActionException("parameterInvalid", $"Parameter {name} is ongeldig.");
        }

        return text;
    }

    private static string RequiredGuidString(
        IReadOnlyDictionary<string, object?> values,
        string name)
    {
        var text = RequiredString(values, name);
        return Guid.TryParse(text, out var parsed)
            ? parsed.ToString("D")
            : throw new ProviderIdentityActionException(
                "parameterInvalid",
                $"Parameter {name} moet een geldige GUID zijn.");
    }

    private static IReadOnlyList<string> OptionalGuidStringArray(
        IReadOnlyDictionary<string, object?> values,
        string name)
    {
        if (!values.TryGetValue(name, out var value) || value is null)
        {
            return [];
        }

        IEnumerable<string?> raw = value switch
        {
            JsonElement { ValueKind: JsonValueKind.Array } element => element.EnumerateArray()
                .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null),
            IEnumerable<string> strings => strings,
            _ => throw new ProviderIdentityActionException(
                "parameterInvalid",
                $"Parameter {name} moet een lijst zijn.")
        };
        var result = new List<string>();
        foreach (var text in raw)
        {
            if (!Guid.TryParse(text, out var parsed))
            {
                throw new ProviderIdentityActionException(
                    "parameterInvalid",
                    $"Parameter {name} bevat een ongeldige GUID.");
            }

            result.Add(parsed.ToString("D"));
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyDictionary<string, object?> ApprovedProfileBody(
        IReadOnlyDictionary<string, object?> parameters,
        bool allowEmpty = false)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in new[] { "department", "jobTitle", "officeLocation" })
        {
            if (!parameters.TryGetValue(field, out var value))
            {
                continue;
            }

            result[field] = value is JsonElement element
                ? element.ValueKind == JsonValueKind.Null ? null : element.GetString()
                : value;
        }

        if (result.Count == 0 && !allowEmpty)
        {
            throw new ProviderIdentityActionException("parameterInvalid", "Geef ten minste één goedgekeurd profielveld op.");
        }

        return result;
    }

    private static string? OptionalString(object? value, string name)
    {
        if (value is null || value is JsonElement { ValueKind: JsonValueKind.Null })
        {
            return null;
        }

        var text = value is JsonElement element && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : value.ToString();
        return string.IsNullOrWhiteSpace(text)
            ? throw new ProviderIdentityActionException("parameterInvalid", $"Parameter {name} is ongeldig.")
            : text;
    }

    private sealed record DirectoryReference(string ExternalId, string ObjectType);

    private sealed record ManagerCollectionResult(
        DirectoryReference? Item,
        bool Complete,
        string? Reason);

    private sealed record RelationshipCollectionResult(
        IReadOnlyList<DirectoryReference> Items,
        bool Complete,
        string? Reason);

    private sealed record LicenseSkuResult(
        IReadOnlyList<ProviderLicenseSku> Skus,
        NormalizedProviderError? Error);

    private sealed record LicenseDetailResult(
        IReadOnlyDictionary<string, IReadOnlyList<ProviderLicenseServicePlan>> BySkuId,
        NormalizedProviderError? Error);
}
