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

public sealed class GraphAuthorizationClient(
    IConfiguration configuration,
    ISecretProtector protector,
    IHttpClientFactory httpClientFactory,
    McopDbContext database) : IGraphAuthorizationClient, IGraphTokenProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyList<string> IdentityReadScopes =
        ["User.Read", "User.Read.All", "GroupMember.Read.All", "Organization.Read.All"];
    private static readonly IReadOnlyList<string> IdentityGovernanceReadScopes =
    [
        "RoleManagement.Read.Directory",
        "RoleAssignmentSchedule.Read.Directory",
        "RoleEligibilitySchedule.Read.Directory",
        "AuditLog.Read.All",
        "Policy.Read.All",
        "AccessReview.Read.All",
        "Application.Read.All",
        "Directory.Read.All"
    ];
    private static readonly IReadOnlyList<string> CollaborationReadScopes =
    [
        "Group.Read.All",
        "Team.ReadBasic.All",
        "Channel.ReadBasic.All",
        "ChannelMember.Read.All",
        "Sites.Read.All",
        "Reports.Read.All"
    ];
    private static readonly IReadOnlyList<string> DeviceReadScopes =
    [
        "DeviceManagementManagedDevices.Read.All",
        "Device.Read.All",
        "DeviceManagementServiceConfig.Read.All",
        "DeviceManagementConfiguration.Read.All",
        "DeviceManagementApps.Read.All"
    ];
    private static readonly IReadOnlyList<string> SecurityOperationsReadScopes =
    [
        "ServiceHealth.Read.All",
        "SecurityIncident.Read.All",
        "SecurityAlert.Read.All",
        "eDiscovery.Read.All",
        "RecordsManagement.Read.All"
    ];
    private static readonly IReadOnlySet<string> IdentityWriteScopes = new HashSet<string>(
        [
            "User.Create",
            "User.EnableDisableAccount.All",
            "User.ReadUpdate.All",
            "User.ReadWrite.All",
            "User.RevokeSessions.All",
            "GroupMember.ReadWrite.All",
            "LicenseAssignment.ReadWrite.All",
            "DeviceManagementManagedDevices.PrivilegedOperations.All"
        ],
        StringComparer.OrdinalIgnoreCase);

    public Task<ProviderAuthorizationStart> StartAsync(
        Tenant tenant,
        ActorContext actor,
        ProviderConnection connection,
        IReadOnlyList<string> requestedCapabilityGroups,
        string returnUrl,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(64));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(10);
        var isMock = IsMockProfile();
        var requestedScopes = ResolveScopes(requestedCapabilityGroups);
        var redirectUri = isMock
            ? BuildRedirectUri()
            : GetRequiredLiveSettings(tenant).RedirectUri;
        var transient = new GraphTransientState(
            verifier,
            requestedScopes,
            redirectUri,
            tenant.ExternalTenantId,
            returnUrl,
            CapabilityRefreshService.ParseObservedState(connection.ConfigurationJson).Scenario);
        var protectedTransient = protector.Protect(
            Purpose(connection.Id, actor.PlatformUserId),
            JsonSerializer.SerializeToUtf8Bytes(transient, JsonOptions));

        var authorizationUrl = isMock
            ? $"{redirectUri}?code=mock-success&state={Uri.EscapeDataString(state)}"
            : BuildMicrosoftAuthorizationUrl(
                GetRequiredLiveSettings(tenant),
                state,
                challenge,
                requestedScopes);
        return Task.FromResult(new ProviderAuthorizationStart(
            state,
            "authorizationCodePkce",
            authorizationUrl,
            protectedTransient,
            protector.CurrentKeyId,
            expiresAt));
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
        if (!string.Equals(transient.ExpectedTenantId, tenant.ExternalTenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderAuthenticationException(
                "wrongTenant",
                "De connectieflow is niet aan de actieve tenant gebonden.");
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
                .AcquireTokenByAuthorizationCode(transient.Scopes, authorizationCode)
                .WithPkceCodeVerifier(transient.CodeVerifier)
                .ExecuteAsync(cancellationToken);
            await ValidateOrganizationAsync(result.AccessToken, settings.TenantId, result.TenantId, cancellationToken);
            if (serializedCache is null || serializedCache.Length == 0)
            {
                throw new ProviderAuthenticationException(
                    "tokenCacheUnavailable",
                    "De delegated tokencache kon niet veilig worden opgeslagen.");
            }

            return new ProviderAuthorizationCompletion(
                result.Account.HomeAccountId.Identifier,
                result.Account.Username,
                result.TenantId,
                result.Scopes.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                [],
                transient.Scopes.Any(IdentityWriteScopes.Contains),
                result.ExpiresOn,
                protector.Protect(TokenCachePurpose(connection.Id, actor.PlatformUserId), serializedCache),
                protector.CurrentKeyId,
                ["Tenant, Graph audience en delegated permissions zijn server-side gevalideerd."]);
        }
        catch (MsalUiRequiredException)
        {
            throw new ProviderAuthenticationException(
                "reauthenticationRequired",
                "Microsoft vereist opnieuw aanmelden of consent.",
                "reauthenticationRequired");
        }
        catch (MsalServiceException exception)
        {
            throw new ProviderAuthenticationException(
                NormalizeMsalCode(exception.ErrorCode),
                "Microsoft heeft de authorization-code-uitwisseling veilig geweigerd.");
        }
    }

    public async Task<string> AcquireAccessTokenAsync(
        ProviderAdapterContext context,
        IReadOnlyList<string> scopes,
        CancellationToken cancellationToken)
    {
        if (IsMockProfile())
        {
            throw new ProviderAuthenticationException(
                "mockTokenBoundary",
                "Mockmode gebruikt geen toegangstoken.");
        }

        var session = context.Session;
        if (session?.EncryptedTokenCache is null || string.IsNullOrWhiteSpace(session.KeyId))
        {
            throw new ProviderAuthenticationException(
                "reauthenticationRequired",
                "De server-side Graph-tokencache ontbreekt.",
                "reauthenticationRequired");
        }

        var tenant = await database.Tenants.AsNoTracking().SingleAsync(
            item => item.Id == context.TenantId,
            cancellationToken);
        var settings = GetRequiredLiveSettings(tenant);
        var serializedCache = protector.Unprotect(
            TokenCachePurpose(context.Connection.Id, context.ActorId),
            session.EncryptedTokenCache,
            session.KeyId);
        byte[]? updatedCache = null;
        try
        {
            var application = BuildConfidentialClient(settings);
            application.UserTokenCache.SetBeforeAccess(
                args => args.TokenCache.DeserializeMsalV3(serializedCache, shouldClearExistingCache: true));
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
                    "Het verbonden Graphaccount ontbreekt in de server-side cache.",
                    "reauthenticationRequired");
            }

            var result = await application.AcquireTokenSilent(scopes, account).ExecuteAsync(cancellationToken);
            if (!string.Equals(result.TenantId, settings.TenantId, StringComparison.OrdinalIgnoreCase))
            {
                throw new ProviderAuthenticationException(
                    "wrongTenant",
                    "Het Graph-token hoort niet bij de geconfigureerde tenant.");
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
                "Microsoft vereist opnieuw aanmelden.",
                "reauthenticationRequired");
        }
    }

    private ProviderAuthorizationCompletion CompleteMock(
        GraphTransientState transient,
        string authorizationCode)
    {
        var receivedCode = Encoding.UTF8.GetBytes(authorizationCode);
        var expectedCode = Encoding.UTF8.GetBytes("mock-success");
        if (receivedCode.Length != expectedCode.Length
            || !CryptographicOperations.FixedTimeEquals(receivedCode, expectedCode))
        {
            throw new ProviderAuthenticationException(
                "authorizationCodeInvalid",
                "De mock authorization code is ongeldig of al gebruikt.");
        }

        if (transient.Scenario == "wrong-tenant")
        {
            throw new ProviderAuthenticationException(
                "wrongTenant",
                "De Graphorganisatie komt niet overeen met de actieve tenant.");
        }

        if (transient.Scenario == "expired-token")
        {
            throw new ProviderAuthenticationException(
                "reauthenticationRequired",
                "De providersessie is verlopen en moet opnieuw worden gestart.",
                "reauthenticationRequired");
        }

        var scopes = transient.Scenario == "missing-permission"
            ? new[] { "User.Read" }
            : new[]
            {
                "User.Read.All",
                "User.Create",
                "User.EnableDisableAccount.All",
                "User.ReadUpdate.All",
                "User.ReadWrite.All",
                "User.RevokeSessions.All",
                "GroupMember.Read.All",
                "GroupMember.ReadWrite.All",
                "LicenseAssignment.Read.All",
                "LicenseAssignment.ReadWrite.All",
                "Directory.Read.All",
                "Organization.Read.All",
                "RoleManagement.Read.Directory",
                "RoleAssignmentSchedule.Read.Directory",
                "RoleEligibilitySchedule.Read.Directory",
                "AuditLog.Read.All",
                "Policy.Read.All",
                "AccessReview.Read.All",
                "Application.Read.All",
                "Group.Read.All",
                "Team.ReadBasic.All",
                "Channel.ReadBasic.All",
                "ChannelMember.Read.All",
                "Sites.Read.All",
                "Reports.Read.All",
                "Device.Read.All",
                "DeviceManagementManagedDevices.Read.All",
                "DeviceManagementServiceConfig.Read.All",
                "DeviceManagementConfiguration.Read.All",
                "DeviceManagementApps.Read.All",
                "ServiceHealth.Read.All",
                "SecurityIncident.Read.All",
                "SecurityAlert.Read.All",
                "eDiscovery.Read.All",
                "RecordsManagement.Read.All"
            };
        return new ProviderAuthorizationCompletion(
            "mock-alex-admin",
            "alex.admin@northwind.example",
            transient.ExpectedTenantId,
            scopes,
            ["User Administrator", "Groups Administrator", "License Administrator"],
            true,
            DateTimeOffset.UtcNow.AddHours(8),
            null,
            null,
            ["Mock Graph tenant- en consentcallback is gevalideerd; er is geen echt token aangemaakt."]);
    }

    private GraphTransientState ReadTransient(
        ProviderConnection connection,
        ActorContext actor,
        ProviderAuthFlow flow)
    {
        if (flow.EncryptedTransientState is null || string.IsNullOrWhiteSpace(flow.KeyId))
        {
            throw new ProviderAuthenticationException(
                "flowStateUnavailable",
                "De versleutelde connectiestate ontbreekt.");
        }

        try
        {
            var plaintext = protector.Unprotect(
                Purpose(connection.Id, actor.PlatformUserId),
                flow.EncryptedTransientState,
                flow.KeyId);
            return JsonSerializer.Deserialize<GraphTransientState>(plaintext, JsonOptions)
                ?? throw new ProviderAuthenticationException(
                    "flowStateInvalid",
                    "De connectiestate is ongeldig.");
        }
        catch (CryptographicException)
        {
            throw new ProviderAuthenticationException(
                "flowStateInvalid",
                "De connectiestate kon niet veilig worden gevalideerd.");
        }
    }

    private async Task ValidateOrganizationAsync(
        string accessToken,
        string expectedTenantId,
        string resultTenantId,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(expectedTenantId, resultTenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderAuthenticationException(
                "wrongTenant",
                "Microsoft heeft een token voor een andere tenant uitgegeven.");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "https://graph.microsoft.com/v1.0/organization?$select=id,displayName");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await httpClientFactory.CreateClient("mcop-graph").SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderAuthenticationException(
                "organizationValidationFailed",
                "De Graphorganisatie kon niet veilig worden gevalideerd.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var organizationId = document.RootElement.GetProperty("value")[0].GetProperty("id").GetString();
        if (!string.Equals(organizationId, expectedTenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderAuthenticationException(
                "wrongTenant",
                "De Graphorganisatie komt niet overeen met de actieve tenant.");
        }
    }

    private IConfidentialClientApplication BuildConfidentialClient(GraphLiveSettings settings)
    {
        if (!File.Exists(settings.ClientSecretFile))
        {
            throw new ProviderAuthenticationException(
                "configurationIncomplete",
                "Het Graph client-credentialbestand ontbreekt.");
        }

        var clientSecret = File.ReadAllText(settings.ClientSecretFile).Trim();
        if (clientSecret.Length < 16)
        {
            throw new ProviderAuthenticationException(
                "configurationIncomplete",
                "Het Graph client credential is niet bruikbaar.");
        }

        return ConfidentialClientApplicationBuilder
            .Create(settings.ClientId)
            .WithAuthority($"https://login.microsoftonline.com/{settings.TenantId}")
            .WithClientSecret(clientSecret)
            .WithRedirectUri(settings.RedirectUri)
            .Build();
    }

    private GraphLiveSettings GetRequiredLiveSettings(Tenant tenant)
    {
        var clientId = configuration["MCOP_GRAPH_PROVIDER_CLIENT_ID"];
        var tenantId = configuration["MCOP_GRAPH_TENANT_ID"];
        var clientSecretFile = configuration["MCOP_GRAPH_PROVIDER_CLIENT_SECRET_FILE"];
        var redirectUri = configuration["MCOP_GRAPH_REDIRECT_URI"] ?? BuildRedirectUri();
        if (!Guid.TryParse(clientId, out _)
            || !Guid.TryParse(tenantId, out _)
            || string.IsNullOrWhiteSpace(clientSecretFile)
            || !Uri.TryCreate(redirectUri, UriKind.Absolute, out var callback)
            || callback.Scheme != Uri.UriSchemeHttps)
        {
            throw new ProviderAuthenticationException(
                "configurationIncomplete",
                "Configureer client ID, tenant ID, HTTPS redirect URI en een client-secretbestand voor live Graph.");
        }

        if (!string.Equals(tenant.ExternalTenantId, tenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderAuthenticationException(
                "wrongTenant",
                "De geconfigureerde Graph tenant komt niet overeen met de actieve platformtenant.");
        }

        return new GraphLiveSettings(clientId, tenantId, Path.GetFullPath(clientSecretFile), redirectUri);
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

        return $"{origin}/api/v1/providers/graph/callback";
    }

    private static string BuildMicrosoftAuthorizationUrl(
        GraphLiveSettings settings,
        string state,
        string challenge,
        IReadOnlyList<string> graphScopes)
    {
        var scopes = new[] { "openid", "profile", "offline_access" }.Concat(graphScopes);
        var query = new Dictionary<string, string>
        {
            ["client_id"] = settings.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = settings.RedirectUri,
            ["response_mode"] = "query",
            ["scope"] = string.Join(' ', scopes),
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["prompt"] = "select_account"
        };
        return $"https://login.microsoftonline.com/{settings.TenantId}/oauth2/v2.0/authorize?{string.Join('&', query.Select(item => $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value)}"))}";
    }

    private static IReadOnlyList<string> ResolveScopes(IReadOnlyList<string> requestedCapabilityGroups)
    {
        var groups = requestedCapabilityGroups.Count == 0
            ? new[] { "identity-read" }
            : requestedCapabilityGroups.Distinct(StringComparer.Ordinal).ToArray();
        var unknown = groups.FirstOrDefault(item => item is not (
            "identity-read"
            or "identity-governance-read"
            or "collaboration-read"
            or "devices-read"
            or "security-operations-read"
            or "devices-operate"
            or "identity-user-write"
            or "identity-group-write"
            or "licensing-read"
            or "licensing-write"));
        if (unknown is not null)
        {
            throw new ProviderAuthenticationException(
                "capabilityGroupUnsupported",
                "De aangevraagde providercapabilitygroep is niet geregistreerd.");
        }

        var scopes = new HashSet<string>(IdentityReadScopes, StringComparer.OrdinalIgnoreCase);
        if (groups.Contains("identity-governance-read", StringComparer.Ordinal))
        {
            scopes.UnionWith(IdentityGovernanceReadScopes);
        }
        if (groups.Contains("collaboration-read", StringComparer.Ordinal))
        {
            scopes.UnionWith(CollaborationReadScopes);
        }
        if (groups.Contains("devices-read", StringComparer.Ordinal)
            || groups.Contains("devices-operate", StringComparer.Ordinal))
        {
            scopes.UnionWith(DeviceReadScopes);
        }
        if (groups.Contains("security-operations-read", StringComparer.Ordinal))
        {
            scopes.UnionWith(SecurityOperationsReadScopes);
        }
        if (groups.Contains("devices-operate", StringComparer.Ordinal))
        {
            scopes.Add("DeviceManagementManagedDevices.PrivilegedOperations.All");
        }
        if (groups.Contains("identity-user-write", StringComparer.Ordinal))
        {
            scopes.UnionWith(
                [
                    "User.Create",
                    "User.EnableDisableAccount.All",
                    "User.ReadUpdate.All",
                    "User.ReadWrite.All",
                    "User.RevokeSessions.All"
                ]);
        }

        if (groups.Contains("identity-group-write", StringComparer.Ordinal))
        {
            scopes.Add("GroupMember.ReadWrite.All");
        }

        if (groups.Contains("licensing-read", StringComparer.Ordinal)
            || groups.Contains("licensing-write", StringComparer.Ordinal))
        {
            scopes.Add("LicenseAssignment.Read.All");
        }

        if (groups.Contains("licensing-write", StringComparer.Ordinal))
        {
            scopes.Add("LicenseAssignment.ReadWrite.All");
        }

        return scopes.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private bool IsMockProfile() =>
        string.Equals(configuration["MCOP_PROFILE"], "mock", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeMsalCode(string? code) => code switch
    {
        "invalid_grant" => "authorizationCodeInvalid",
        "access_denied" => "consentDenied",
        _ => "identityProviderRejected"
    };

    private static string Purpose(Guid connectionId, Guid actorId) =>
        $"graph-auth-flow:{connectionId:D}:{actorId:D}";

    private static string TokenCachePurpose(Guid connectionId, Guid actorId) =>
        $"graph-token-cache:{connectionId:D}:{actorId:D}";

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record GraphTransientState(
        string CodeVerifier,
        IReadOnlyList<string> Scopes,
        string RedirectUri,
        string ExpectedTenantId,
        string ReturnUrl,
        string Scenario);

    private sealed record GraphLiveSettings(
        string ClientId,
        string TenantId,
        string ClientSecretFile,
        string RedirectUri);
}
