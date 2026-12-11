using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Identity.Client;

namespace Mcop.Infrastructure;

public sealed class ExchangeAuthorizationClient(
    IConfiguration configuration,
    ISecretProtector protector,
    McopDbContext database) : IExchangeAuthorizationClient, IExchangeTokenProvider
{
    private const string DelegatedScope = "https://outlook.office365.com/Exchange.Manage";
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
        var transient = new ExchangeTransientState(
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
                "De Exchange-connectieflow hoort niet bij de actieve tenant.");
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
                .AcquireTokenByAuthorizationCode([DelegatedScope], authorizationCode)
                .WithPkceCodeVerifier(transient.CodeVerifier)
                .ExecuteAsync(cancellationToken);
            if (!string.Equals(result.TenantId, settings.TenantId, StringComparison.OrdinalIgnoreCase))
            {
                throw new ProviderAuthenticationException(
                    "wrongTenant",
                    "Microsoft heeft een Exchange-token voor een andere tenant uitgegeven.");
            }

            if (serializedCache is null || serializedCache.Length == 0)
            {
                throw new ProviderAuthenticationException(
                    "tokenCacheUnavailable",
                    "De afzonderlijke Exchange-tokencache kon niet veilig worden opgeslagen.");
            }

            return new ProviderAuthorizationCompletion(
                result.Account.HomeAccountId.Identifier,
                result.Account.Username,
                result.TenantId,
                ["Exchange.Manage"],
                [],
                false,
                result.ExpiresOn,
                protector.Protect(
                    TokenCachePurpose(connection.Id, actor.PlatformUserId),
                    serializedCache),
                protector.CurrentKeyId,
                [
                    "Tenant en Exchange resource-audience zijn server-side gevalideerd.",
                    "Write-capabilities blijven uit totdat Exchange RBAC en cmdletbeschikbaarheid apart zijn gediagnosticeerd."
                ]);
        }
        catch (MsalUiRequiredException)
        {
            throw new ProviderAuthenticationException(
                "reauthenticationRequired",
                "Microsoft vereist opnieuw aanmelden of Exchange-consent.",
                "reauthenticationRequired");
        }
        catch (MsalServiceException exception)
        {
            throw new ProviderAuthenticationException(
                NormalizeMsalCode(exception.ErrorCode),
                "Microsoft heeft de Exchange authorization-code-uitwisseling veilig geweigerd.");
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
                "Mockmode maakt geen Exchange-toegangstoken.");
        }

        var session = context.Session;
        if (session?.EncryptedTokenCache is null || string.IsNullOrWhiteSpace(session.KeyId))
        {
            throw new ProviderAuthenticationException(
                "reauthenticationRequired",
                "De server-side Exchange-tokencache ontbreekt.",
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
                    "Het verbonden Exchange-account ontbreekt in de server-side cache.",
                    "reauthenticationRequired");
            }

            var result = await application
                .AcquireTokenSilent([DelegatedScope], account)
                .ExecuteAsync(cancellationToken);
            if (!string.Equals(result.TenantId, settings.TenantId, StringComparison.OrdinalIgnoreCase))
            {
                throw new ProviderAuthenticationException(
                    "wrongTenant",
                    "Het Exchange-token hoort niet bij de actieve tenant.");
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
                "Microsoft vereist opnieuw aanmelden voor Exchange Online.",
                "reauthenticationRequired");
        }
    }

    private ProviderAuthorizationCompletion CompleteMock(
        ExchangeTransientState transient,
        string authorizationCode)
    {
        var received = Encoding.UTF8.GetBytes(authorizationCode);
        var expected = Encoding.UTF8.GetBytes("mock-success");
        if (received.Length != expected.Length
            || !CryptographicOperations.FixedTimeEquals(received, expected))
        {
            throw new ProviderAuthenticationException(
                "authorizationCodeInvalid",
                "De mock Exchange authorization code is ongeldig of al gebruikt.");
        }

        if (transient.Scenario == "exchange-wrong-tenant")
        {
            throw new ProviderAuthenticationException(
                "wrongTenant",
                "De Exchange-organisatie komt niet overeen met de actieve tenant.");
        }

        if (transient.Scenario == "exchange-expired-token")
        {
            throw new ProviderAuthenticationException(
                "reauthenticationRequired",
                "De Exchange-sessie is verlopen en moet opnieuw worden gestart.",
                "reauthenticationRequired");
        }

        var state = MockTenantSeederExchangeState.ForScenario(transient.Scenario);
        return new ProviderAuthorizationCompletion(
            "mock-alex-admin-exchange",
            "alex.admin@northwind.example",
            transient.ExpectedTenantId,
            state.GrantedPermissions,
            state.DirectoryRoles,
            state.LiveWritesEnabled,
            DateTimeOffset.UtcNow.AddHours(8),
            null,
            null,
            ["Mock Exchange tenant-, resource-, RBAC- en modulecontrole is geslaagd."]);
    }

    private ExchangeTransientState ReadTransient(
        ProviderConnection connection,
        ActorContext actor,
        ProviderAuthFlow flow)
    {
        if (flow.EncryptedTransientState is null || string.IsNullOrWhiteSpace(flow.KeyId))
        {
            throw new ProviderAuthenticationException(
                "flowStateUnavailable",
                "De versleutelde Exchange-connectiestate ontbreekt.");
        }

        try
        {
            var plaintext = protector.Unprotect(
                FlowPurpose(connection.Id, actor.PlatformUserId),
                flow.EncryptedTransientState,
                flow.KeyId);
            return JsonSerializer.Deserialize<ExchangeTransientState>(plaintext, JsonOptions)
                ?? throw new ProviderAuthenticationException(
                    "flowStateInvalid",
                    "De Exchange-connectiestate is ongeldig.");
        }
        catch (CryptographicException)
        {
            throw new ProviderAuthenticationException(
                "flowStateInvalid",
                "De Exchange-connectiestate kon niet veilig worden gevalideerd.");
        }
    }

    private IConfidentialClientApplication BuildConfidentialClient(ExchangeLiveSettings settings)
    {
        if (!File.Exists(settings.ClientSecretFile))
        {
            throw new ProviderAuthenticationException(
                "configurationIncomplete",
                "Het Exchange client-credentialbestand ontbreekt.");
        }

        var secret = File.ReadAllText(settings.ClientSecretFile).Trim();
        if (secret.Length < 16)
        {
            throw new ProviderAuthenticationException(
                "configurationIncomplete",
                "Het Exchange client credential is niet bruikbaar.");
        }

        return ConfidentialClientApplicationBuilder
            .Create(settings.ClientId)
            .WithAuthority($"https://login.microsoftonline.com/{settings.TenantId}")
            .WithClientSecret(secret)
            .WithRedirectUri(settings.RedirectUri)
            .Build();
    }

    private ExchangeLiveSettings GetRequiredLiveSettings(Tenant tenant)
    {
        var clientId = configuration["MCOP_EXCHANGE_PROVIDER_CLIENT_ID"];
        var tenantId = configuration["MCOP_EXCHANGE_TENANT_ID"];
        var secretFile = configuration["MCOP_EXCHANGE_PROVIDER_CLIENT_SECRET_FILE"];
        var redirectUri = configuration["MCOP_EXCHANGE_REDIRECT_URI"] ?? BuildRedirectUri();
        if (!Guid.TryParse(clientId, out _)
            || !Guid.TryParse(tenantId, out _)
            || string.IsNullOrWhiteSpace(secretFile)
            || !Uri.TryCreate(redirectUri, UriKind.Absolute, out var callback)
            || callback.Scheme != Uri.UriSchemeHttps)
        {
            throw new ProviderAuthenticationException(
                "configurationIncomplete",
                "Configureer Exchange client ID, tenant ID, HTTPS redirect URI en een client-secretbestand.");
        }

        if (!string.Equals(tenant.ExternalTenantId, tenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderAuthenticationException(
                "wrongTenant",
                "De geconfigureerde Exchange tenant komt niet overeen met de actieve platformtenant.");
        }

        return new ExchangeLiveSettings(clientId, tenantId, Path.GetFullPath(secretFile), redirectUri);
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

        return $"{origin}/api/v1/providers/exchange/callback";
    }

    private static string BuildAuthorizationUrl(
        ExchangeLiveSettings settings,
        string state,
        string challenge)
    {
        var scopes = string.Join(' ', "openid", "profile", "offline_access", DelegatedScope);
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
        var unknown = groups.FirstOrDefault(item => item is not ("mailbox-read" or "mailbox-write" or "collaboration-read"));
        if (unknown is not null)
        {
            throw new ProviderAuthenticationException(
                "capabilityGroupUnsupported",
                "De aangevraagde Exchange-capabilitygroep is niet geregistreerd.");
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
        $"exchange-auth-flow:{connectionId:D}:{actorId:D}";

    private static string TokenCachePurpose(Guid connectionId, Guid actorId) =>
        $"exchange-token-cache:{connectionId:D}:{actorId:D}";

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record ExchangeTransientState(
        string CodeVerifier,
        string RedirectUri,
        string ExpectedTenantId,
        string ReturnUrl,
        string Scenario);

    private sealed record ExchangeLiveSettings(
        string ClientId,
        string TenantId,
        string ClientSecretFile,
        string RedirectUri);
}

public static class MockTenantSeederExchangeState
{
    public static ProviderObservedState ForScenario(string scenario)
    {
        var missing = scenario == "exchange-missing-permission";
        var permissions = missing
            ? new[] { "Exchange.Manage", "cmdlet:Get-EXOMailbox" }
            : new[]
            {
                "Exchange.Manage",
                "cmdlet:Get-EXOMailbox",
                "cmdlet:Get-EXOMailboxStatistics",
                "cmdlet:Get-EXOMailboxPermission",
                "cmdlet:Get-RecipientPermission",
                "cmdlet:Add-MailboxPermission",
                "cmdlet:Remove-MailboxPermission",
                "cmdlet:Add-RecipientPermission",
                "cmdlet:Remove-RecipientPermission",
                "cmdlet:Set-Mailbox:GrantSendOnBehalfTo",
                "cmdlet:Set-Mailbox:EmailAddresses",
                "cmdlet:Set-Mailbox:Forwarding",
                "cmdlet:Set-MailboxAutoReplyConfiguration",
                "cmdlet:Set-Mailbox:Type",
                "cmdlet:Get-AcceptedDomain",
                "cmdlet:Get-TransportRule",
                "cmdlet:Get-InboundConnector",
                "cmdlet:Get-OutboundConnector",
                "cmdlet:Get-DkimSigningConfig"
            };
        return new ProviderObservedState(
            scenario,
            permissions,
            ["Recipient Management", "View-Only Recipients"],
            ["Exchange Online"],
            !missing);
    }
}
