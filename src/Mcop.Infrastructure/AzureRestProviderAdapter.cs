using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.Extensions.Configuration;

namespace Mcop.Infrastructure;

public sealed class AzureRestProviderAdapter(
    IHttpClientFactory httpClientFactory,
    IAzureTokenProvider tokenProvider,
    IConfiguration? configuration = null) : IProviderAdapter, IAzureProviderAdapter
{
    private const string ManagementOrigin = "https://management.azure.com";
    private const string ResourceGraphApiVersion = "2024-04-01";
    private const string SubscriptionApiVersion = "2022-12-01";
    private const string ComputeApiVersion = "2025-04-01";
    private const string PermissionsApiVersion = "2022-04-01";
    private const string LocksApiVersion = "2016-09-01";
    private const string BudgetApiVersion = "2024-08-01";
    private const string CostManagementApiVersion = "2025-03-01";
    private const string ResourceHealthApiVersion = "2025-05-01";
    private const string SentinelApiVersion = "2025-06-01";
    private readonly TimeSpan longRunningOperationDeadline = TimeSpan.FromSeconds(
        int.TryParse(configuration?["MCOP_AZURE_LRO_TIMEOUT_SECONDS"], out var configuredSeconds)
            ? Math.Clamp(configuredSeconds, 1, 3600)
            : 600);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] RequiredVmActions =
    [
        "Microsoft.Compute/virtualMachines/read",
        "Microsoft.Compute/virtualMachines/instanceView/read",
        "Microsoft.Compute/virtualMachines/start/action",
        "Microsoft.Compute/virtualMachines/deallocate/action",
        "Microsoft.Compute/virtualMachines/restart/action"
    ];
    private static readonly string[] RequiredGovernanceReadActions =
    [
        "Microsoft.Authorization/roleAssignments/read",
        "Microsoft.Authorization/roleDefinitions/read",
        "Microsoft.Authorization/policyAssignments/read",
        "Microsoft.PolicyInsights/policyStates/queryResults/action",
        "Microsoft.Authorization/locks/read",
        "Microsoft.ResourceGraph/resources/read",
        "Microsoft.Network/*/read",
        "Microsoft.Advisor/recommendations/read",
        "Microsoft.RecoveryServices/*/read",
        "Microsoft.Consumption/budgets/read",
        "Microsoft.CostManagement/query/action",
        "Microsoft.ResourceHealth/events/read",
        "Microsoft.OperationalInsights/workspaces/read",
        "Microsoft.SecurityInsights/incidents/read"
    ];

    public ProviderDefinition Definition { get; } = new(
        McopConstants.AzureProviderCode,
        "Azure",
        $"resource-graph/{ResourceGraphApiVersion};arm-compute/{ComputeApiVersion};locks/{LocksApiVersion};budgets/{BudgetApiVersion};cost-management/{CostManagementApiVersion};resource-health/{ResourceHealthApiVersion};sentinel/{SentinelApiVersion}",
        true,
        true,
        false);

    public async Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var token = await tokenProvider.AcquireAccessTokenAsync(context, cancellationToken);
            var subscriptions = await ListSubscriptionsAsync(token, cancellationToken);
            var observedActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var subscription in subscriptions.Take(25))
            {
                foreach (var action in await ListEffectiveActionsAsync(
                    token,
                    subscription.Id,
                    cancellationToken))
                {
                    observedActions.Add(action);
                }
            }

            if (subscriptions.Count > 0
                && observedActions.Contains("Microsoft.ResourceGraph/resources/read"))
            {
                observedActions.Add("Azure.RBAC.Reader");
            }

            var writeReady = RequiredVmActions.All(observedActions.Contains);
            return new ProviderDiagnosticResult(
                "connected",
                Definition.Version,
                new ProviderObservedState(
                    "live",
                    observedActions.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                    [],
                    [],
                    writeReady),
                writeReady
                    ? [$"{subscriptions.Count} subscription(s) en alle vereiste VM-actions zijn effectief beschikbaar."]
                    : [$"{subscriptions.Count} subscription(s) zichtbaar; één of meer vereiste VM-actions ontbreken op de gecontroleerde scopes."],
                DateTimeOffset.UtcNow);
        }
        catch (ProviderAuthenticationException exception)
        {
            return new ProviderDiagnosticResult(
                exception.ConnectionStatus,
                Definition.Version,
                CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson) with
                {
                    LiveWritesEnabled = false
                },
                [exception.SafeMessage],
                DateTimeOffset.UtcNow);
        }
        catch (ProviderIdentityActionException exception)
        {
            return new ProviderDiagnosticResult(
                exception.Retryable ? "degraded" : "unavailable",
                Definition.Version,
                CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson) with
                {
                    LiveWritesEnabled = false
                },
                [exception.SafeMessage],
                DateTimeOffset.UtcNow);
        }
    }

    public async Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Scope != McopConstants.AzureInventoryScope
            && !McopConstants.AzureGovernanceInventoryScopes.Contains(request.Scope)
            && !McopConstants.AzureSecurityOperationsInventoryScopes.Contains(request.Scope))
        {
            return Error("azureScopeInvalid", "De Azureprovider accepteert uitsluitend geregistreerde Azure-inventoryscopes.");
        }

        try
        {
            var token = await tokenProvider.AcquireAccessTokenAsync(context, cancellationToken);
            var subscriptions = await ListSubscriptionsAsync(token, cancellationToken);
            if (subscriptions.Count == 0)
            {
                return Error("noVisibleSubscriptions", "De verbonden actor heeft geen zichtbare Azure-subscriptions.");
            }

            if (request.Scope != McopConstants.AzureInventoryScope)
            {
                if (request.Continuation is not null
                    && request.Scope is McopConstants.AzureBudgetsInventoryScope
                        or McopConstants.AzureCostAllocationInventoryScope
                        or McopConstants.AzureLocksInventoryScope
                        or McopConstants.AzureServiceHealthInventoryScope
                        or McopConstants.SentinelIncidentsInventoryScope)
                {
                    return Error(
                        "continuationInvalid",
                        "Deze Azure REST-collector accepteert geen externe continuation.");
                }

                if (request.Scope == McopConstants.AzureServiceHealthInventoryScope)
                {
                    var events = await QueryResourceHealthEventsAsync(
                        token,
                        subscriptions,
                        cancellationToken);
                    return CompletedGovernancePage(request.Scope, events);
                }

                if (request.Scope == McopConstants.SentinelIncidentsInventoryScope)
                {
                    var incidents = await QuerySentinelIncidentsAsync(
                        token,
                        subscriptions,
                        cancellationToken);
                    return CompletedGovernancePage(request.Scope, incidents);
                }

                if (request.Scope == McopConstants.AzureBudgetsInventoryScope)
                {
                    var budgets = await QueryBudgetsAsync(token, subscriptions, cancellationToken);
                    return CompletedGovernancePage(request.Scope, budgets);
                }

                if (request.Scope == McopConstants.AzureLocksInventoryScope)
                {
                    var locks = await QueryLocksAsync(token, subscriptions, cancellationToken);
                    return CompletedGovernancePage(request.Scope, locks);
                }

                if (request.Scope == McopConstants.AzureCostAllocationInventoryScope)
                {
                    var allocations = await QueryCostAllocationAsync(
                        token,
                        subscriptions,
                        cancellationToken);
                    return CompletedGovernancePage(request.Scope, allocations);
                }

                var governanceGraph = await QueryGovernanceResourceGraphAsync(
                    token,
                    subscriptions,
                    request.Scope,
                    DecodeContinuation(request.Continuation),
                    cancellationToken);
                return new ProviderInventoryPage(
                    governanceGraph.Items,
                    governanceGraph.SkipToken is null
                        ? null
                        : EncodeContinuation(governanceGraph.SkipToken),
                    governanceGraph.SkipToken is null
                        ? $"azure-governance:{request.Scope}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}"
                        : null,
                    null,
                    false,
                    governanceGraph.SkipToken is null);
            }

            var skipToken = DecodeContinuation(request.Continuation);
            var graph = await QueryResourceGraphAsync(
                token,
                subscriptions,
                skipToken,
                cancellationToken);
            var items = new List<ProviderInventoryObject>();
            if (request.Continuation is null)
            {
                items.AddRange(subscriptions.Select(MapSubscription));
            }

            items.AddRange(graph.Items);
            return new ProviderInventoryPage(
                items,
                graph.SkipToken is null ? null : EncodeContinuation(graph.SkipToken),
                graph.SkipToken is null
                    ? $"azure-poll:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}"
                    : null,
                null,
                false,
                graph.SkipToken is null);
        }
        catch (ProviderAuthenticationException exception)
        {
            return Error(exception.Code, exception.SafeMessage);
        }
        catch (ProviderIdentityActionException exception)
        {
            return Error(
                exception.Code,
                exception.SafeMessage,
                exception.Retryable,
                exception.RetryAfterSeconds);
        }
    }

    public async Task<ProviderInventoryObject?> RefreshObjectAsync(
        ProviderAdapterContext context,
        string externalId,
        string objectType,
        CancellationToken cancellationToken)
    {
        if (objectType != "azure.virtualMachine")
        {
            return null;
        }

        var resourceId = RequireResourceId(externalId);
        var token = await tokenProvider.AcquireAccessTokenAsync(context, cancellationToken);
        using var model = await SendAsync(
            token,
            HttpMethod.Get,
            $"{resourceId}?api-version={ComputeApiVersion}",
            null,
            cancellationToken);
        using var instanceView = await SendAsync(
            token,
            HttpMethod.Get,
            $"{resourceId}/instanceView?api-version={ComputeApiVersion}",
            null,
            cancellationToken);
        return MapArmVirtualMachine(model.RootElement, instanceView.RootElement);
    }

    public async Task<ProviderIdentityActionResult> ExecuteIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken)
    {
        if (request.TargetObjectType != "azure.virtualMachine")
        {
            throw new ProviderIdentityActionException(
                "azureVmTargetRequired",
                "De Azureoperation accepteert uitsluitend een VM-resource.");
        }

        var operation = request.ActionCode switch
        {
            McopConstants.StartAzureVmActionCode => "start",
            McopConstants.DeallocateAzureVmActionCode => "deallocate",
            McopConstants.RestartAzureVmActionCode => "restart",
            _ => throw new ProviderIdentityActionException(
                "azureOperationNotAllowlisted",
                "De Azureoperation staat niet in de VM-allowlist.")
        };
        var resourceId = RequireResourceId(request.TargetExternalId);
        var subscriptionId = StringParameter(request.Parameters, "subscriptionId");
        if (!resourceId.StartsWith(
                $"/subscriptions/{subscriptionId}/",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderIdentityActionException(
                "subscriptionMismatch",
                "De expliciete subscriptioncontext komt niet overeen met het resource-id.");
        }

        var token = await tokenProvider.AcquireAccessTokenAsync(context, cancellationToken);
        var client = httpClientFactory.CreateClient("mcop-azure");
        using var actionRequest = CreateRequest(
            token,
            HttpMethod.Post,
            $"{resourceId}/{operation}?api-version={ComputeApiVersion}",
            null);
        using var response = await client.SendAsync(
            actionRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        var requestIds = ProviderRequestIds(response);
        var longRunningOperationCompleted = true;
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            var location = response.Headers.Location
                ?? throw new ProviderIdentityActionException(
                    "longRunningLocationMissing",
                    "ARM accepteerde de operation zonder veilige status-URL.");
            EnsureManagementUri(location);
            longRunningOperationCompleted = await PollLongRunningOperationAsync(
                client,
                token,
                location,
                RetryDelay(response),
                requestIds,
                longRunningOperationDeadline,
                cancellationToken);
        }
        else if (!response.IsSuccessStatusCode)
        {
            throw await NormalizeFailureAsync(response, cancellationToken);
        }

        var refreshed = await RefreshObjectAsync(
            context,
            request.TargetExternalId,
            request.TargetObjectType,
            cancellationToken)
            ?? throw new ProviderIdentityActionException(
                "azureResourceNotFound",
                "De VM kon na de ARM-operation niet worden teruggelezen.");
        var expectedPowerState = request.ActionCode == McopConstants.DeallocateAzureVmActionCode
            ? "deallocated"
            : "running";
        var actualPowerState = refreshed.Properties.GetValueOrDefault("powerState")?.ToString();
        if (!string.Equals(actualPowerState, expectedPowerState, StringComparison.OrdinalIgnoreCase))
        {
            if (!longRunningOperationCompleted)
            {
                return new ProviderIdentityActionResult(
                    "accepted",
                    refreshed,
                    refreshed.Relationships ?? [],
                    requestIds,
                    "pendingExternal",
                    "ARM accepteerde de mutatie, maar de begrensde LRO-deadline verstreek voordat de gewenste powerstate live bewezen kon worden; de POST wordt niet automatisch herhaald.");
            }

            throw new ProviderIdentityActionException(
                "vmPowerStateValidationFailed",
                $"ARM-voltooiing is niet bevestigd door PowerState/{expectedPowerState}.");
        }

        return new ProviderIdentityActionResult(
            "succeeded",
            refreshed,
            refreshed.Relationships ?? [],
            requestIds,
            "succeeded",
            $"ARM-operation en live instance view bevestigen PowerState/{expectedPowerState}.");
    }

    private async Task<IReadOnlyList<AzureSubscription>> ListSubscriptionsAsync(
        string token,
        CancellationToken cancellationToken)
    {
        var result = new List<AzureSubscription>();
        string? next = $"{ManagementOrigin}/subscriptions?api-version={SubscriptionApiVersion}";
        for (var page = 0; page < 20 && next is not null; page++)
        {
            EnsureManagementUri(new Uri(next, UriKind.Absolute));
            using var document = await SendAsync(
                token,
                HttpMethod.Get,
                next,
                null,
                cancellationToken);
            foreach (var item in document.RootElement.GetProperty("value").EnumerateArray())
            {
                var id = item.GetProperty("subscriptionId").GetString();
                if (!Guid.TryParse(id, out _))
                {
                    continue;
                }

                result.Add(new AzureSubscription(
                    id!,
                    item.TryGetProperty("displayName", out var displayName)
                        ? displayName.GetString() ?? id!
                        : id!,
                    item.TryGetProperty("state", out var state)
                        ? state.GetString() ?? "Unknown"
                        : "Unknown"));
            }

            next = document.RootElement.TryGetProperty("nextLink", out var link)
                && link.ValueKind == JsonValueKind.String
                ? link.GetString()
                : null;
        }

        return result;
    }

    private async Task<IReadOnlyList<string>> ListEffectiveActionsAsync(
        string token,
        string subscriptionId,
        CancellationToken cancellationToken)
    {
        var path =
            $"{ManagementOrigin}/subscriptions/{Uri.EscapeDataString(subscriptionId)}/providers/Microsoft.Authorization/permissions?api-version={PermissionsApiVersion}";
        using var document = await SendAsync(token, HttpMethod.Get, path, null, cancellationToken);
        var permissions = new List<PermissionSet>();
        foreach (var item in document.RootElement.GetProperty("value").EnumerateArray())
        {
            permissions.Add(new PermissionSet(
                ReadStrings(item, "actions"),
                ReadStrings(item, "notActions")));
        }

        return RequiredVmActions.Concat(RequiredGovernanceReadActions)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(required => permissions.Any(set =>
                set.Actions.Any(granted => ActionMatches(granted, required))
                && !set.NotActions.Any(denied => ActionMatches(denied, required))))
            .ToArray();
    }

    private async Task<ResourceGraphPage> QueryResourceGraphAsync(
        string token,
        IReadOnlyList<AzureSubscription> subscriptions,
        string? skipToken,
        CancellationToken cancellationToken)
    {
        const string query =
            "ResourceContainers | where type =~ 'microsoft.resources/subscriptions/resourcegroups' "
            + "| project id, name, type, subscriptionId, resourceGroup='', location, tags, properties "
            + "| union (Resources | project id, name, type, subscriptionId, resourceGroup, location, tags, properties)";
        var options = new Dictionary<string, object?>
        {
            ["$top"] = 1000,
            ["resultFormat"] = "objectArray"
        };
        if (!string.IsNullOrWhiteSpace(skipToken))
        {
            options["$skipToken"] = skipToken;
        }

        var body = JsonSerializer.Serialize(
            new
            {
                subscriptions = subscriptions.Select(item => item.Id).ToArray(),
                query,
                options
            },
            JsonOptions);
        using var document = await SendAsync(
            token,
            HttpMethod.Post,
            $"{ManagementOrigin}/providers/Microsoft.ResourceGraph/resources?api-version={ResourceGraphApiVersion}",
            body,
            cancellationToken);
        var data = document.RootElement.GetProperty("data");
        var items = data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray()
                .Select(item => MapResourceGraphObject(item, subscriptions))
                .ToArray()
            : [];
        var continuation = document.RootElement.TryGetProperty("$skipToken", out var tokenProperty)
            && tokenProperty.ValueKind == JsonValueKind.String
            ? tokenProperty.GetString()
            : null;
        return new ResourceGraphPage(items, continuation);
    }

    private async Task<ResourceGraphPage> QueryGovernanceResourceGraphAsync(
        string token,
        IReadOnlyList<AzureSubscription> subscriptions,
        string scope,
        string? skipToken,
        CancellationToken cancellationToken)
    {
        var query = scope switch
        {
            McopConstants.AzureRbacInventoryScope =>
                "let roleDefinitions = AuthorizationResources "
                + "| where type =~ 'microsoft.authorization/roledefinitions' "
                + "| project roleDefinitionId=id, roleDefinitionName=tostring(properties.roleName); "
                + "AuthorizationResources | where type =~ 'microsoft.authorization/roleassignments' "
                + "| extend roleDefinitionId=tostring(properties.roleDefinitionId) "
                + "| join kind=leftouter roleDefinitions on roleDefinitionId "
                + "| project id, name, type, subscriptionId, properties, roleDefinitionName",
            McopConstants.AzurePolicyInventoryScope =>
                "let policyStates = PolicyResources "
                + "| where type =~ 'microsoft.policyinsights/policystates' "
                + "| extend assignmentId=tostring(properties.policyAssignmentId), "
                + "state=tostring(properties.complianceState) "
                + "| summarize nonCompliantResources=countif(state =~ 'NonCompliant'), "
                + "evaluatedResources=count() by assignmentId; "
                + "PolicyResources | where type =~ 'microsoft.authorization/policyassignments' "
                + "| extend assignmentId=id "
                + "| join kind=leftouter policyStates on assignmentId "
                + "| extend complianceState=iff(coalesce(nonCompliantResources, 0) > 0, "
                + "'NonCompliant', 'Compliant') "
                + "| project id, name, type, subscriptionId, properties, complianceState, "
                + "nonCompliantResources, evaluatedResources",
            McopConstants.AzureLocksInventoryScope =>
                "Resources | where type =~ 'microsoft.authorization/locks' "
                + "| project id, name, type, subscriptionId, properties",
            McopConstants.AzureNetworkExposureInventoryScope =>
                "Resources | where type in~ ('microsoft.network/publicipaddresses', "
                + "'microsoft.network/networksecuritygroups', 'microsoft.storage/storageaccounts', "
                + "'microsoft.keyvault/vaults') | project id, name, type, subscriptionId, properties",
            McopConstants.AzureAdvisorInventoryScope =>
                "AdvisorResources | where type =~ 'microsoft.advisor/recommendations' "
                + "| project id, name, type, subscriptionId, properties",
            McopConstants.AzureBackupInventoryScope =>
                "RecoveryServicesResources | where type contains 'protecteditems' "
                + "| project id, name, type, subscriptionId, properties",
            McopConstants.AzureHygieneInventoryScope =>
                "Resources | where type in~ ('microsoft.compute/disks', "
                + "'microsoft.network/publicipaddresses', 'microsoft.network/networkinterfaces') "
                + "| project id, name, type, subscriptionId, managedBy, properties",
            McopConstants.AzureOptimizationInventoryScope =>
                "AdvisorResources | where type =~ 'microsoft.advisor/recommendations' "
                + "| where tostring(properties.category) =~ 'Cost' "
                + "| project id, name, type, subscriptionId, properties",
            _ => throw new ProviderIdentityActionException(
                "azureScopeInvalid",
                "De gevraagde Azure governancecollector is niet allowlisted.")
        };
        var options = new Dictionary<string, object?>
        {
            ["$top"] = 1000,
            ["resultFormat"] = "objectArray"
        };
        if (!string.IsNullOrWhiteSpace(skipToken))
        {
            options["$skipToken"] = skipToken;
        }

        var body = JsonSerializer.Serialize(
            new
            {
                subscriptions = subscriptions.Select(item => item.Id).ToArray(),
                query,
                options
            },
            JsonOptions);
        using var document = await SendAsync(
            token,
            HttpMethod.Post,
            $"{ManagementOrigin}/providers/Microsoft.ResourceGraph/resources?api-version={ResourceGraphApiVersion}",
            body,
            cancellationToken);
        var data = document.RootElement.GetProperty("data");
        var items = data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray()
                .Select(item => MapGovernanceResourceGraphObject(scope, item))
                .ToArray()
            : [];
        var continuation = document.RootElement.TryGetProperty("$skipToken", out var tokenProperty)
            && tokenProperty.ValueKind == JsonValueKind.String
            ? tokenProperty.GetString()
            : null;
        return new ResourceGraphPage(items, continuation);
    }

    private async Task<IReadOnlyList<ProviderInventoryObject>> QueryBudgetsAsync(
        string token,
        IReadOnlyList<AzureSubscription> subscriptions,
        CancellationToken cancellationToken)
    {
        var result = new List<ProviderInventoryObject>();
        foreach (var subscription in subscriptions)
        {
            string? path =
                $"{ManagementOrigin}/subscriptions/{Uri.EscapeDataString(subscription.Id)}/providers/Microsoft.Consumption/budgets?api-version={BudgetApiVersion}";
            for (var page = 0; page < 20 && path is not null; page++)
            {
                using var document = await SendAsync(
                    token,
                    HttpMethod.Get,
                    path,
                    null,
                    cancellationToken);
                if (document.RootElement.TryGetProperty("value", out var values)
                    && values.ValueKind == JsonValueKind.Array)
                {
                    result.AddRange(values.EnumerateArray().Select(item => MapBudget(item, subscription)));
                }

                path = document.RootElement.TryGetProperty("nextLink", out var next)
                    && next.ValueKind == JsonValueKind.String
                    ? next.GetString()
                    : null;
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<ProviderInventoryObject>> QueryLocksAsync(
        string token,
        IReadOnlyList<AzureSubscription> subscriptions,
        CancellationToken cancellationToken)
    {
        var result = new List<ProviderInventoryObject>();
        foreach (var subscription in subscriptions)
        {
            string? path =
                $"{ManagementOrigin}/subscriptions/{Uri.EscapeDataString(subscription.Id)}/providers/Microsoft.Authorization/locks?api-version={LocksApiVersion}";
            for (var page = 0; page < 20 && path is not null; page++)
            {
                using var document = await SendAsync(
                    token,
                    HttpMethod.Get,
                    path,
                    null,
                    cancellationToken);
                if (document.RootElement.TryGetProperty("value", out var values)
                    && values.ValueKind == JsonValueKind.Array)
                {
                    result.AddRange(values.EnumerateArray().Select(item => MapLock(item, subscription)));
                }

                path = document.RootElement.TryGetProperty("nextLink", out var next)
                    && next.ValueKind == JsonValueKind.String
                    ? next.GetString()
                    : null;
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<ProviderInventoryObject>> QueryCostAllocationAsync(
        string token,
        IReadOnlyList<AzureSubscription> subscriptions,
        CancellationToken cancellationToken)
    {
        var result = new List<ProviderInventoryObject>();
        var body = JsonSerializer.Serialize(
            new
            {
                type = "ActualCost",
                timeframe = "MonthToDate",
                dataset = new
                {
                    granularity = "None",
                    aggregation = new Dictionary<string, object>
                    {
                        ["totalCost"] = new { name = "Cost", function = "Sum" }
                    },
                    grouping = new[]
                    {
                        new { type = "Dimension", name = "ResourceGroupName" }
                    }
                }
            },
            JsonOptions);
        foreach (var subscription in subscriptions)
        {
            var path =
                $"{ManagementOrigin}/subscriptions/{Uri.EscapeDataString(subscription.Id)}/providers/Microsoft.CostManagement/query?api-version={CostManagementApiVersion}";
            using var document = await SendAsync(token, HttpMethod.Post, path, body, cancellationToken);
            result.AddRange(MapCostRows(document.RootElement, subscription));
        }

        return result;
    }

    private async Task<IReadOnlyList<ProviderInventoryObject>> QueryResourceHealthEventsAsync(
        string token,
        IReadOnlyList<AzureSubscription> subscriptions,
        CancellationToken cancellationToken)
    {
        var result = new List<ProviderInventoryObject>();
        foreach (var subscription in subscriptions.Take(25))
        {
            string? path =
                $"{ManagementOrigin}/subscriptions/{Uri.EscapeDataString(subscription.Id)}/providers/Microsoft.ResourceHealth/events?api-version={ResourceHealthApiVersion}";
            for (var page = 0; page < 20 && path is not null; page++)
            {
                using var document = await SendAsync(
                    token,
                    HttpMethod.Get,
                    path,
                    null,
                    cancellationToken);
                if (document.RootElement.TryGetProperty("value", out var values)
                    && values.ValueKind == JsonValueKind.Array)
                {
                    result.AddRange(values.EnumerateArray()
                        .Select(item => MapResourceHealthEvent(item, subscription)));
                }

                path = document.RootElement.TryGetProperty("nextLink", out var next)
                    && next.ValueKind == JsonValueKind.String
                    ? next.GetString()
                    : null;
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<ProviderInventoryObject>> QuerySentinelIncidentsAsync(
        string token,
        IReadOnlyList<AzureSubscription> subscriptions,
        CancellationToken cancellationToken)
    {
        var workspaces = await QuerySentinelWorkspacesAsync(
            token,
            subscriptions,
            cancellationToken);
        var result = new List<ProviderInventoryObject>();
        foreach (var workspace in workspaces.Take(25))
        {
            string? path =
                $"{ManagementOrigin}{workspace.Id}/providers/Microsoft.SecurityInsights/incidents?api-version={SentinelApiVersion}&$top=100";
            for (var page = 0; page < 20 && path is not null; page++)
            {
                using var document = await SendOptionalAsync(
                    token,
                    HttpMethod.Get,
                    path,
                    cancellationToken);
                if (document is null)
                {
                    break;
                }

                if (document.RootElement.TryGetProperty("value", out var values)
                    && values.ValueKind == JsonValueKind.Array)
                {
                    result.AddRange(values.EnumerateArray()
                        .Select(item => MapSentinelIncident(item, workspace)));
                }

                path = document.RootElement.TryGetProperty("nextLink", out var next)
                    && next.ValueKind == JsonValueKind.String
                    ? next.GetString()
                    : null;
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<SentinelWorkspace>> QuerySentinelWorkspacesAsync(
        string token,
        IReadOnlyList<AzureSubscription> subscriptions,
        CancellationToken cancellationToken)
    {
        const string query =
            "Resources | where type =~ 'microsoft.operationalinsights/workspaces' "
            + "| project id, name, resourceGroup, subscriptionId | order by id asc";
        var body = JsonSerializer.Serialize(
            new
            {
                subscriptions = subscriptions.Select(item => item.Id).ToArray(),
                query,
                options = new Dictionary<string, object?>
                {
                    ["$top"] = 1000,
                    ["resultFormat"] = "objectArray"
                }
            },
            JsonOptions);
        using var document = await SendAsync(
            token,
            HttpMethod.Post,
            $"{ManagementOrigin}/providers/Microsoft.ResourceGraph/resources?api-version={ResourceGraphApiVersion}",
            body,
            cancellationToken);
        if (!document.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return data.EnumerateArray()
            .Select(item => new SentinelWorkspace(
                RequireResourceId(RequiredString(item, "id")),
                RequiredString(item, "name"),
                RequiredString(item, "subscriptionId")))
            .ToArray();
    }

    private static ProviderInventoryPage CompletedGovernancePage(
        string scope,
        IReadOnlyList<ProviderInventoryObject> items) =>
        new(
            items,
            null,
            $"azure-governance:{scope}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
            null,
            false,
            true);

    private static ProviderInventoryObject MapResourceHealthEvent(
        JsonElement item,
        AzureSubscription subscription)
    {
        var externalId = RequireResourceId(RequiredString(item, "id"));
        var properties = item.TryGetProperty("properties", out var value)
            ? value
            : default;
        var status = ReadNestedString(properties, "status") ?? "Unknown";
        var level = ReadNestedString(properties, "level") ?? "Informational";
        var eventType = ReadNestedString(properties, "eventType") ?? "Unknown";
        var title =
            ReadNestedString(properties, "title")
            ?? ReadNestedString(properties, "summary")
            ?? RequiredString(item, "name");
        var regions = ReadImpactValues(properties, "impactedRegions", "impactedRegion");
        var services = ReadImpactValues(properties, "impactedServices", "impactedService");
        var active = status.Equals("Active", StringComparison.OrdinalIgnoreCase)
            || status.Equals("Scheduled", StringComparison.OrdinalIgnoreCase);
        var high = level.Equals("Critical", StringComparison.OrdinalIgnoreCase)
            || eventType.Equals("ServiceIssue", StringComparison.OrdinalIgnoreCase);
        var mapped = new Dictionary<string, object?>
        {
            ["subscriptionId"] = subscription.Id,
            ["subscriptionDisplayName"] = subscription.DisplayName,
            ["service"] = services.FirstOrDefault() ?? "Azure",
            ["regions"] = regions,
            ["eventType"] = eventType,
            ["eventSubType"] = ReadNestedString(properties, "eventSubType") ?? "Unknown",
            ["status"] = status,
            ["level"] = level,
            ["startTime"] = ReadNestedString(properties, "impactStartTime"),
            ["lastUpdateTime"] = ReadNestedString(properties, "lastUpdateTime"),
            ["sourceAuthority"] = "Azure Resource Health"
        };
        return new ProviderInventoryObject(
            externalId,
            "service.azureHealth",
            title,
            externalId,
            status,
            "azureResourceHealth",
            high ? "high" : active ? "medium" : "low",
            active ? "attention" : "healthy",
            true,
            false,
            mapped,
            Version(externalId, status, JsonSerializer.Serialize(mapped, JsonOptions)),
            CollectionMethod: "arm-resource-health-events",
            Coverage: new Dictionary<string, string>
            {
                ["provider"] = "complete",
                ["scope"] = "visibleSubscriptions",
                ["details"] = "allowlistedProjection",
                ["sensitiveContent"] = "excluded"
            });
    }

    private static ProviderInventoryObject MapSentinelIncident(
        JsonElement item,
        SentinelWorkspace workspace)
    {
        var externalId = RequireResourceId(RequiredString(item, "id"));
        var properties = item.TryGetProperty("properties", out var value)
            ? value
            : default;
        var status = ReadNestedString(properties, "status") ?? "Unknown";
        var severity = ReadNestedString(properties, "severity") ?? "Unknown";
        var mapped = new Dictionary<string, object?>
        {
            ["subscriptionId"] = workspace.SubscriptionId,
            ["workspaceReference"] = workspace.Name,
            ["status"] = status,
            ["severity"] = severity,
            ["classification"] = ReadNestedString(properties, "classification") ?? "Undetermined",
            ["createdTimeUtc"] = ReadNestedString(properties, "createdTimeUtc"),
            ["lastModifiedTimeUtc"] = ReadNestedString(properties, "lastModifiedTimeUtc"),
            ["tactics"] = ReadStringArray(properties, "additionalData", "tactics"),
            ["alertCount"] = ReadNestedLong(properties, "additionalData", "alertsCount") ?? 0,
            ["bookmarkCount"] = ReadNestedLong(properties, "additionalData", "bookmarksCount") ?? 0,
            ["sourceAuthority"] = "Microsoft Sentinel"
        };
        var risk = severity.ToLowerInvariant() switch
        {
            "high" => "high",
            "medium" => "medium",
            _ => "low"
        };
        return new ProviderInventoryObject(
            externalId,
            "security.sentinelIncident",
            ReadNestedString(properties, "title") ?? RequiredString(item, "name"),
            externalId,
            status,
            "microsoftSentinel",
            risk,
            status.Equals("Closed", StringComparison.OrdinalIgnoreCase)
                ? "healthy"
                : "attention",
            true,
            false,
            mapped,
            Version(externalId, status, JsonSerializer.Serialize(mapped, JsonOptions)),
            CollectionMethod: "arm-sentinel-incidents",
            Coverage: new Dictionary<string, string>
            {
                ["provider"] = "complete",
                ["scope"] = "visibleWorkspaces",
                ["details"] = "allowlistedProjection",
                ["commentsEntitiesAndQueries"] = "excluded"
            });
    }

    private static ProviderInventoryObject MapGovernanceResourceGraphObject(
        string scope,
        JsonElement item)
    {
        var externalId = RequiredString(item, "id");
        var name = RequiredString(item, "name");
        var resourceType = RequiredString(item, "type");
        var subscriptionId = RequiredString(item, "subscriptionId");
        var properties = item.TryGetProperty("properties", out var value)
            ? value
            : default;
        var objectType = scope switch
        {
            McopConstants.AzureRbacInventoryScope => "azure.roleAssignment",
            McopConstants.AzurePolicyInventoryScope => "azure.policyAssignment",
            McopConstants.AzureLocksInventoryScope => "azure.resourceLock",
            McopConstants.AzureNetworkExposureInventoryScope => "azure.networkExposure",
            McopConstants.AzureAdvisorInventoryScope => "azure.advisorRecommendation",
            McopConstants.AzureBackupInventoryScope => "azure.backupProtection",
            McopConstants.AzureHygieneInventoryScope => "azure.hygieneCandidate",
            McopConstants.AzureOptimizationInventoryScope => "azure.optimizationProposal",
            _ => throw new ProviderIdentityActionException(
                "azureScopeInvalid",
                "De Azure governance-mapping is niet geregistreerd.")
        };
        var mapped = new Dictionary<string, object?>
        {
            ["subscriptionId"] = subscriptionId,
            ["resourceType"] = resourceType
        };
        var status = "observed";
        var risk = "low";
        var health = "healthy";
        var privileged = false;
        switch (scope)
        {
            case McopConstants.AzureRbacInventoryScope:
                mapped["principalId"] =
                    ReadNestedString(properties, "principalId") ?? "Unknown";
                mapped["principalType"] = ReadNestedString(properties, "principalType") ?? "Unknown";
                mapped["scope"] = ReadNestedString(properties, "scope") ?? externalId;
                mapped["roleDefinitionId"] = ReadNestedString(properties, "roleDefinitionId") ?? "unknown";
                mapped["roleDefinitionName"] =
                    ReadTopLevelString(item, "roleDefinitionName") ?? "Unknown";
                mapped["conditioned"] = !string.IsNullOrWhiteSpace(
                    ReadNestedString(properties, "condition"));
                privileged = IsPrivilegedAzureRole(
                    mapped["roleDefinitionName"]?.ToString(),
                    mapped["roleDefinitionId"]?.ToString());
                risk = privileged ? "high" : "medium";
                health = privileged ? "attention" : "healthy";
                break;
            case McopConstants.AzurePolicyInventoryScope:
                mapped["policyDefinitionId"] =
                    ReadNestedString(properties, "policyDefinitionId") ?? "unknown";
                mapped["scope"] = ReadNestedString(properties, "scope") ?? externalId;
                mapped["enforcementMode"] =
                    ReadNestedString(properties, "enforcementMode") ?? "Default";
                mapped["complianceState"] =
                    ReadTopLevelString(item, "complianceState") ?? "Unknown";
                mapped["nonCompliantResources"] =
                    ReadTopLevelLong(item, "nonCompliantResources") ?? 0;
                mapped["evaluatedResources"] =
                    ReadTopLevelLong(item, "evaluatedResources") ?? 0;
                mapped["nonComplianceMessageCount"] =
                    properties.ValueKind == JsonValueKind.Object
                    && properties.TryGetProperty("nonComplianceMessages", out var messages)
                    && messages.ValueKind == JsonValueKind.Array
                        ? messages.GetArrayLength()
                        : 0;
                status = mapped["complianceState"]?.ToString() ?? "assigned";
                if (status.Equals("NonCompliant", StringComparison.OrdinalIgnoreCase))
                {
                    risk = "high";
                    health = "attention";
                }
                break;
            case McopConstants.AzureLocksInventoryScope:
                mapped["level"] = ReadNestedString(properties, "level") ?? "Unknown";
                mapped["scope"] = ParentScope(externalId);
                mapped["notesPresent"] =
                    !string.IsNullOrWhiteSpace(ReadNestedString(properties, "notes"));
                status = "active";
                break;
            case McopConstants.AzureNetworkExposureInventoryScope:
                var publicNetworkAccess =
                    ReadNestedString(properties, "publicNetworkAccess") ?? "Unknown";
                var defaultAction =
                    ReadNestedString(properties, "networkAcls", "defaultAction") ?? "Unknown";
                var exposed = resourceType.Equals(
                        "microsoft.network/publicipaddresses",
                        StringComparison.OrdinalIgnoreCase)
                    || publicNetworkAccess.Equals("Enabled", StringComparison.OrdinalIgnoreCase)
                    || defaultAction.Equals("Allow", StringComparison.OrdinalIgnoreCase);
                mapped["publicNetworkAccess"] = publicNetworkAccess;
                mapped["defaultNetworkAction"] = defaultAction;
                mapped["exposure"] = exposed ? "publicOrReviewRequired" : "restricted";
                mapped["securityRuleCount"] =
                    properties.ValueKind == JsonValueKind.Object
                    && properties.TryGetProperty("securityRules", out var rules)
                    && rules.ValueKind == JsonValueKind.Array
                        ? rules.GetArrayLength()
                        : 0;
                status = exposed ? "public" : "restricted";
                risk = exposed ? "high" : "low";
                health = exposed ? "attention" : "healthy";
                break;
            case McopConstants.AzureAdvisorInventoryScope:
                mapped["category"] = ReadNestedString(properties, "category") ?? "Unknown";
                mapped["impact"] = ReadNestedString(properties, "impact") ?? "Unknown";
                mapped["impactedField"] =
                    ReadNestedString(properties, "impactedField") ?? "Unknown";
                mapped["shortDescription"] =
                    ReadNestedString(properties, "shortDescription", "problem")
                    ?? ReadNestedString(properties, "shortDescription", "solution")
                    ?? "Advisor recommendation";
                status = "active";
                risk = AdvisorRisk(mapped["impact"]?.ToString());
                health = "attention";
                break;
            case McopConstants.AzureBackupInventoryScope:
                var protectionState =
                    ReadNestedString(properties, "protectionState")
                    ?? ReadNestedString(properties, "protectionStatus")
                    ?? "Unknown";
                mapped["protectionState"] = protectionState;
                mapped["lastBackupStatus"] =
                    ReadNestedString(properties, "lastBackupStatus") ?? "Unknown";
                mapped["lastBackupTime"] =
                    ReadNestedString(properties, "lastBackupTime") ?? "Unknown";
                mapped["policyName"] =
                    ReadNestedString(properties, "policyName") ?? "Unknown";
                status = protectionState;
                var protectedState =
                    protectionState.Equals("Protected", StringComparison.OrdinalIgnoreCase)
                    || protectionState.Equals(
                        "ProtectionConfigured",
                        StringComparison.OrdinalIgnoreCase)
                    || protectionState.Equals("Healthy", StringComparison.OrdinalIgnoreCase);
                risk = protectedState ? "low" : "high";
                health = protectedState ? "healthy" : "attention";
                break;
            case McopConstants.AzureHygieneInventoryScope:
                var managedBy = ReadTopLevelString(item, "managedBy");
                var attached = !string.IsNullOrWhiteSpace(managedBy)
                    || HasNonEmptyArray(properties, "ipConfigurations")
                    || HasPresentObject(properties, "virtualMachine");
                mapped["attached"] = attached;
                mapped["candidateReason"] = attached
                    ? "No hygiene issue derived from allowlisted relation fields."
                    : "No attachment relation observed; manual validation is required.";
                mapped["automaticDeletionAllowed"] = false;
                status = attached ? "observed" : "candidate";
                risk = attached ? "low" : "medium";
                health = attached ? "healthy" : "attention";
                break;
            case McopConstants.AzureOptimizationInventoryScope:
                mapped["category"] = "rightSizeOrCost";
                mapped["impact"] = ReadNestedString(properties, "impact") ?? "Unknown";
                mapped["evidenceSources"] = new[] { "Advisor", "ResourceGraph" };
                mapped["estimatedSavings"] =
                    ReadNestedString(properties, "extendedProperties", "savingsAmount")
                    ?? "notProvided";
                mapped["currency"] =
                    ReadNestedString(properties, "extendedProperties", "savingsCurrency")
                    ?? "notProvided";
                mapped["authorizationState"] = "evidenceOnly";
                mapped["automaticExecutionAllowed"] = false;
                status = "proposal";
                risk = "medium";
                health = "attention";
                break;
        }

        return new ProviderInventoryObject(
            externalId,
            objectType,
            name,
            externalId,
            status,
            "azureResourceManager",
            risk,
            health,
            true,
            privileged,
            mapped,
            Version(externalId, status, JsonSerializer.Serialize(mapped, JsonOptions)),
            CollectionMethod: "azure-resource-graph",
            Coverage: new Dictionary<string, string>
            {
                ["provider"] = "complete",
                ["scope"] = "visibleSubscriptions",
                ["details"] = "allowlistedProjection",
                ["recommendation"] = objectType == "azure.optimizationProposal"
                    ? "evidenceOnly"
                    : "notApplicable"
            });
    }

    private static ProviderInventoryObject MapBudget(
        JsonElement item,
        AzureSubscription subscription)
    {
        var externalId = RequiredString(item, "id");
        var name = RequiredString(item, "name");
        var properties = item.GetProperty("properties");
        var amount = ReadDecimal(properties, "amount");
        var currentSpend = ReadNestedDecimal(properties, "currentSpend", "amount");
        var forecastSpend = ReadNestedDecimal(properties, "forecastSpend", "amount");
        var overForecast = amount.HasValue
            && forecastSpend.HasValue
            && forecastSpend.Value > amount.Value;
        var mapped = new Dictionary<string, object?>
        {
            ["subscriptionId"] = subscription.Id,
            ["subscriptionDisplayName"] = subscription.DisplayName,
            ["amount"] = amount,
            ["currency"] =
                ReadNestedString(properties, "currentSpend", "unit")
                ?? ReadNestedString(properties, "forecastSpend", "unit")
                ?? "Unknown",
            ["timeGrain"] = ReadNestedString(properties, "timeGrain") ?? "Unknown",
            ["currentSpend"] = currentSpend,
            ["forecastSpend"] = forecastSpend,
            ["notificationCount"] =
                properties.TryGetProperty("notifications", out var notifications)
                && notifications.ValueKind == JsonValueKind.Object
                    ? notifications.EnumerateObject().Count()
                    : 0
        };
        return new ProviderInventoryObject(
            externalId,
            "azure.budget",
            name,
            externalId,
            overForecast ? "forecastExceeded" : "onTrack",
            "azureCostManagement",
            overForecast ? "high" : "low",
            overForecast ? "attention" : "healthy",
            true,
            false,
            mapped,
            Version(externalId, JsonSerializer.Serialize(mapped, JsonOptions)),
            CollectionMethod: "arm-consumption-budgets",
            Coverage: new Dictionary<string, string>
            {
                ["provider"] = "complete",
                ["scope"] = "subscription",
                ["notifications"] = "countOnly"
            });
    }

    private static ProviderInventoryObject MapLock(
        JsonElement item,
        AzureSubscription subscription)
    {
        var externalId = RequiredString(item, "id");
        var name = RequiredString(item, "name");
        var properties = item.GetProperty("properties");
        var mapped = new Dictionary<string, object?>
        {
            ["subscriptionId"] = subscription.Id,
            ["subscriptionDisplayName"] = subscription.DisplayName,
            ["level"] = ReadNestedString(properties, "level") ?? "Unknown",
            ["scope"] = ParentScope(externalId),
            ["notesPresent"] = !string.IsNullOrWhiteSpace(
                ReadNestedString(properties, "notes"))
        };
        return new ProviderInventoryObject(
            externalId,
            "azure.resourceLock",
            name,
            externalId,
            "active",
            "azureResourceManager",
            "low",
            "healthy",
            true,
            false,
            mapped,
            Version(externalId, JsonSerializer.Serialize(mapped, JsonOptions)),
            CollectionMethod: "arm-management-locks",
            Coverage: new Dictionary<string, string>
            {
                ["provider"] = "complete",
                ["scope"] = "subscriptionAndDescendants",
                ["notes"] = "presenceOnly"
            });
    }

    private static IReadOnlyList<ProviderInventoryObject> MapCostRows(
        JsonElement root,
        AzureSubscription subscription)
    {
        if (!root.TryGetProperty("properties", out var properties)
            || !properties.TryGetProperty("columns", out var columns)
            || !properties.TryGetProperty("rows", out var rows)
            || columns.ValueKind != JsonValueKind.Array
            || rows.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var names = columns.EnumerateArray()
            .Select(column => column.TryGetProperty("name", out var name)
                ? name.GetString() ?? string.Empty
                : string.Empty)
            .ToArray();
        var costIndex = Array.FindIndex(
            names,
            name => name.Equals("Cost", StringComparison.OrdinalIgnoreCase)
                || name.Equals("PreTaxCost", StringComparison.OrdinalIgnoreCase));
        var groupIndex = Array.FindIndex(
            names,
            name => name.Equals("ResourceGroupName", StringComparison.OrdinalIgnoreCase));
        var currencyIndex = Array.FindIndex(
            names,
            name => name.Equals("Currency", StringComparison.OrdinalIgnoreCase));
        var result = new List<ProviderInventoryObject>();
        foreach (var row in rows.EnumerateArray())
        {
            var values = row.EnumerateArray().ToArray();
            var group = ReadRowString(values, groupIndex) ?? "(unallocated)";
            var cost = ReadRowDecimal(values, costIndex);
            var currency = ReadRowString(values, currencyIndex) ?? "Unknown";
            var externalId =
                $"derived:cost-allocation:{subscription.Id}:{Base64Url(group)}";
            var mapped = new Dictionary<string, object?>
            {
                ["subscriptionId"] = subscription.Id,
                ["subscriptionDisplayName"] = subscription.DisplayName,
                ["period"] = "monthToDate",
                ["resourceGroup"] = group,
                ["cost"] = cost,
                ["currency"] = currency,
                ["allocationState"] = group == "(unallocated)" ? "unallocated" : "allocated"
            };
            result.Add(new ProviderInventoryObject(
                externalId,
                "azure.costAllocation",
                group,
                externalId,
                group == "(unallocated)" ? "unallocated" : "allocated",
                "azureCostManagement",
                group == "(unallocated)" ? "medium" : "low",
                group == "(unallocated)" ? "attention" : "healthy",
                true,
                false,
                mapped,
                Version(externalId, JsonSerializer.Serialize(mapped, JsonOptions)),
                CollectionMethod: "arm-cost-management-query",
                Coverage: new Dictionary<string, string>
                {
                    ["provider"] = "complete",
                    ["scope"] = "subscriptionMonthToDate",
                    ["grouping"] = "resourceGroupName"
                }));
        }

        return result;
    }

    private async Task<JsonDocument> SendAsync(
        string token,
        HttpMethod method,
        string uri,
        string? body,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(token, method, uri, body);
        using var response = await httpClientFactory.CreateClient("mcop-azure").SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await NormalizeFailureAsync(response, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return JsonDocument.Parse("{}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private async Task<JsonDocument?> SendOptionalAsync(
        string token,
        HttpMethod method,
        string uri,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(token, method, uri, null);
        using var response = await httpClientFactory.CreateClient("mcop-azure").SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await NormalizeFailureAsync(response, cancellationToken);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static HttpRequestMessage CreateRequest(
        string token,
        HttpMethod method,
        string uri,
        string? body)
    {
        var target = uri.StartsWith("/", StringComparison.Ordinal)
            ? new Uri($"{ManagementOrigin}{uri}", UriKind.Absolute)
            : Uri.TryCreate(uri, UriKind.Absolute, out var absolute)
                ? absolute
                : throw new ProviderIdentityActionException(
                    "providerOriginRejected",
                    "De Azureprovider weigerde een niet-allowlisted continuation- of status-URL.");
        EnsureManagementUri(target);
        var request = new HttpRequestMessage(method, target);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static async Task<bool> PollLongRunningOperationAsync(
        HttpClient client,
        string token,
        Uri location,
        TimeSpan? initialDelay,
        List<string> requestIds,
        TimeSpan deadline,
        CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        var nextDelay = initialDelay ?? TimeSpan.Zero;
        for (var attempt = 0; attempt < 256; attempt++)
        {
            if (!await DelayWithinDeadlineAsync(
                    nextDelay,
                    elapsed,
                    deadline,
                    cancellationToken))
            {
                return false;
            }

            var remaining = deadline - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            using var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCancellation.CancelAfter(remaining);
            try
            {
                using var poll = CreateRequest(token, HttpMethod.Get, location.AbsoluteUri, null);
                using var response = await client.SendAsync(
                    poll,
                    HttpCompletionOption.ResponseHeadersRead,
                    attemptCancellation.Token);
                requestIds.AddRange(ProviderRequestIds(response));
                if (response.StatusCode == HttpStatusCode.Accepted)
                {
                    nextDelay = RetryDelay(response)
                        ?? TimeSpan.FromMilliseconds(Math.Min(250 * Math.Pow(2, Math.Min(attempt, 5)), 5000));
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw await NormalizeFailureAsync(response, attemptCancellation.Token);
                }

                if (response.Content.Headers.ContentLength is > 0)
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(attemptCancellation.Token);
                    using var document = await JsonDocument.ParseAsync(
                        stream,
                        cancellationToken: attemptCancellation.Token);
                    if (document.RootElement.TryGetProperty("status", out var status)
                        && status.ValueKind == JsonValueKind.String
                        && status.GetString() is { } value
                        && value is not ("Succeeded" or "succeeded"))
                    {
                        if (value is "Failed" or "failed" or "Canceled" or "canceled")
                        {
                            throw new ProviderIdentityActionException(
                                "longRunningOperationFailed",
                                "De ARM-operation eindigde zonder succesvolle providerstatus.");
                        }

                        nextDelay = RetryDelay(response)
                            ?? TimeSpan.FromMilliseconds(Math.Min(250 * Math.Pow(2, Math.Min(attempt, 5)), 5000));
                        continue;
                    }
                }

                return true;
            }
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested && attemptCancellation.IsCancellationRequested)
            {
                return false;
            }
        }

        return false;
    }

    private static async Task<bool> DelayWithinDeadlineAsync(
        TimeSpan delay,
        Stopwatch elapsed,
        TimeSpan deadline,
        CancellationToken cancellationToken)
    {
        var remaining = deadline - elapsed.Elapsed;
        if (remaining <= TimeSpan.Zero)
        {
            return false;
        }

        if (delay <= TimeSpan.Zero)
        {
            return true;
        }

        if (delay >= remaining)
        {
            await Task.Delay(remaining, cancellationToken);
            return false;
        }

        await Task.Delay(delay, cancellationToken);
        return true;
    }

    private static TimeSpan? RetryDelay(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (response.Headers.RetryAfter?.Date is { } retryAt)
        {
            var delay = retryAt - DateTimeOffset.UtcNow;
            return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
        }

        return null;
    }

    private static ProviderInventoryObject MapSubscription(AzureSubscription subscription)
    {
        var externalId = $"/subscriptions/{subscription.Id}";
        var environment = ClassifyEnvironment(subscription.DisplayName, null, null);
        return new ProviderInventoryObject(
            externalId,
            "azure.subscription",
            subscription.DisplayName,
            externalId,
            subscription.State,
            "azureResourceManager",
            environment == "production" ? "high" : "low",
            subscription.State.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ? "healthy" : "attention",
            true,
            environment == "production",
            new Dictionary<string, object?>
            {
                ["subscriptionId"] = subscription.Id,
                ["subscriptionDisplayName"] = subscription.DisplayName,
                ["resourceType"] = "microsoft.resources/subscriptions",
                ["environment"] = environment,
                ["resourceGraphLagVisible"] = true
            },
            Version(externalId, subscription.State),
            CollectionMethod: "arm-subscriptions",
            Coverage: new Dictionary<string, string> { ["subscription"] = "complete" });
    }

    private static ProviderInventoryObject MapResourceGraphObject(
        JsonElement item,
        IReadOnlyList<AzureSubscription> subscriptions)
    {
        var externalId = RequiredString(item, "id");
        var resourceType = RequiredString(item, "type");
        var objectType = resourceType.Equals(
            "microsoft.resources/subscriptions/resourcegroups",
            StringComparison.OrdinalIgnoreCase)
            ? "azure.resourceGroup"
            : resourceType.Equals(
                "microsoft.compute/virtualmachines",
                StringComparison.OrdinalIgnoreCase)
                ? "azure.virtualMachine"
                : "azure.resource";
        var name = RequiredString(item, "name");
        var subscriptionId = RequiredString(item, "subscriptionId");
        var resourceGroup = item.TryGetProperty("resourceGroup", out var group)
            && group.ValueKind == JsonValueKind.String
            ? group.GetString() ?? string.Empty
            : string.Empty;
        var location = item.TryGetProperty("location", out var locationValue)
            && locationValue.ValueKind == JsonValueKind.String
            ? locationValue.GetString() ?? "global"
            : "global";
        var tags = ReadTags(item);
        var properties = item.TryGetProperty("properties", out var resourceProperties)
            ? resourceProperties.Clone()
            : default;
        var provisioningState = ReadNestedString(properties, "provisioningState") ?? "Unknown";
        var powerState = ReadNestedString(properties, "extended", "instanceView", "powerState", "code")
            ?.Replace("PowerState/", string.Empty, StringComparison.OrdinalIgnoreCase)
            ?? "unknown";
        var environment = ClassifyEnvironment(name, resourceGroup, tags);
        var dependencies = ReadDependencyIds(properties);
        var subscriptionResourceId = $"/subscriptions/{subscriptionId}";
        var groupResourceId = string.IsNullOrWhiteSpace(resourceGroup)
            ? externalId
            : $"{subscriptionResourceId}/resourceGroups/{resourceGroup}";
        var relations = new List<ProviderInventoryRelationship>();
        if (objectType == "azure.resourceGroup")
        {
            relations.Add(new(
                externalId,
                objectType,
                subscriptionResourceId,
                "azure.subscription",
                "IN_SUBSCRIPTION",
                "direct",
                "complete",
                null,
                new Dictionary<string, object?>()));
        }
        else
        {
            relations.Add(new(
                externalId,
                objectType,
                groupResourceId,
                "azure.resourceGroup",
                "IN_RESOURCE_GROUP",
                "direct",
                "complete",
                null,
                new Dictionary<string, object?>()));
            relations.AddRange(dependencies.Select(target => new ProviderInventoryRelationship(
                externalId,
                objectType,
                target,
                "azure.resource",
                "DEPENDS_ON",
                "direct",
                "partial",
                "Resource Graph exposes only dependencies present in the projected resource properties.",
                new Dictionary<string, object?>())));
        }

        return new ProviderInventoryObject(
            externalId,
            objectType,
            name,
            externalId,
            objectType == "azure.virtualMachine" ? powerState : provisioningState,
            "azureResourceGraph",
            environment == "production" ? "high" : environment == "unknown" ? "medium" : "low",
            provisioningState.Equals("Failed", StringComparison.OrdinalIgnoreCase) ? "attention" : "healthy",
            true,
            environment == "production",
            new Dictionary<string, object?>
            {
                ["subscriptionId"] = subscriptionId,
                ["subscriptionDisplayName"] = subscriptions
                    .SingleOrDefault(subscription =>
                        string.Equals(subscription.Id, subscriptionId, StringComparison.OrdinalIgnoreCase))
                    ?.DisplayName ?? subscriptionId,
                ["resourceGroup"] = resourceGroup,
                ["resourceType"] = resourceType,
                ["location"] = location,
                ["tags"] = tags,
                ["provisioningState"] = provisioningState,
                ["powerState"] = powerState,
                ["environment"] = environment,
                ["criticality"] = tags.GetValueOrDefault("criticality") ?? "unknown",
                ["dependencyResourceIds"] = dependencies,
                ["resourceGraphLagVisible"] = true
            },
            Version(externalId, provisioningState, powerState, JsonSerializer.Serialize(tags, JsonOptions)),
            CollectionMethod: "azure-resource-graph",
            Coverage: new Dictionary<string, string>
            {
                ["resourceGraph"] = "complete",
                ["tags"] = "complete",
                ["dependencies"] = dependencies.Length > 0 ? "partial" : "unknown",
                ["vmPowerState"] = objectType == "azure.virtualMachine" ? "cached" : "notApplicable"
            },
            Relationships: relations);
    }

    private static ProviderInventoryObject MapArmVirtualMachine(
        JsonElement model,
        JsonElement instanceView)
    {
        var externalId = RequiredString(model, "id");
        var name = RequiredString(model, "name");
        var resourceGroup = Segment(externalId, "resourceGroups");
        var subscriptionId = Segment(externalId, "subscriptions");
        var tags = ReadTags(model);
        var properties = model.GetProperty("properties");
        var provisioningState = ReadNestedString(properties, "provisioningState") ?? "Unknown";
        var powerState = instanceView.TryGetProperty("statuses", out var statuses)
            ? statuses.EnumerateArray()
                .Select(status => status.TryGetProperty("code", out var code) ? code.GetString() : null)
                .FirstOrDefault(code => code?.StartsWith("PowerState/", StringComparison.OrdinalIgnoreCase) == true)
                ?.Replace("PowerState/", string.Empty, StringComparison.OrdinalIgnoreCase)
                ?? "unknown"
            : "unknown";
        var dependencies = ReadDependencyIds(properties);
        var environment = ClassifyEnvironment(name, resourceGroup, tags);
        return new ProviderInventoryObject(
            externalId,
            "azure.virtualMachine",
            name,
            externalId,
            powerState,
            "azureResourceManager",
            environment == "production" ? "high" : environment == "unknown" ? "medium" : "low",
            provisioningState.Equals("Succeeded", StringComparison.OrdinalIgnoreCase) ? "healthy" : "attention",
            true,
            environment == "production",
            new Dictionary<string, object?>
            {
                ["subscriptionId"] = subscriptionId,
                ["subscriptionDisplayName"] = subscriptionId,
                ["resourceGroup"] = resourceGroup,
                ["resourceType"] = RequiredString(model, "type"),
                ["location"] = RequiredString(model, "location"),
                ["tags"] = tags,
                ["provisioningState"] = provisioningState,
                ["powerState"] = powerState,
                ["environment"] = environment,
                ["criticality"] = tags.GetValueOrDefault("criticality") ?? "unknown",
                ["dependencyResourceIds"] = dependencies,
                ["resourceGraphLagVisible"] = false
            },
            Version(externalId, provisioningState, powerState, model.GetRawText()),
            CollectionMethod: "arm-live-instance-view",
            Coverage: new Dictionary<string, string>
            {
                ["resourceGraph"] = "cached",
                ["tags"] = "live",
                ["dependencies"] = dependencies.Length > 0 ? "partial" : "unknown",
                ["vmPowerState"] = "live"
            },
            Relationships: dependencies.Select(target => new ProviderInventoryRelationship(
                externalId,
                "azure.virtualMachine",
                target,
                "azure.resource",
                "DEPENDS_ON",
                "direct",
                "partial",
                "ARM model exposes only directly referenced resource IDs.",
                new Dictionary<string, object?>())).ToArray());
    }

    private static async Task<ProviderIdentityActionException> NormalizeFailureAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var safeCode = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "tokenExpired",
            HttpStatusCode.Forbidden => "missingPermission",
            HttpStatusCode.NotFound => "azureResourceNotFound",
            HttpStatusCode.TooManyRequests => "TooManyRequests",
            HttpStatusCode.Conflict => "providerConflict",
            _ => "azureRequestFailed"
        };
        var retryable = response.StatusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;
        int? retryAfter = response.Headers.RetryAfter?.Delta is { } delay
            ? Math.Clamp((int)Math.Ceiling(delay.TotalSeconds), 0, 30)
            : retryable
                ? 1
                : null;
        string? providerCode = null;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (document.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String)
            {
                providerCode = code.GetString();
            }
        }
        catch (JsonException)
        {
            // Provider payloads are intentionally not copied into the normalized error.
        }

        return new ProviderIdentityActionException(
            safeCode,
            $"Azure Resource Manager weigerde de request ({providerCode ?? safeCode}).",
            retryable,
            retryAfter);
    }

    private static void EnsureManagementUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(uri.Host, "management.azure.com", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ProviderIdentityActionException(
                "providerOriginRejected",
                "De Azureprovider weigerde een niet-allowlisted continuation- of status-URL.");
        }
    }

    private static string RequireResourceId(string value)
    {
        if (!value.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase)
            || value.Contains("..", StringComparison.Ordinal)
            || value.Contains('?')
            || value.Contains('#'))
        {
            throw new ProviderIdentityActionException(
                "resourceIdInvalid",
                "Het Azure resource-id is ongeldig.");
        }

        return value;
    }

    private static string RequiredString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? throw new ProviderIdentityActionException("azurePayloadInvalid", $"Azure veld {name} is leeg.")
            : throw new ProviderIdentityActionException("azurePayloadInvalid", $"Azure veld {name} ontbreekt.");

    private static string? ReadNestedString(JsonElement root, params string[] path)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var current = root;
        foreach (var segment in path)
        {
            if (!current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    private static long? ReadNestedLong(JsonElement root, params string[] path)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var current = root;
        foreach (var segment in path)
        {
            if (!current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.Number when current.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(
                current.GetString(),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => null
        };
    }

    private static string[] ReadStringArray(JsonElement root, params string[] path)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var current = root;
        foreach (var segment in path)
        {
            if (!current.TryGetProperty(segment, out current))
            {
                return [];
            }
        }

        return current.ValueKind == JsonValueKind.Array
            ? current.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Cast<string>()
                .Take(50)
                .ToArray()
            : [];
    }

    private static string[] ReadImpactValues(
        JsonElement properties,
        string arrayName,
        string valueName)
    {
        if (properties.ValueKind != JsonValueKind.Object
            || !properties.TryGetProperty("impact", out var impact)
            || impact.ValueKind != JsonValueKind.Object
            || !impact.TryGetProperty(arrayName, out var values)
            || values.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return values.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String
                ? item.GetString()
                : ReadNestedString(item, valueName))
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Cast<string>()
            .Take(50)
            .ToArray();
    }

    private static string? ReadTopLevelString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? ReadTopLevelLong(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(
                value.GetString(),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => null
        };
    }

    private static decimal? ReadDecimal(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
            JsonValueKind.String when decimal.TryParse(
                value.GetString(),
                System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => null
        };
    }

    private static decimal? ReadNestedDecimal(
        JsonElement root,
        string parent,
        string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(parent, out var value)
            ? ReadDecimal(value, name)
            : null;

    private static bool HasNonEmptyArray(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Array
        && value.GetArrayLength() > 0;

    private static bool HasPresentObject(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Object
        && value.EnumerateObject().Any();

    private static string? ReadRowString(JsonElement[] values, int index)
    {
        if (index < 0 || index >= values.Length)
        {
            return null;
        }

        return values[index].ValueKind == JsonValueKind.String
            ? values[index].GetString()
            : values[index].ToString();
    }

    private static decimal? ReadRowDecimal(JsonElement[] values, int index)
    {
        if (index < 0 || index >= values.Length)
        {
            return null;
        }

        var value = values[index];
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
            JsonValueKind.String when decimal.TryParse(
                value.GetString(),
                System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => null
        };
    }

    private static string ParentScope(string resourceId)
    {
        var marker = resourceId.LastIndexOf(
            "/providers/Microsoft.Authorization/locks/",
            StringComparison.OrdinalIgnoreCase);
        return marker > 0 ? resourceId[..marker] : resourceId;
    }

    private static string AdvisorRisk(string? impact) =>
        impact?.ToLowerInvariant() switch
        {
            "high" => "high",
            "medium" => "medium",
            _ => "low"
        };

    private static bool IsPrivilegedAzureRole(string? roleName, string? roleDefinitionId)
    {
        var normalized = $"{roleName} {roleDefinitionId}".ToLowerInvariant();
        return normalized.Contains("owner", StringComparison.Ordinal)
            || normalized.Contains("contributor", StringComparison.Ordinal)
            || normalized.Contains("user access administrator", StringComparison.Ordinal)
            || normalized.Contains("role based access control administrator", StringComparison.Ordinal);
    }

    private static string Base64Url(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static Dictionary<string, string> ReadTags(JsonElement item)
    {
        if (!item.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        return tags.EnumerateObject()
            .Where(property => property.Value.ValueKind == JsonValueKind.String)
            .Take(100)
            .ToDictionary(
                property => property.Name,
                property => property.Value.GetString() ?? string.Empty,
                StringComparer.OrdinalIgnoreCase);
    }

    private static string[] ReadDependencyIds(JsonElement properties)
    {
        if (properties.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectIds(properties, result, 0);
        return result.Where(item => item.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase))
            .Take(100)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void CollectIds(JsonElement value, HashSet<string> result, int depth)
    {
        if (depth > 10 || result.Count >= 100)
        {
            return;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (property.NameEquals("id")
                    && property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() is { } id)
                {
                    result.Add(id);
                }
                else
                {
                    CollectIds(property.Value, result, depth + 1);
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                CollectIds(item, result, depth + 1);
            }
        }
    }

    private static string[] ReadStrings(JsonElement item, string name) =>
        item.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray()
                .Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()!)
                .ToArray()
            : [];

    private static bool ActionMatches(string pattern, string action)
    {
        if (pattern == "*")
        {
            return true;
        }

        if (pattern.EndsWith('*'))
        {
            return action.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(pattern, action, StringComparison.OrdinalIgnoreCase);
    }

    private static string ClassifyEnvironment(
        string name,
        string? resourceGroup,
        IReadOnlyDictionary<string, string>? tags)
    {
        string? explicitValue = null;
        if (tags is not null
            && !tags.TryGetValue("environment", out explicitValue))
        {
            tags.TryGetValue("env", out explicitValue);
        }

        explicitValue = explicitValue?.Trim().ToLowerInvariant();
        if (explicitValue is "production" or "prod")
        {
            return "production";
        }

        if (explicitValue is "development" or "dev" or "test" or "sandbox" or "nonproduction" or "non-production")
        {
            return "nonProduction";
        }

        var combined = $"{name} {resourceGroup}".ToLowerInvariant();
        if (combined.Contains("prod", StringComparison.Ordinal))
        {
            return "production";
        }

        return "unknown";
    }

    private static string Segment(string resourceId, string name)
    {
        var segments = resourceId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (string.Equals(segments[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return segments[index + 1];
            }
        }

        throw new ProviderIdentityActionException(
            "resourceIdInvalid",
            $"Het Azure resource-id bevat geen {name}-segment.");
    }

    private static long Version(params string[] parts)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts)));
        return BitConverter.ToInt64(hash, 0) & long.MaxValue;
    }

    private static List<string> ProviderRequestIds(HttpResponseMessage response)
    {
        var result = new List<string>();
        foreach (var name in new[] { "x-ms-request-id", "x-ms-correlation-request-id", "request-id" })
        {
            if (response.Headers.TryGetValues(name, out var values))
            {
                result.AddRange(values.Where(value => value.Length <= 200));
            }
        }

        return result.Distinct(StringComparer.Ordinal).ToList();
    }

    private static string StringParameter(
        IReadOnlyDictionary<string, object?> values,
        string name) =>
        values.TryGetValue(name, out var value)
            ? value switch
            {
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
                _ => value?.ToString() ?? string.Empty
            }
            : string.Empty;

    private static string EncodeContinuation(string value) =>
        $"arg:{Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}";

    private static string? DecodeContinuation(string? value)
    {
        if (value is null)
        {
            return null;
        }

        if (!value.StartsWith("arg:", StringComparison.Ordinal))
        {
            throw new ProviderIdentityActionException(
                "continuationInvalid",
                "De Resource Graph-continuation is ongeldig.");
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value["arg:".Length..]));
        }
        catch (FormatException)
        {
            throw new ProviderIdentityActionException(
                "continuationInvalid",
                "De Resource Graph-continuation is ongeldig.");
        }
    }

    private static ProviderInventoryPage Error(
        string code,
        string message,
        bool retryable = false,
        int? retryAfter = null) =>
        new(
            [],
            null,
            null,
            new NormalizedProviderError(
                code == "tokenExpired" ? "authentication" : "provider",
                code,
                message,
                retryable,
                retryAfter,
                McopConstants.AzureProviderCode,
                null),
            false,
            true);

    private sealed record AzureSubscription(string Id, string DisplayName, string State);
    private sealed record SentinelWorkspace(string Id, string Name, string SubscriptionId);
    private sealed record ResourceGraphPage(
        IReadOnlyList<ProviderInventoryObject> Items,
        string? SkipToken);
    private sealed record PermissionSet(
        IReadOnlyList<string> Actions,
        IReadOnlyList<string> NotActions);
}
