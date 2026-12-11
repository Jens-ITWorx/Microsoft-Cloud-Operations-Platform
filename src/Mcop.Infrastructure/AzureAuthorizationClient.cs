using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Identity.Client;

namespace Mcop.Infrastructure;

public sealed class AzureAuthorizationClient(
    IConfiguration configuration,
    ISecretProtector protector,
    IHttpClientFactory httpClientFactory,
    McopDbContext database) : IAzureAuthorizationClient, IAzureTokenProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<ProviderAuthorizationStart> StartAsync(
        Tenant tenant,
        ActorContext actor,
        ProviderConnection connection,
        IReadOnlyList<string> requestedCapabilityGroups,
        string returnUrl,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateCapabilityGroups(requestedCapabilityGroups);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var redirectUri = IsMockProfile()
            ? BuildRedirectUri()
            : GetRequiredLiveSettings(tenant).RedirectUri;
        var transient = new AzureTransientState(
            verifier,
            redirectUri,
            tenant.ExternalTenantId,
            returnUrl,
            CapabilityRefreshService.ParseObservedState(connection.ConfigurationJson).Scenario);
        var encrypted = protector.Protect(
            FlowPurpose(connection.Id, actor.PlatformUserId),
            JsonSerializer.SerializeToUtf8Bytes(transient, JsonOptions));
        var authorizationUrl = IsMockProfile()
            ? $"{redirectUri}?code=mock-success&state={Uri.EscapeDataString(state)}"
            : BuildAuthorizationUrl(GetRequiredLiveSettings(tenant), state, challenge);
        return Task.FromResult(new ProviderAuthorizationStart(
            state,
            "authorizationCodePkce",
            authorizationUrl,
            encrypted,
            protector.CurrentKeyId,
            DateTimeOffset.UtcNow.AddMinutes(10)));
    }

    public async Task<ProviderAuthorizationCompletion> CompleteAsync(
        Tenant tenant,
        ActorContext actor,
        ProviderConnection connection,
        ProviderAuthFlow flow,
        string authorizationCode,
        CancellationToken cancellationToken)
    {
        var transient = ReadTransient(connection, actor, flow);
        if (!string.Equals(
                transient.ExpectedTenantId,
                tenant.ExternalTenantId,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderAuthenticationException(
                "wrongTenant",
                "De Azure-connectieflow hoort niet bij de actieve tenant.");
        }

        if (IsMockProfile())
        {
            return CompleteMock(transient, authorizationCode);
        }

        var settings = GetRequiredLiveSettings(tenant);
        byte[]? serializedCache = null;
        try
        {
            var application = BuildConfidentialClient(settings);
            application.UserTokenCache.SetAfterAccess(args =>
            {
                if (args.HasStateChanged)
                {
                    serializedCache = args.TokenCache.SerializeMsalV3();
                }
            });
            var result = await application
                .AcquireTokenByAuthorizationCode([McopConstants.AzureDelegatedScope], authorizationCode)
                .WithPkceCodeVerifier(transient.CodeVerifier)
                .ExecuteAsync(cancellationToken);
            if (!string.Equals(result.TenantId, settings.TenantId, StringComparison.OrdinalIgnoreCase))
            {
                throw new ProviderAuthenticationException(
                    "wrongTenant",
                    "Microsoft heeft een Azure-token voor een andere tenant uitgegeven.");
            }

            await ValidateSubscriptionsAsync(result.AccessToken, cancellationToken);
            if (serializedCache is null || serializedCache.Length == 0)
            {
                throw new ProviderAuthenticationException(
                    "tokenCacheUnavailable",
                    "De afzonderlijke Azure-tokencache kon niet veilig worden opgeslagen.");
            }

            return new ProviderAuthorizationCompletion(
                result.Account.HomeAccountId.Identifier,
                result.Account.Username,
                result.TenantId,
                ["Azure.RBAC.Reader"],
                [],
                false,
                result.ExpiresOn,
                protector.Protect(
                    TokenCachePurpose(connection.Id, actor.PlatformUserId),
                    serializedCache),
                protector.CurrentKeyId,
                [
                    "Tenant, Azure Resource Manager-audience en subscriptionread zijn server-side gevalideerd.",
                    "VM-writecapabilities blijven uit totdat effectieve RBAC-actions apart zijn gediagnosticeerd."
                ]);
        }
        catch (MsalUiRequiredException)
        {
            throw new ProviderAuthenticationException(
                "reauthenticationRequired",
                "Microsoft vereist opnieuw aanmelden of Azure-consent.",
                "reauthenticationRequired");
        }
        catch (MsalServiceException exception)
        {
            throw new ProviderAuthenticationException(
                NormalizeMsalCode(exception.ErrorCode),
                "Microsoft heeft de Azure authorization-code-uitwisseling veilig geweigerd.");
        }
    }

    public async Task<string> AcquireAccessTokenAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken)
    {
        if (IsMockProfile())
        {
            throw new ProviderAuthenticationException(
                "mockTokenBoundary",
                "Mockmode maakt geen Azure-toegangstoken.");
        }

        var session = context.Session;
        if (session?.EncryptedTokenCache is null || string.IsNullOrWhiteSpace(session.KeyId))
        {
            throw new ProviderAuthenticationException(
                "reauthenticationRequired",
                "De server-side Azure-tokencache ontbreekt.",
                "reauthenticationRequired");
        }

        var tenant = await database.Tenants.AsNoTracking().SingleAsync(
            item => item.Id == context.TenantId,
            cancellationToken);
        var settings = GetRequiredLiveSettings(tenant);
        var cache = protector.Unprotect(
            TokenCachePurpose(context.Connection.Id, context.ActorId),
            session.EncryptedTokenCache,
            session.KeyId);
        byte[]? updatedCache = null;
        try
        {
            var application = BuildConfidentialClient(settings);
            application.UserTokenCache.SetBeforeAccess(
                args => args.TokenCache.DeserializeMsalV3(cache, shouldClearExistingCache: true));
            application.UserTokenCache.SetAfterAccess(args =>
            {
                if (args.HasStateChanged)
                {
                    updatedCache = args.TokenCache.SerializeMsalV3();
                }
            });
            var account = await application.GetAccountAsync(session.AccountSubject);
            if (account is null)
            {
                throw new ProviderAuthenticationException(
                    "reauthenticationRequired",
                    "Het verbonden Azure-account ontbreekt in de server-side cache.",
                    "reauthenticationRequired");
            }

            var result = await application
                .AcquireTokenSilent([McopConstants.AzureDelegatedScope], account)
                .ExecuteAsync(cancellationToken);
            if (!string.Equals(result.TenantId, settings.TenantId, StringComparison.OrdinalIgnoreCase))
            {
                throw new ProviderAuthenticationException(
                    "wrongTenant",
                    "Het Azure-token hoort niet bij de actieve tenant.");
            }

            if (updatedCache is not null)
            {
                var tracked = await database.ProviderSessions.SingleAsync(
                    item => item.Id == session.Id
                        && item.ProviderConnectionId == context.Connection.Id
                        && item.ActorId == context.ActorId,
                    cancellationToken);
                tracked.EncryptedTokenCache = protector.Protect(
                    TokenCachePurpose(context.Connection.Id, context.ActorId),
                    updatedCache);
                tracked.KeyId = protector.CurrentKeyId;
                tracked.ExpiresAt = result.ExpiresOn;
                tracked.LastUsedAt = DateTimeOffset.UtcNow;
                tracked.UpdatedAt = DateTimeOffset.UtcNow;
                await database.SaveChangesAsync(cancellationToken);
            }

            return result.AccessToken;
        }
        catch (MsalUiRequiredException)
        {
            throw new ProviderAuthenticationException(
                "reauthenticationRequired",
                "Microsoft vereist opnieuw aanmelden voor Azure.",
                "reauthenticationRequired");
        }
    }

    private ProviderAuthorizationCompletion CompleteMock(
        AzureTransientState transient,
        string authorizationCode)
    {
        var received = Encoding.UTF8.GetBytes(authorizationCode);
        var expected = Encoding.UTF8.GetBytes("mock-success");
        if (received.Length != expected.Length
            || !CryptographicOperations.FixedTimeEquals(received, expected))
        {
            throw new ProviderAuthenticationException(
                "authorizationCodeInvalid",
                "De mock Azure authorization code is ongeldig of al gebruikt.");
        }

        if (transient.Scenario == "azure-wrong-tenant")
        {
            throw new ProviderAuthenticationException(
                "wrongTenant",
                "De Azure-tenant komt niet overeen met de actieve tenant.");
        }

        if (transient.Scenario == "azure-expired-token")
        {
            throw new ProviderAuthenticationException(
                "reauthenticationRequired",
                "De Azure-sessie is verlopen en moet opnieuw worden gestart.",
                "reauthenticationRequired");
        }

        var state = MockTenantSeederAzureState.ForScenario(transient.Scenario);
        return new ProviderAuthorizationCompletion(
            "mock-alex-admin-azure",
            "alex.admin@northwind.example",
            transient.ExpectedTenantId,
            state.GrantedPermissions,
            state.DirectoryRoles,
            state.LiveWritesEnabled,
            DateTimeOffset.UtcNow.AddHours(8),
            null,
            null,
            ["Mock Azure tenant-, audience-, subscription- en RBAC-controle is geslaagd."]);
    }

    private AzureTransientState ReadTransient(
        ProviderConnection connection,
        ActorContext actor,
        ProviderAuthFlow flow)
    {
        if (flow.EncryptedTransientState is null || string.IsNullOrWhiteSpace(flow.KeyId))
        {
            throw new ProviderAuthenticationException(
                "flowStateUnavailable",
                "De versleutelde Azure-connectiestate ontbreekt.");
        }

        try
        {
            var plaintext = protector.Unprotect(
                FlowPurpose(connection.Id, actor.PlatformUserId),
                flow.EncryptedTransientState,
                flow.KeyId);
            return JsonSerializer.Deserialize<AzureTransientState>(plaintext, JsonOptions)
                ?? throw new ProviderAuthenticationException(
                    "flowStateInvalid",
                    "De Azure-connectiestate is ongeldig.");
        }
        catch (CryptographicException)
        {
            throw new ProviderAuthenticationException(
                "flowStateInvalid",
                "De Azure-connectiestate kon niet veilig worden gevalideerd.");
        }
    }

    private async Task ValidateSubscriptionsAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "https://management.azure.com/subscriptions?api-version=2022-12-01");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await httpClientFactory.CreateClient("mcop-azure").SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderAuthenticationException(
                "subscriptionValidationFailed",
                "De zichtbare Azure-subscriptions konden niet veilig worden gevalideerd.");
        }
    }

    private IConfidentialClientApplication BuildConfidentialClient(AzureLiveSettings settings)
    {
        if (!File.Exists(settings.ClientSecretFile))
        {
            throw new ProviderAuthenticationException(
                "configurationIncomplete",
                "Het Azure client-credentialbestand ontbreekt.");
        }

        var secret = File.ReadAllText(settings.ClientSecretFile).Trim();
        if (secret.Length < 16)
        {
            throw new ProviderAuthenticationException(
                "configurationIncomplete",
                "Het Azure client credential is niet bruikbaar.");
        }

        return ConfidentialClientApplicationBuilder
            .Create(settings.ClientId)
            .WithAuthority($"https://login.microsoftonline.com/{settings.TenantId}")
            .WithClientSecret(secret)
            .WithRedirectUri(settings.RedirectUri)
            .Build();
    }

    private AzureLiveSettings GetRequiredLiveSettings(Tenant tenant)
    {
        var clientId = configuration["MCOP_AZURE_PROVIDER_CLIENT_ID"];
        var tenantId = configuration["MCOP_AZURE_TENANT_ID"];
        var secretFile = configuration["MCOP_AZURE_PROVIDER_CLIENT_SECRET_FILE"];
        var redirectUri = configuration["MCOP_AZURE_REDIRECT_URI"] ?? BuildRedirectUri();
        if (!Guid.TryParse(clientId, out _)
            || !Guid.TryParse(tenantId, out _)
            || string.IsNullOrWhiteSpace(secretFile)
            || !Uri.TryCreate(redirectUri, UriKind.Absolute, out var callback)
            || callback.Scheme != Uri.UriSchemeHttps)
        {
            throw new ProviderAuthenticationException(
                "configurationIncomplete",
                "Configureer Azure client ID, tenant ID, HTTPS redirect URI en een client-secretbestand.");
        }

        if (!string.Equals(tenant.ExternalTenantId, tenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderAuthenticationException(
                "wrongTenant",
                "De geconfigureerde Azure tenant komt niet overeen met de actieve platformtenant.");
        }

        return new AzureLiveSettings(clientId, tenantId, Path.GetFullPath(secretFile), redirectUri);
    }

    private string BuildRedirectUri()
    {
        var origin = configuration["MCOP_PUBLIC_ORIGIN"]?.TrimEnd('/') ?? "http://localhost:3000";
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            throw new ProviderAuthenticationException(
                "configurationIncomplete",
                "MCOP_PUBLIC_ORIGIN is ongeldig.");
        }

        return $"{origin}/api/v1/providers/azure/callback";
    }

    private static string BuildAuthorizationUrl(
        AzureLiveSettings settings,
        string state,
        string challenge)
    {
        var scopes = string.Join(
            ' ',
            "openid",
            "profile",
            "offline_access",
            McopConstants.AzureDelegatedScope);
        var query = new Dictionary<string, string>
        {
            ["client_id"] = settings.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = settings.RedirectUri,
            ["response_mode"] = "query",
            ["scope"] = scopes,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["prompt"] = "select_account"
        };
        return $"https://login.microsoftonline.com/{settings.TenantId}/oauth2/v2.0/authorize?{string.Join('&', query.Select(item => $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value)}"))}";
    }

    private static void ValidateCapabilityGroups(IReadOnlyList<string> groups)
    {
        var unknown = groups.FirstOrDefault(item => item is not ("resource-read" or "vm-operate"));
        if (unknown is not null)
        {
            throw new ProviderAuthenticationException(
                "capabilityGroupUnsupported",
                "De aangevraagde Azure-capabilitygroep is niet geregistreerd.");
        }
    }

    private bool IsMockProfile() =>
        string.Equals(configuration["MCOP_PROFILE"], "mock", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeMsalCode(string? code) => code switch
    {
        "invalid_grant" => "authorizationCodeInvalid",
        "access_denied" => "consentDenied",
        _ => "identityProviderRejected"
    };

    private static string FlowPurpose(Guid connectionId, Guid actorId) =>
        $"azure-auth-flow:{connectionId:D}:{actorId:D}";

    private static string TokenCachePurpose(Guid connectionId, Guid actorId) =>
        $"azure-token-cache:{connectionId:D}:{actorId:D}";

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record AzureTransientState(
        string CodeVerifier,
        string RedirectUri,
        string ExpectedTenantId,
        string ReturnUrl,
        string Scenario);

    private sealed record AzureLiveSettings(
        string ClientId,
        string TenantId,
        string ClientSecretFile,
        string RedirectUri);
}

public static class MockTenantSeederAzureState
{
    private static readonly string[] VmActions =
    [
        "Microsoft.Compute/virtualMachines/read",
        "Microsoft.Compute/virtualMachines/instanceView/read",
        "Microsoft.Compute/virtualMachines/start/action",
        "Microsoft.Compute/virtualMachines/deallocate/action",
        "Microsoft.Compute/virtualMachines/restart/action"
    ];
    private static readonly string[] GovernanceReadActions =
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

    public static ProviderObservedState ForScenario(string scenario)
    {
        var missing = scenario == "azure-missing-permission";
        return new ProviderObservedState(
            scenario,
            missing
                ? ["Azure.RBAC.Reader"]
                : new[] { "Azure.RBAC.Reader" }
                    .Concat(VmActions)
                    .Concat(GovernanceReadActions)
                    .ToArray(),
            [],
            [],
            !missing);
    }
}
