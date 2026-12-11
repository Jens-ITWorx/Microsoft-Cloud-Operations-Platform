using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Contracts;
using Mcop.Domain;

namespace Mcop.Application;

public sealed class M2PlatformService(
    IMcopStore coreStore,
    IProviderFoundationStore providerStore,
    IInventoryRunStore inventoryStore,
    IProviderRegistry registry,
    IGraphAuthorizationClient graphAuthorization,
    IExchangeAuthorizationClient exchangeAuthorization,
    IAzureAuthorizationClient azureAuthorization,
    ICapabilityRefreshService capabilityRefresh,
    IActorContextAccessor actorAccessor,
    IClock clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<ProviderHealthDto>> ListProvidersAsync(
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var connections = await providerStore.ListProviderConnectionsAsync(
            session.Tenant.Id,
            cancellationToken);
        var results = new List<ProviderHealthDto>(registry.Definitions.Count);

        foreach (var definition in registry.Definitions.Where(definition =>
                     TenantGrantAuthorization.AllowsProvider(session, definition.Code)))
        {
            var connection = connections.SingleOrDefault(
                item => item.ProviderCode == definition.Code);
            var latestRun = await inventoryStore.GetLatestSyncRunAsync(
                session.Tenant.Id,
                definition.Code,
                cancellationToken);
            results.Add(MapProviderHealth(definition, connection, latestRun, session.Capabilities));
        }

        return results;
    }

    public async Task<ProviderHealthDto> GetProviderAsync(
        string providerCode,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(providerCode);
        var providers = await ListProvidersAsync(cancellationToken);
        return providers.SingleOrDefault(item => item.Provider == normalized)
            ?? throw Problem(404, "provider.notFound", "Provider niet gevonden", "De provider bestaat niet binnen de actieve tenantscope.");
    }

    public async Task<AuthFlowReferenceDto> ConnectProviderAsync(
        string providerCode,
        ProviderConnectRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(providerCode);
        if (normalized is not (
            McopConstants.GraphProviderCode
            or McopConstants.ExchangeProviderCode
            or McopConstants.AzureProviderCode))
        {
            throw Problem(
                409,
                "provider.connectUnsupported",
                "Connectie niet beschikbaar",
                "Alleen Microsoft Graph, Exchange Online en Azure ondersteunen een interactieve delegated connectie.");
        }

        if (request.AuthMode is not null
            && !string.Equals(request.AuthMode, "delegated", StringComparison.Ordinal))
        {
            throw Problem(
                400,
                "provider.authModeUnsupported",
                "Authmode niet ondersteund",
                "Providerconnecties gebruiken uitsluitend een expliciete delegated identity; er is geen application-identityfallback.");
        }

        var actor = actorAccessor.Current;
        EnsureProviderConfigurator(actor);
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.RequireProvider(session, normalized, "execute");
        var connection = await GetRequiredConnectionAsync(
            session.Tenant.Id,
            normalized,
            cancellationToken);
        var returnUrl = NormalizeReturnUrl(request.ReturnUrl);
        var displayName = ProviderDisplayName(normalized);
        ProviderAuthorizationStart start;
        try
        {
            start = normalized switch
            {
                McopConstants.GraphProviderCode => await graphAuthorization.StartAsync(
                    session.Tenant,
                    actor,
                    connection,
                    request.RequestedCapabilityGroups ?? ["identity-read"],
                    returnUrl,
                    cancellationToken),
                McopConstants.ExchangeProviderCode => await exchangeAuthorization.StartAsync(
                    session.Tenant,
                    actor,
                    connection,
                    request.RequestedCapabilityGroups ?? ["mailbox-read"],
                    returnUrl,
                    cancellationToken),
                _ => await azureAuthorization.StartAsync(
                    session.Tenant,
                    actor,
                    connection,
                    request.RequestedCapabilityGroups ?? ["resource-read"],
                    returnUrl,
                    cancellationToken)
            };
        }
        catch (ProviderAuthenticationException exception)
        {
            throw Problem(
                409,
                $"provider.{exception.Code}",
                $"{displayName}-connectie geweigerd",
                exception.SafeMessage);
        }

        var flow = new ProviderAuthFlow
        {
            Id = Guid.NewGuid(),
            ProviderConnectionId = connection.Id,
            ActorId = actor.PlatformUserId,
            FlowType = start.FlowType,
            StateHash = HashState(start.State),
            EncryptedTransientState = start.EncryptedTransientState,
            KeyId = start.KeyId,
            Status = "pending",
            RedirectPath = returnUrl,
            CreatedAt = clock.UtcNow,
            ExpiresAt = start.ExpiresAt
        };
        var health = SerializeHealth([$"De delegated {displayName}-connectie wacht op een geldige callback."]);
        var update = ConnectionUpdate(
            connection,
            "delegated",
            "connecting",
            connection.ConfigurationJson,
            health,
            clock.UtcNow,
            connection.LastSuccessAt);
        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "ProviderConnectionStarted",
            "platform.providerConnection",
            connection.Id.ToString("D"),
            correlationId,
            $"{displayName} delegated connectie gestart.",
            new { provider = normalized, authMode = "delegated", flowId = flow.Id });
        await providerStore.StartProviderAuthFlowAsync(
            session.Tenant.Id,
            connection.Id,
            flow,
            update,
            audit,
            cancellationToken);

        return new AuthFlowReferenceDto(flow.Id, flow.Status, start.AuthorizationUrl, flow.ExpiresAt);
    }

    public async Task<string> CompleteProviderConnectionAsync(
        string providerCode,
        string state,
        string? authorizationCode,
        string? providerError,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(state) || state.Length > 512)
        {
            throw Problem(400, "provider.stateInvalid", "Ongeldige state", "De providercallback bevat geen geldige state.");
        }

        var normalized = NormalizeProvider(providerCode);
        if (normalized is not (
            McopConstants.GraphProviderCode
            or McopConstants.ExchangeProviderCode
            or McopConstants.AzureProviderCode))
        {
            throw Problem(
                409,
                "provider.callbackUnsupported",
                "Callback niet beschikbaar",
                "Deze provider heeft geen delegated callback.");
        }

        var actor = actorAccessor.Current;
        EnsureProviderConfigurator(actor);
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.RequireProvider(session, normalized, "execute");
        var flow = await providerStore.GetProviderAuthFlowByStateHashAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            HashState(state),
            cancellationToken)
            ?? throw Problem(
                400,
                "provider.stateInvalid",
                "Ongeldige state",
                "De callback hoort niet bij een actieve connectie voor deze actor en tenant.");
        var connection = await GetRequiredConnectionAsync(
            session.Tenant.Id,
            normalized,
            cancellationToken);

        if (flow.ProviderConnectionId != connection.Id
            || flow.Status != "pending"
            || flow.ExpiresAt <= clock.UtcNow)
        {
            throw Problem(
                409,
                "provider.flowExpired",
                "Connectieflow niet actief",
                "Start een nieuwe providerconnectieflow.");
        }

        if (!string.IsNullOrWhiteSpace(providerError) || string.IsNullOrWhiteSpace(authorizationCode))
        {
            await PersistFailedFlowAsync(
                session,
                actor,
                connection,
                flow,
                "providerConsentDenied",
                "De Microsoftconnectie is niet voltooid; start opnieuw en controleer consent.",
                "unavailable",
                correlationId,
                cancellationToken);
            throw Problem(
                409,
                "provider.consentDenied",
                "Connectie niet voltooid",
                "De Microsoftconnectie is niet voltooid; start opnieuw en controleer consent.");
        }

        try
        {
            var completion = normalized switch
            {
                McopConstants.GraphProviderCode => await graphAuthorization.CompleteAsync(
                    session.Tenant,
                    actor,
                    connection,
                    flow,
                    authorizationCode,
                    cancellationToken),
                McopConstants.ExchangeProviderCode => await exchangeAuthorization.CompleteAsync(
                    session.Tenant,
                    actor,
                    connection,
                    flow,
                    authorizationCode,
                    cancellationToken),
                _ => await azureAuthorization.CompleteAsync(
                    session.Tenant,
                    actor,
                    connection,
                    flow,
                    authorizationCode,
                    cancellationToken)
            };
            var previous = CapabilityRefreshService.ParseObservedState(connection.ConfigurationJson);
            var observed = previous with
            {
                GrantedPermissions = completion.GrantedScopes,
                DirectoryRoles = completion.ObservedRoles,
                LiveWritesEnabled = completion.LiveWritesEnabled
            };
            var now = clock.UtcNow;
            flow.Status = "completed";
            flow.CompletedAt = now;
            flow.EncryptedTransientState = null;
            flow.KeyId = null;
            var providerSession = new ProviderSessionRecord
            {
                Id = DeterministicGuid.Create(
                    $"mcop:provider-session:{connection.Id:D}:{actor.PlatformUserId:D}:{ProviderAudience(normalized)}"),
                ProviderConnectionId = connection.Id,
                ActorId = actor.PlatformUserId,
                AccountSubject = completion.AccountSubject,
                CredentialReference = completion.AccountUsername,
                ResourceAudience = ProviderAudience(normalized),
                GrantedScopesJson = JsonSerializer.Serialize(completion.GrantedScopes, JsonOptions),
                ObservedRolesJson = JsonSerializer.Serialize(completion.ObservedRoles, JsonOptions),
                EncryptedTokenCache = completion.EncryptedTokenCache,
                KeyId = completion.KeyId,
                Status = "active",
                ExpiresAt = completion.ExpiresAt,
                LastUsedAt = now,
                CreatedAt = now,
                UpdatedAt = now
            };
            var update = ConnectionUpdate(
                connection,
                "delegated",
                "connected",
                JsonSerializer.Serialize(observed, JsonOptions),
                SerializeHealth(completion.Diagnostics),
                now,
                now);
            var audit = CreateAudit(
                session.Tenant.Id,
                actor.PlatformUserId,
                "ProviderConnected",
                "platform.providerConnection",
                connection.Id.ToString("D"),
                correlationId,
                $"{ProviderDisplayName(normalized)} delegated connectie voltooid.",
                new
                {
                    provider = connection.ProviderCode,
                    authMode = "delegated",
                    grantedPermissions = completion.GrantedScopes,
                    expiresAt = completion.ExpiresAt
                });
            await providerStore.CompleteProviderAuthFlowAsync(
                session.Tenant.Id,
                connection.Id,
                flow,
                providerSession,
                update,
                audit,
                cancellationToken);
            await capabilityRefresh.RefreshAsync(
                session.Tenant.Id,
                actor.PlatformUserId,
                actor.Roles,
                session.Tenant.Mode,
                cancellationToken);
            return flow.RedirectPath ?? "/settings/providers";
        }
        catch (ProviderAuthenticationException exception)
        {
            await PersistFailedFlowAsync(
                session,
                actor,
                connection,
                flow,
                exception.Code,
                exception.SafeMessage,
                exception.ConnectionStatus,
                correlationId,
                cancellationToken);
            throw Problem(
                409,
                $"provider.{exception.Code}",
                $"{ProviderDisplayName(normalized)}-connectie geweigerd",
                exception.SafeMessage);
        }
    }

    public async Task<OperationReferenceDto> DisconnectProviderAsync(
        string providerCode,
        string reason,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(providerCode);
        if (normalized is not (
            McopConstants.GraphProviderCode
            or McopConstants.ExchangeProviderCode
            or McopConstants.AzureProviderCode))
        {
            throw Problem(409, "provider.disconnectUnsupported", "Disconnect niet beschikbaar", "Deze provider heeft geen delegated sessie.");
        }

        var actor = actorAccessor.Current;
        EnsureProviderConfigurator(actor);
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.RequireProvider(session, normalized, "execute");
        var connection = await GetRequiredConnectionAsync(session.Tenant.Id, normalized, cancellationToken);
        var observed = CapabilityRefreshService.ParseObservedState(connection.ConfigurationJson) with
        {
            GrantedPermissions = [],
            DirectoryRoles = [],
            LiveWritesEnabled = false
        };
        var now = clock.UtcNow;
        var update = ConnectionUpdate(
            connection,
            connection.AuthMode,
            "disabled",
            JsonSerializer.Serialize(observed, JsonOptions),
            SerializeHealth([$"Lokale {ProviderDisplayName(normalized)}-tokencache verwijderd; opnieuw verbinden is vereist."]),
            now,
            connection.LastSuccessAt);
        var operationId = Guid.NewGuid();
        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "ProviderDisconnected",
            "platform.providerConnection",
            connection.Id.ToString("D"),
            correlationId,
            $"Lokale {ProviderDisplayName(normalized)}-sessie verwijderd.",
            new { provider = normalized, operationId, reason = Limit(reason, 500) });
        await providerStore.DisconnectProviderAsync(
            session.Tenant.Id,
            connection.Id,
            actor.PlatformUserId,
            update,
            audit,
            cancellationToken);
        await capabilityRefresh.RefreshAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            actor.Roles,
            session.Tenant.Mode,
            cancellationToken);
        return new OperationReferenceDto(operationId, $"/api/v1/providers/{normalized}", correlationId);
    }

    public async Task<OperationReferenceDto> DiagnoseProviderAsync(
        string providerCode,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeProvider(providerCode);
        var actor = actorAccessor.Current;
        EnsureProviderConfigurator(actor);
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.RequireProvider(session, normalized, "read");
        var connection = await GetRequiredConnectionAsync(session.Tenant.Id, normalized, cancellationToken);
        var providerSession = await providerStore.GetProviderSessionAsync(
            session.Tenant.Id,
            connection.Id,
            actor.PlatformUserId,
            cancellationToken);
        var adapter = registry.GetRequired(normalized);
        var result = await adapter.DiagnoseAsync(
            new ProviderAdapterContext(
                session.Tenant.Id,
                actor.PlatformUserId,
                session.Tenant.ExternalTenantId,
                connection,
                providerSession),
            cancellationToken);
        var update = ConnectionUpdate(
            connection,
            connection.AuthMode,
            result.Status,
            JsonSerializer.Serialize(result.ObservedState, JsonOptions),
            SerializeHealth(result.Diagnostics),
            result.CheckedAt,
            result.Status == "connected" ? result.CheckedAt : connection.LastSuccessAt,
            result.Version);
        var operationId = Guid.NewGuid();
        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "ProviderDiagnosed",
            "platform.providerConnection",
            connection.Id.ToString("D"),
            correlationId,
            "Providerdiagnose voltooid.",
            new { provider = normalized, operationId, status = result.Status, diagnostics = result.Diagnostics });
        await providerStore.UpdateProviderConnectionAsync(
            session.Tenant.Id,
            connection.Id,
            update,
            audit,
            cancellationToken);
        await capabilityRefresh.RefreshAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            actor.Roles,
            session.Tenant.Mode,
            cancellationToken);
        return new OperationReferenceDto(operationId, $"/api/v1/providers/{normalized}", correlationId);
    }

    public async Task<IReadOnlyList<CapabilityDto>> ListCapabilitiesAsync(
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        return session.Capabilities.Select(MapCapability).ToArray();
    }

    public async Task<OperationReferenceDto> RefreshCapabilitiesAsync(
        string correlationId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "configuration", "execute");
        await capabilityRefresh.RefreshAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            actor.Roles,
            session.Tenant.Mode,
            cancellationToken);
        var operationId = Guid.NewGuid();
        return new OperationReferenceDto(operationId, "/api/v1/capabilities", correlationId);
    }

    public async Task<OperationReferenceDto> StartSyncRunAsync(
        SyncRunRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var providerCode = NormalizeProvider(request.Provider);
        var adapter = registry.GetRequired(providerCode);
        if (!adapter.Definition.SupportsInventory)
        {
            throw Problem(
                409,
                "inventory.providerUnsupported",
                "Inventaris niet beschikbaar",
                "Deze provider heeft in M2 nog geen inventorycollector.");
        }

        if (request.Mode is not ("full" or "delta" or "scoped"))
        {
            throw Problem(400, "inventory.modeInvalid", "Ongeldige syncmodus", "Gebruik full, delta of scoped.");
        }

        var scope = string.IsNullOrWhiteSpace(request.Scope)
            ? McopConstants.DefaultInventoryScope
            : request.Scope.Trim().ToLowerInvariant();
        if (scope.Length > 128 || scope.Any(character => !char.IsLetterOrDigit(character) && character is not ('-' or '.')))
        {
            throw Problem(400, "inventory.scopeInvalid", "Ongeldige scope", "Gebruik een bekende, veilige inventoryscope.");
        }

        var actor = actorAccessor.Current;
        EnsureInventoryAdministrator(actor);
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.RequireProvider(session, providerCode, "read");
        var connection = await GetRequiredConnectionAsync(
            session.Tenant.Id,
            providerCode,
            cancellationToken);
        if (connection.Status is "notConfigured" or "disabled" or "reauthenticationRequired")
        {
            throw Problem(
                409,
                "inventory.providerNotReady",
                "Provider niet gereed",
                "Verbind of herstel de provider voordat een inventoryrun wordt gestart.");
        }
        var active = await inventoryStore.FindActiveSyncRunAsync(
            session.Tenant.Id,
            providerCode,
            scope,
            cancellationToken);
        if (active is not null)
        {
            throw Problem(
                409,
                "inventory.syncConflict",
                "Sync al actief",
                "Er is al een queued of running sync voor deze tenant, provider en scope.",
                new Dictionary<string, object?> { ["activeRunId"] = active.Id });
        }

        var now = clock.UtcNow;
        var run = new InventorySyncRun
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ProviderCode = providerCode,
            Scope = scope,
            Mode = request.Mode,
            Status = "queued",
            RequestedBy = actor.PlatformUserId,
            StartedAt = now,
            CountsJson = "{}",
            ErrorsJson = "[]",
            CorrelationId = correlationId,
            Attempt = 0
        };
        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "InventoryStarted",
            "inventory.syncRun",
            run.Id.ToString("D"),
            correlationId,
            "Inventarisrun queued.",
            new { provider = providerCode, mode = request.Mode, scope });
        await inventoryStore.AddSyncRunAsync(run, audit, cancellationToken);
        return new OperationReferenceDto(run.Id, $"/api/v1/sync-runs/{run.Id:D}", correlationId);
    }

    public async Task<SyncRunDto> GetSyncRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var run = await inventoryStore.GetSyncRunAsync(session.Tenant.Id, runId, cancellationToken)
            ?? throw Problem(404, "inventory.runNotFound", "Sync niet gevonden", "De sync bestaat niet binnen de actieve tenant.");
        if (!TenantGrantAuthorization.AllowsProvider(session, run.ProviderCode))
        {
            throw Problem(404, "inventory.runNotFound", "Sync niet gevonden", "De sync bestaat niet binnen de actieve tenant.");
        }
        return MapSyncRun(run);
    }

    public async Task<OperationReferenceDto> CancelSyncRunAsync(
        Guid runId,
        string reason,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        EnsureInventoryAdministrator(actor);
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var run = await inventoryStore.GetSyncRunAsync(session.Tenant.Id, runId, cancellationToken)
            ?? throw Problem(404, "inventory.runNotFound", "Sync niet gevonden", "De sync bestaat niet binnen de actieve tenant.");
        TenantGrantAuthorization.RequireProvider(session, run.ProviderCode, "read");
        if (run.Status is not ("queued" or "running" or "cancelRequested"))
        {
            throw Problem(409, "inventory.notCancellable", "Sync niet annuleerbaar", "Alleen een actieve sync kan worden geannuleerd.");
        }

        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "InventoryCancellationRequested",
            "inventory.syncRun",
            run.Id.ToString("D"),
            correlationId,
            "Annulering van inventarisrun aangevraagd.",
            new { runId, reason = Limit(reason, 500) });
        await inventoryStore.RequestSyncRunCancellationAsync(
            session.Tenant.Id,
            run.Id,
            clock.UtcNow,
            audit,
            cancellationToken);
        return new OperationReferenceDto(run.Id, $"/api/v1/sync-runs/{run.Id:D}", correlationId);
    }

    public async Task<OperationReferenceDto> RetrySyncRunAsync(
        Guid runId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        EnsureInventoryAdministrator(actor);
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        var previous = await inventoryStore.GetSyncRunAsync(session.Tenant.Id, runId, cancellationToken)
            ?? throw Problem(404, "inventory.runNotFound", "Sync niet gevonden", "De sync bestaat niet binnen de actieve tenant.");
        TenantGrantAuthorization.RequireProvider(session, previous.ProviderCode, "read");
        if (previous.Status is not ("failed" or "partiallySucceeded" or "cancelled"))
        {
            throw Problem(409, "inventory.notRetryable", "Sync niet retrybaar", "Alleen failed, partial of cancelled runs kunnen opnieuw worden gestart.");
        }

        var active = await inventoryStore.FindActiveSyncRunAsync(
            session.Tenant.Id,
            previous.ProviderCode,
            previous.Scope,
            cancellationToken);
        if (active is not null)
        {
            throw Problem(409, "inventory.syncConflict", "Sync al actief", "Er is al een actieve sync voor deze scope.");
        }

        var now = clock.UtcNow;
        var retry = new InventorySyncRun
        {
            Id = Guid.NewGuid(),
            TenantId = session.Tenant.Id,
            ProviderCode = previous.ProviderCode,
            Scope = previous.Scope,
            Mode = previous.Mode,
            Status = "queued",
            RequestedBy = actor.PlatformUserId,
            StartedAt = now,
            CountsJson = "{}",
            ErrorsJson = "[]",
            CorrelationId = correlationId,
            Attempt = 0,
            RetryOfRunId = previous.Id
        };
        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "InventoryRetryQueued",
            "inventory.syncRun",
            retry.Id.ToString("D"),
            correlationId,
            "Retry van inventarisrun queued.",
            new { retryOfRunId = previous.Id, retryRunId = retry.Id });
        await inventoryStore.AddSyncRunAsync(retry, audit, cancellationToken);
        return new OperationReferenceDto(retry.Id, $"/api/v1/sync-runs/{retry.Id:D}", correlationId);
    }

    private async Task PersistFailedFlowAsync(
        SessionData session,
        ActorContext actor,
        ProviderConnection connection,
        ProviderAuthFlow flow,
        string code,
        string safeMessage,
        string status,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        flow.Status = "failed";
        flow.CompletedAt = now;
        flow.EncryptedTransientState = null;
        flow.KeyId = null;
        var update = ConnectionUpdate(
            connection,
            connection.AuthMode,
            status,
            connection.ConfigurationJson,
            SerializeHealth([$"{code}: {safeMessage}"]),
            now,
            connection.LastSuccessAt);
        var audit = CreateAudit(
            session.Tenant.Id,
            actor.PlatformUserId,
            "ProviderConnectionFailed",
            "platform.providerConnection",
            connection.Id.ToString("D"),
            correlationId,
            $"{ProviderDisplayName(connection.ProviderCode)}-connectie veilig afgewezen.",
            new { provider = connection.ProviderCode, code });
        await providerStore.FailProviderAuthFlowAsync(
            session.Tenant.Id,
            connection.Id,
            flow,
            update,
            audit,
            cancellationToken);
        await capabilityRefresh.RefreshAsync(
            session.Tenant.Id,
            actor.PlatformUserId,
            actor.Roles,
            session.Tenant.Mode,
            cancellationToken);
    }

    private async Task<ProviderConnection> GetRequiredConnectionAsync(
        Guid tenantId,
        string providerCode,
        CancellationToken cancellationToken) =>
        await providerStore.GetProviderConnectionAsync(tenantId, providerCode, cancellationToken)
        ?? throw Problem(
            404,
            "provider.notFound",
            "Provider niet gevonden",
            "De provider is niet geregistreerd voor deze tenant.");

    private string NormalizeProvider(string providerCode)
    {
        var normalized = providerCode.Trim().ToLowerInvariant();
        _ = registry.GetRequired(normalized);
        return normalized;
    }

    private static string ProviderAudience(string providerCode) =>
        providerCode switch
        {
            McopConstants.ExchangeProviderCode => McopConstants.ExchangeAudience,
            McopConstants.AzureProviderCode => McopConstants.AzureAudience,
            _ => McopConstants.GraphAudience
        };

    private static string ProviderDisplayName(string providerCode) =>
        providerCode switch
        {
            McopConstants.MockProviderCode => "Mock",
            McopConstants.ExchangeProviderCode => "Exchange Online",
            McopConstants.AzureProviderCode => "Azure",
            McopConstants.HybridAdProviderCode => "Hybrid Active Directory",
            _ => "Microsoft Graph"
        };

    private static string NormalizeReturnUrl(string? returnUrl)
    {
        var value = string.IsNullOrWhiteSpace(returnUrl) ? "/settings/providers" : returnUrl.Trim();
        if (!value.StartsWith("/", StringComparison.Ordinal)
            || value.StartsWith("//", StringComparison.Ordinal)
            || value.Contains('\r')
            || value.Contains('\n'))
        {
            throw Problem(400, "provider.returnUrlInvalid", "Ongeldige return URL", "Gebruik een relatief platformpad.");
        }

        return value;
    }

    private static ProviderConnectionUpdate ConnectionUpdate(
        ProviderConnection connection,
        string authMode,
        string status,
        string configurationJson,
        string healthJson,
        DateTimeOffset? lastHealthAt,
        DateTimeOffset? lastSuccessAt,
        string? version = null) =>
        new(
            authMode,
            status,
            configurationJson,
            healthJson,
            JsonSerializer.Serialize(
                new Dictionary<string, string>
                {
                    ["provider"] = version ?? ReadVersion(connection.ModuleOrApiVersionsJson)
                },
                JsonOptions),
            lastHealthAt,
            lastSuccessAt,
            lastHealthAt ?? DateTimeOffset.UtcNow);

    private ProviderHealthDto MapProviderHealth(
        ProviderDefinition definition,
        ProviderConnection? connection,
        InventorySyncRun? latestRun,
        IReadOnlyList<CapabilityEvidence> capabilities)
    {
        var matchingCapabilities = capabilities.Where(item => item.Provider == definition.Code).ToArray();
        var summary = matchingCapabilities
            .GroupBy(item => item.Availability, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        if (connection is null)
        {
            return new ProviderHealthDto(
                definition.Code,
                "notConfigured",
                "none",
                clock.UtcNow,
                null,
                definition.Version,
                summary,
                ["Providerregistry is geladen, maar de tenantverbinding ontbreekt."]);
        }

        return new ProviderHealthDto(
            definition.Code,
            connection.Status,
            connection.AuthMode,
            connection.LastHealthAt ?? connection.UpdatedAt,
            latestRun?.CompletedAt,
            ReadVersion(connection.ModuleOrApiVersionsJson, definition.Version),
            summary,
            DeserializeHealth(connection.HealthJson));
    }

    private static SyncRunDto MapSyncRun(InventorySyncRun run)
    {
        var counts = Deserialize<Dictionary<string, int>>(run.CountsJson) ?? [];
        var errors = Deserialize<NormalizedProviderError[]>(run.ErrorsJson) ?? [];
        var freshnessState = run.Status switch
        {
            "succeeded" => "recent",
            "partiallySucceeded" => "stale",
            "failed" or "cancelled" => "unknown",
            _ => "refreshing"
        };
        return new SyncRunDto(
            run.Id,
            run.ProviderCode,
            run.Mode,
            run.Status,
            run.Scope,
            counts,
            errors.Select(item => new NormalizedErrorDto(
                item.Category,
                item.Code,
                item.SafeMessage,
                item.Retryable,
                item.RetryAfterSeconds,
                item.ProviderCode,
                item.TechnicalReference)).ToArray(),
            run.Attempt,
            run.RetryOfRunId,
            run.StartedAt,
            run.CompletedAt,
            new FreshnessDto(freshnessState, run.CompletedAt, run.CompletedAt?.AddMinutes(30), run.ProviderCode),
            run.CorrelationId);
    }

    private static CapabilityDto MapCapability(CapabilityEvidence capability) =>
        new(
            capability.Code,
            capability.Provider,
            capability.Availability,
            capability.ReasonCode,
            capability.Explanation,
            Deserialize<string[]>(capability.RequiredConditionsJson) ?? [],
            capability.CheckedAt,
            capability.ValidUntil);

    private static string SerializeHealth(IReadOnlyList<string> diagnostics) =>
        JsonSerializer.Serialize(new ProviderHealthState(diagnostics), JsonOptions);

    private static IReadOnlyList<string> DeserializeHealth(string json) =>
        Deserialize<ProviderHealthState>(json)?.Diagnostics ?? [];

    private static string ReadVersion(string json, string fallback = "unknown") =>
        Deserialize<Dictionary<string, string>>(json)?.GetValueOrDefault("provider") ?? fallback;

    private static T? Deserialize<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string HashState(string state) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state))).ToLowerInvariant();

    private static string Limit(string value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? "Niet opgegeven." : value.Trim()[..Math.Min(value.Trim().Length, maxLength)];

    private static void EnsureProviderConfigurator(ActorContext actor)
    {
        if (string.Equals(actor.AuthenticationMethod, "demo", StringComparison.OrdinalIgnoreCase))
        {
            throw Problem(
                403,
                "demo.readOnly",
                "Demo is alleen-lezen",
                "Een demosessie kan geen providerconnectie starten, voltooien, diagnosticeren of verwijderen.");
        }

        if (!actor.Roles.Contains(McopConstants.PlatformAdministratorRole, StringComparer.Ordinal))
        {
            throw Problem(
                403,
                "authorization.providerConfigureRequired",
                "Platform Administrator vereist",
                "De lokale capability provider.configure vereist de expliciete Platform Administrator-platformrol.");
        }
    }

    private static void EnsureInventoryAdministrator(ActorContext actor)
    {
        if (!actor.Roles.Contains(McopConstants.CloudAdministratorRole, StringComparer.Ordinal))
        {
            throw Problem(403, "authorization.role", "Onvoldoende rechten", "Cloud Administrator is vereist.");
        }
    }

    private static AuditEvent CreateAudit(
        Guid tenantId,
        Guid? actorId,
        string eventType,
        string targetType,
        string targetId,
        string correlationId,
        string summary,
        object payload)
    {
        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        return new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = actorId,
            OccurredAt = DateTimeOffset.UtcNow,
            EventType = eventType,
            TargetType = targetType,
            TargetId = targetId,
            CorrelationId = correlationId,
            Classification = "internal",
            Summary = summary,
            PayloadJson = payloadJson,
            PayloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson))).ToLowerInvariant()
        };
    }

    private static McopProblemException Problem(
        int status,
        string code,
        string title,
        string detail,
        IReadOnlyDictionary<string, object?>? extensions = null) =>
        new(status, code, title, detail, extensions);

    private sealed record ProviderHealthState(IReadOnlyList<string> Diagnostics);
}
