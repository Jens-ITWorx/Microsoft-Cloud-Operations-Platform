using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public sealed class MockExchangeProviderAdapter(McopDbContext database) : IExchangeProviderAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public ProviderDefinition Definition { get; } = new(
        McopConstants.ExchangeProviderCode,
        "Exchange Online",
        "ExchangeOnlineManagement/3.10.0-mock",
        true,
        true,
        false);

    public Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var observed = CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson);
        var (status, diagnostics) = observed.Scenario switch
        {
            "exchange-expired-token" => (
                "reauthenticationRequired",
                new[] { "De afzonderlijke delegated Exchange-sessie is verlopen." }),
            "exchange-wrong-tenant" => (
                "unavailable",
                new[] { "De Exchange-organisatie hoort niet bij de actieve tenant." }),
            "exchange-unavailable" => (
                "unavailable",
                new[] { "Exchange Online is niet bereikbaar; gecachete mailboxreads blijven beschikbaar." }),
            "exchange-throttling" => (
                "degraded",
                new[] { "Exchange simuleert throttling; writes zijn fail-closed." }),
            "exchange-missing-permission" => (
                "connected",
                new[] { "De login is geldig, maar meerdere mailboxcmdlets ontbreken door Exchange RBAC." }),
            _ => (
                "connected",
                new[] { "Exchange-tokenresource, tenantbinding, moduleversie en allowlisted cmdlets zijn gevalideerd." })
        };
        return Task.FromResult(new ProviderDiagnosticResult(
            status,
            Definition.Version,
            observed with { LiveWritesEnabled = status == "connected" && observed.LiveWritesEnabled },
            diagnostics,
            DateTimeOffset.UtcNow));
    }

    public async Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (McopConstants.ExchangeCollaborationInventoryScopes.Contains(request.Scope))
        {
            return GetCollaborationInventoryPage(context, request);
        }

        if (request.Scope != McopConstants.MailboxInventoryScope)
        {
            return Error("mailboxScopeInvalid", "De Exchangeprovider accepteert uitsluitend scope mailboxes.");
        }

        var scenario = CapabilityRefreshService.ParseObservedState(
            context.Connection.ConfigurationJson).Scenario;
        if (scenario == "exchange-expired-token")
        {
            return Error("tokenExpired", "De delegated Exchange-sessie is verlopen.");
        }

        if (scenario == "exchange-wrong-tenant")
        {
            return Error("wrongTenant", "De Exchange-organisatie hoort bij een andere tenant.");
        }

        if (scenario == "exchange-unavailable")
        {
            return Error("providerUnavailable", "Exchange Online is tijdelijk niet beschikbaar.", true, 1);
        }

        if (scenario == "exchange-throttling" && request.Attempt < 2)
        {
            return Error("TooManyRequests", "Exchange Online vraagt om begrensd later opnieuw proberen.", true, 0);
        }

        if (scenario == "exchange-partial-sync" && request.Continuation == "exchange:25")
        {
            return Error("partialPageFailure", "De tweede mailboxpagina kon niet worden gelezen.");
        }

        if (scenario == "exchange-invalid-delta"
            && request.Mode == "delta"
            && request.Cursor is not null
            && request.Continuation is null)
        {
            return new ProviderInventoryPage(
                [],
                null,
                null,
                new NormalizedProviderError(
                    "provider",
                    "syncStateNotFound",
                    "De Exchange pollingstate is ongeldig; een gecontroleerde full sync is vereist.",
                    false,
                    null,
                    McopConstants.ExchangeProviderCode,
                    null),
                true,
                true);
        }

        var offset = ParseContinuation(request.Continuation);
        var page = await database.MockProviderMailboxes.AsNoTracking()
            .Where(item => item.TenantId == context.TenantId)
            .OrderBy(item => item.ExternalId)
            .Skip(offset)
            .Take(26)
            .ToListAsync(cancellationToken);
        var hasMore = page.Count > 25;
        var items = page.Take(25).Select(MapMailbox).ToArray();
        return new ProviderInventoryPage(
            items,
            hasMore ? $"exchange:{offset + 25}" : null,
            hasMore ? null : $"exchange-full:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
            null,
            false,
            !hasMore);
    }

    private static ProviderInventoryPage GetCollaborationInventoryPage(
        ProviderAdapterContext context,
        ProviderInventoryRequest request)
    {
        if (request.Mode == "delta")
        {
            return Error(
                "inventory.deltaUnsupported",
                "Exchange Collaborationmetadata gebruikt een volledige polling-reconciliation.");
        }

        var scenario = CapabilityRefreshService.ParseObservedState(
            context.Connection.ConfigurationJson).Scenario;
        if (scenario == "exchange-expired-token")
        {
            return Error("tokenExpired", "De delegated Exchange-sessie is verlopen.");
        }
        if (scenario == "exchange-wrong-tenant")
        {
            return Error("wrongTenant", "De Exchange-organisatie hoort bij een andere tenant.");
        }
        if (scenario == "exchange-unavailable")
        {
            return Error("providerUnavailable", "Exchange Online is tijdelijk niet beschikbaar.", true, 1);
        }
        if (scenario == "exchange-missing-permission")
        {
            return Error(
                "missingPermission",
                "Exchange RBAC staat niet alle allowlisted Collaboration-readcmdlets toe.");
        }
        if (scenario == "exchange-throttling" && request.Attempt < 2)
        {
            return Error("TooManyRequests", "Exchange Online vraagt om begrensd later opnieuw proberen.", true, 0);
        }
        if (scenario == "exchange-partial-sync"
            && request.Continuation is not null)
        {
            return Error(
                "partialPageFailure",
                "De tweede Exchange Collaborationpagina kon niet worden gelezen.");
        }

        var all = CollaborationFixtures(request.Scope);
        var offset = request.Continuation is null
            ? 0
            : request.Continuation == "exchange-collaboration:2"
                ? 2
                : throw new InvalidOperationException("Invalid Exchange Collaboration continuation.");
        var pageSize = scenario == "exchange-partial-sync" ? 2 : 100;
        var items = all.Skip(offset).Take(pageSize).ToArray();
        var next = offset + items.Length < all.Count
            ? $"exchange-collaboration:{offset + items.Length}"
            : null;
        return new ProviderInventoryPage(items, next, null, null, false, next is null);
    }

    private static IReadOnlyList<ProviderInventoryObject> CollaborationFixtures(string scope) =>
        scope switch
        {
            McopConstants.ExchangeMailFlowInventoryScope =>
            [
                CollaborationObject(
                    "northwind.example",
                    "exchange.acceptedDomain",
                    "northwind.example",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["domainName"] = "northwind.example",
                        ["domainType"] = "Authoritative",
                        ["default"] = true,
                        ["verified"] = true,
                        ["matchSubDomains"] = false
                    }),
                CollaborationObject(
                    "northwind-lab.example",
                    "exchange.acceptedDomain",
                    "northwind-lab.example",
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["domainName"] = "northwind-lab.example",
                        ["domainType"] = "InternalRelay",
                        ["default"] = false,
                        ["verified"] = true,
                        ["matchSubDomains"] = false
                    }),
                CollaborationObject(
                    "mock-rule-block-executable",
                    "exchange.transportRule",
                    "Block executable attachments",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["state"] = "Enabled",
                        ["mode"] = "Enforce",
                        ["priority"] = 0,
                        ["predicateNames"] = new[] { "AttachmentExtensionMatchesWords" },
                        ["actionNames"] = new[] { "RejectMessageReasonText" },
                        ["configurationSummaryOnly"] = true,
                        ["contentRetrieved"] = false
                    }),
                CollaborationObject(
                    "mock-rule-external-forwarding-audit",
                    "exchange.transportRule",
                    "Audit external auto-forwarding",
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["state"] = "Enabled",
                        ["mode"] = "Audit",
                        ["priority"] = 1,
                        ["predicateNames"] = new[] { "MessageTypeMatches" },
                        ["actionNames"] = new[] { "GenerateIncidentReport" },
                        ["configurationSummaryOnly"] = true,
                        ["contentRetrieved"] = false
                    }),
                CollaborationObject(
                    "mock-inbound-partner",
                    "exchange.inboundConnector",
                    "Contoso Partner Inbound",
                    "medium",
                    new Dictionary<string, object?>
                    {
                        ["enabled"] = true,
                        ["connectorType"] = "Partner",
                        ["senderDomains"] = new[] { "contoso.example" },
                        ["requireTls"] = true,
                        ["restrictDomainsToCertificate"] = true,
                        ["restrictDomainsToIpAddresses"] = false
                    }),
                CollaborationObject(
                    "mock-outbound-partner",
                    "exchange.outboundConnector",
                    "Contoso Partner Outbound",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["enabled"] = true,
                        ["connectorType"] = "Partner",
                        ["recipientDomains"] = new[] { "contoso.example" },
                        ["tlsSettings"] = "DomainValidation",
                        ["smartHosts"] = Array.Empty<string>(),
                        ["routeAllMessagesViaOnPremises"] = false
                    })
            ],
            McopConstants.ExchangeDomainHealthInventoryScope =>
            [
                CollaborationObject(
                    "northwind.example:dkim",
                    "exchange.dkimConfig",
                    "northwind.example — DKIM",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["domainName"] = "northwind.example",
                        ["enabled"] = true,
                        ["status"] = "Valid",
                        ["selector1Cname"] = "selector1-northwind-example._domainkey.northwind.onmicrosoft.com",
                        ["selector2Cname"] = "selector2-northwind-example._domainkey.northwind.onmicrosoft.com",
                        ["keyMaterialCollected"] = false
                    }),
                CollaborationObject(
                    "northwind-lab.example:dkim",
                    "exchange.dkimConfig",
                    "northwind-lab.example — DKIM",
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["domainName"] = "northwind-lab.example",
                        ["enabled"] = false,
                        ["status"] = "CnameMissing",
                        ["selector1Cname"] = "selector1-northwind-lab-example._domainkey.northwind.onmicrosoft.com",
                        ["selector2Cname"] = "selector2-northwind-lab-example._domainkey.northwind.onmicrosoft.com",
                        ["keyMaterialCollected"] = false
                    }),
                CollaborationObject(
                    "northwind.example:email-auth",
                    "exchange.emailAuthentication",
                    "northwind.example — email authentication",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["domainName"] = "northwind.example",
                        ["dkim"] = "enabled",
                        ["spf"] = "pass",
                        ["dmarc"] = "pass",
                        ["dmarcPolicy"] = "reject",
                        ["observationCoverage"] = "complete"
                    }),
                CollaborationObject(
                    "northwind-lab.example:email-auth",
                    "exchange.emailAuthentication",
                    "northwind-lab.example — email authentication",
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["domainName"] = "northwind-lab.example",
                        ["dkim"] = "disabled",
                        ["spf"] = "pass",
                        ["dmarc"] = "missing",
                        ["dmarcPolicy"] = (string?)null,
                        ["observationCoverage"] = "complete"
                    }),
                CollaborationObject(
                    "northwind.example:dns",
                    "collaboration.dnsHealth",
                    "northwind.example — DNS health",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["domainName"] = "northwind.example",
                        ["coverage"] = "complete",
                        ["mx"] = new { expected = "northwind-example.mail.protection.outlook.com", observed = "northwind-example.mail.protection.outlook.com", state = "match" },
                        ["spf"] = new { expected = "v=spf1 include:spf.protection.outlook.com -all", observed = "v=spf1 include:spf.protection.outlook.com -all", state = "match" },
                        ["dmarc"] = new { expected = "v=DMARC1; p=reject", observed = "v=DMARC1; p=reject", state = "match" },
                        ["autodiscover"] = new { expected = "autodiscover.outlook.com", observed = "autodiscover.outlook.com", state = "match" }
                    }),
                CollaborationObject(
                    "northwind-lab.example:dns",
                    "collaboration.dnsHealth",
                    "northwind-lab.example — DNS health",
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["domainName"] = "northwind-lab.example",
                        ["coverage"] = "complete",
                        ["mx"] = new { expected = "northwind-lab-example.mail.protection.outlook.com", observed = "northwind-lab-example.mail.protection.outlook.com", state = "match" },
                        ["spf"] = new { expected = "v=spf1 include:spf.protection.outlook.com -all", observed = "v=spf1 include:spf.protection.outlook.com ~all", state = "mismatch" },
                        ["dmarc"] = new { expected = "v=DMARC1; p=reject", observed = (string?)null, state = "missing" },
                        ["autodiscover"] = new { expected = "autodiscover.outlook.com", observed = "autodiscover.outlook.com", state = "match" }
                    }),
                CollaborationObject(
                    "northwind.example:certificate",
                    "collaboration.certificateHealth",
                    "autodiscover.northwind.example — TLS certificate",
                    "low",
                    new Dictionary<string, object?>
                    {
                        ["domainName"] = "northwind.example",
                        ["endpoint"] = "autodiscover.northwind.example:443",
                        ["observationCoverage"] = "complete",
                        ["subject"] = "CN=autodiscover.northwind.example",
                        ["issuer"] = "Mock Public CA",
                        ["notBefore"] = DateTimeOffset.UtcNow.AddDays(-30),
                        ["notAfter"] = DateTimeOffset.UtcNow.AddDays(120),
                        ["daysRemaining"] = 120,
                        ["privateKeyCollected"] = false
                    }),
                CollaborationObject(
                    "northwind-lab.example:certificate",
                    "collaboration.certificateHealth",
                    "autodiscover.northwind-lab.example — TLS certificate",
                    "high",
                    new Dictionary<string, object?>
                    {
                        ["domainName"] = "northwind-lab.example",
                        ["endpoint"] = "autodiscover.northwind-lab.example:443",
                        ["observationCoverage"] = "complete",
                        ["subject"] = "CN=autodiscover.northwind-lab.example",
                        ["issuer"] = "Mock Public CA",
                        ["notBefore"] = DateTimeOffset.UtcNow.AddDays(-350),
                        ["notAfter"] = DateTimeOffset.UtcNow.AddDays(8),
                        ["daysRemaining"] = 8,
                        ["privateKeyCollected"] = false
                    })
            ],
            _ => []
        };

    private static ProviderInventoryObject CollaborationObject(
        string externalId,
        string objectType,
        string displayName,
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
            false,
            properties,
            1,
            false,
            "full",
            new Dictionary<string, string>
            {
                ["metadata"] = "complete",
                ["messageContent"] = "notCollected",
                ["privateKeyMaterial"] = "notCollected"
            });

    public async Task<ProviderInventoryObject?> RefreshObjectAsync(
        ProviderAdapterContext context,
        string externalId,
        string objectType,
        CancellationToken cancellationToken)
    {
        if (objectType != "exchange.mailbox")
        {
            return null;
        }

        EnsureAvailable(context, write: false);
        var item = await database.MockProviderMailboxes.AsNoTracking().SingleOrDefaultAsync(
            candidate => candidate.TenantId == context.TenantId
                && candidate.ExternalId == externalId,
            cancellationToken);
        return item is null ? null : MapMailbox(item);
    }

    public async Task<ProviderIdentityActionResult> ExecuteIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken)
    {
        EnsureAvailable(context, write: true);
        if (request.TargetObjectType != "exchange.mailbox")
        {
            throw new ProviderIdentityActionException(
                "mailboxTargetInvalid",
                "De Exchangeoperation accepteert uitsluitend mailboxdoelen.");
        }

        var mailbox = await database.MockProviderMailboxes.SingleOrDefaultAsync(
            item => item.TenantId == context.TenantId
                && item.ExternalId == request.TargetExternalId,
            cancellationToken)
            ?? throw new ProviderIdentityActionException("mailboxNotFound", "De mailbox bestaat niet meer.");
        if (mailbox.Version != request.ExpectedProviderVersion)
        {
            throw new ProviderIdentityActionException(
                "providerVersionChanged",
                "De mailbox veranderde na de preview.");
        }

        var state = JsonSerializer.Deserialize<MockMailboxState>(mailbox.StateJson, JsonOptions)
            ?? throw new ProviderIdentityActionException("mailboxStateInvalid", "De mailboxstate is ongeldig.");
        var delegations = JsonSerializer.Deserialize<List<MockMailboxDelegation>>(
            mailbox.DelegationsJson,
            JsonOptions) ?? [];
        var changed = ApplyAction(request, state, delegations);
        if (changed)
        {
            mailbox.Version++;
            mailbox.LastChangedAt = DateTimeOffset.UtcNow;
            mailbox.StateJson = JsonSerializer.Serialize(state, JsonOptions);
            mailbox.DelegationsJson = JsonSerializer.Serialize(delegations, JsonOptions);
            await database.SaveChangesAsync(cancellationToken);
        }

        var refreshed = MapMailbox(mailbox);
        return new ProviderIdentityActionResult(
            changed ? "succeeded" : "noOp",
            refreshed,
            refreshed.Relationships ?? [],
            [$"mock-exchange-{request.IdempotencyKey[..Math.Min(12, request.IdempotencyKey.Length)]}"],
            "succeeded",
            changed
                ? "De mailboxstate is live opnieuw gelezen en komt overeen met de aangevraagde wijziging."
                : "De gewenste mailboxstate bestond al; er is geen providerwrite herhaald.");
    }

    private static bool ApplyAction(
        ProviderIdentityActionRequest request,
        MockMailboxState state,
        List<MockMailboxDelegation> delegations)
    {
        var code = request.ActionCode;
        if (code is "ACT-MBX-001" or "ACT-MBX-002" or "ACT-MBX-003" or "ACT-MBX-004"
            or "ACT-MBX-005" or "ACT-MBX-006")
        {
            var permission = code switch
            {
                "ACT-MBX-001" or "ACT-MBX-002" => "FullAccess",
                "ACT-MBX-003" or "ACT-MBX-004" => "SendAs",
                _ => "SendOnBehalf"
            };
            var add = code is "ACT-MBX-001" or "ACT-MBX-003" or "ACT-MBX-005";
            var trustee = StringParameter(request.Parameters, "trusteeExternalId");
            var existing = delegations.SingleOrDefault(item =>
                item.PermissionType == permission
                && string.Equals(item.TrusteeExternalId, trustee, StringComparison.OrdinalIgnoreCase));
            if (add)
            {
                if (existing is not null)
                {
                    return false;
                }

                var targetType = StringParameter(request.Parameters, "trusteeObjectType");
                delegations.Add(new MockMailboxDelegation(
                    permission,
                    trustee,
                    targetType,
                    targetType == "identity.group" ? "group" : "direct",
                    permission == "FullAccess" && BooleanParameter(request.Parameters, "autoMapping")));
                return true;
            }

            if (existing is null)
            {
                return false;
            }

            delegations.Remove(existing);
            return true;
        }

        if (code is "ACT-MBX-007" or "ACT-MBX-008")
        {
            var address = StringParameter(request.Parameters, "smtpAddress").ToLowerInvariant();
            if (string.Equals(address, state.PrimarySmtpAddress, StringComparison.OrdinalIgnoreCase)
                && code == "ACT-MBX-008")
            {
                throw new ProviderIdentityActionException(
                    "primarySmtpRemovalBlocked",
                    "De primary SMTP kan niet via aliasbeheer worden verwijderd.");
            }

            var aliases = state.Aliases.ToList();
            var existing = aliases.Contains(address, StringComparer.OrdinalIgnoreCase);
            if (code == "ACT-MBX-007" && !existing)
            {
                aliases.Add(address);
                state.Aliases = aliases.Order(StringComparer.OrdinalIgnoreCase).ToArray();
                return true;
            }

            if (code == "ACT-MBX-008" && existing)
            {
                state.Aliases = aliases
                    .Where(item => !string.Equals(item, address, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                return true;
            }

            return false;
        }

        if (code == "ACT-MBX-009")
        {
            if (!state.ExternalForwarding
                && state.ForwardingAddress is null
                && state.ForwardingSmtpAddress is null)
            {
                return false;
            }

            state.ForwardingAddress = null;
            state.ForwardingSmtpAddress = null;
            state.DeliverToMailboxAndForward = false;
            state.ExternalForwarding = false;
            return true;
        }

        if (code == "ACT-MBX-010")
        {
            if (!BooleanParameter(request.Parameters, "offboardingAuthorized"))
            {
                throw new ProviderIdentityActionException(
                    "offboardingContextRequired",
                    "Mailboxconversie is uitsluitend toegestaan vanuit een geautoriseerde offboardingrun.");
            }

            if (state.TotalItemSizeBytes > 53_687_091_200L
                || state.LitigationHoldEnabled
                || state.InPlaceHoldsCount > 0
                || state.RetentionHoldEnabled)
            {
                throw new ProviderIdentityActionException(
                    "mailboxConversionBlocked",
                    "Grootte-, archief-, hold- of licentievoorwaarden blokkeren de conversie.");
            }

            if (state.MailboxType == "SharedMailbox")
            {
                return false;
            }

            state.MailboxType = "SharedMailbox";
            return true;
        }

        throw new ProviderIdentityActionException(
            "mailboxActionUnsupported",
            "De mailboxoperation staat niet in de allowlist.");
    }

    private static ProviderInventoryObject MapMailbox(MockProviderMailbox mailbox)
    {
        var state = JsonSerializer.Deserialize<MockMailboxState>(mailbox.StateJson, JsonOptions)
            ?? throw new InvalidOperationException("Mock mailboxstate is invalid.");
        var delegations = JsonSerializer.Deserialize<MockMailboxDelegation[]>(
            mailbox.DelegationsJson,
            JsonOptions) ?? [];
        var relations = delegations.Select(item => new ProviderInventoryRelationship(
            mailbox.ExternalId,
            "exchange.mailbox",
            item.TrusteeExternalId,
            item.TrusteeObjectType,
            $"MAILBOX_{item.PermissionType.ToUpperInvariant()}",
            item.ProjectionType,
            "complete",
            null,
            new Dictionary<string, object?>
            {
                ["autoMapping"] = item.AutoMapping
            })).ToArray();
        return new ProviderInventoryObject(
            mailbox.ExternalId,
            "exchange.mailbox",
            $"Northwind Mailbox {mailbox.ExternalId[^3..]}",
            state.PrimarySmtpAddress,
            "active",
            "exchangeOnline",
            state.ExternalForwarding ? "medium" : "low",
            state.ExternalForwarding ? "attention" : "healthy",
            true,
            false,
            new Dictionary<string, object?>
            {
                ["mailboxType"] = state.MailboxType,
                ["primarySmtpAddress"] = state.PrimarySmtpAddress,
                ["aliases"] = state.Aliases,
                ["acceptedDomains"] = state.AcceptedDomains,
                ["prohibitSendQuotaBytes"] = state.ProhibitSendQuotaBytes,
                ["totalItemSizeBytes"] = state.TotalItemSizeBytes,
                ["archiveStatus"] = state.ArchiveStatus,
                ["archiveTotalItemSizeBytes"] = state.ArchiveTotalItemSizeBytes,
                ["litigationHoldEnabled"] = state.LitigationHoldEnabled,
                ["inPlaceHoldsCount"] = state.InPlaceHoldsCount,
                ["retentionHoldEnabled"] = state.RetentionHoldEnabled,
                ["forwardingAddress"] = state.ForwardingAddress,
                ["forwardingSmtpAddress"] = state.ForwardingSmtpAddress,
                ["deliverToMailboxAndForward"] = state.DeliverToMailboxAndForward,
                ["externalForwarding"] = state.ExternalForwarding,
                ["automaticReplyState"] = state.AutomaticReplyState,
                ["automaticReplyAudience"] = state.AutomaticReplyAudience,
                ["hasInternalReplyMessage"] = state.HasInternalReplyMessage,
                ["hasExternalReplyMessage"] = state.HasExternalReplyMessage,
                ["contentRetrieved"] = false
            },
            mailbox.Version,
            CollectionMethod: "mock-exchange",
            Coverage: new Dictionary<string, string>
            {
                ["mailbox"] = "complete",
                ["statistics"] = "complete",
                ["archive"] = "complete",
                ["forwarding"] = "complete",
                ["automaticReply"] = "complete",
                ["delegations"] = "complete"
            },
            Relationships: relations);
    }

    private static void EnsureAvailable(ProviderAdapterContext context, bool write)
    {
        var scenario = CapabilityRefreshService.ParseObservedState(
            context.Connection.ConfigurationJson).Scenario;
        if (scenario == "exchange-expired-token")
        {
            throw new ProviderIdentityActionException("tokenExpired", "De Exchange-sessie is verlopen.");
        }

        if (scenario == "exchange-unavailable")
        {
            throw new ProviderIdentityActionException(
                "providerUnavailable",
                "Exchange Online is tijdelijk niet beschikbaar.",
                retryable: true,
                retryAfterSeconds: 1);
        }

        if (scenario == "exchange-wrong-tenant")
        {
            throw new ProviderIdentityActionException("wrongTenant", "De Exchange-organisatie hoort bij een andere tenant.");
        }

        if (write && scenario == "exchange-missing-permission")
        {
            throw new ProviderIdentityActionException("missingPermission", "Exchange RBAC staat de mailboxwrite niet toe.");
        }
    }

    private static int ParseContinuation(string? value)
    {
        if (value is null)
        {
            return 0;
        }

        return value.StartsWith("exchange:", StringComparison.Ordinal)
            && int.TryParse(value["exchange:".Length..], out var offset)
            && offset is >= 0 and <= 10_000
                ? offset
                : throw new ProviderIdentityActionException(
                    "continuationInvalid",
                    "De mailboxcontinuation is ongeldig.");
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

    private static bool BooleanParameter(
        IReadOnlyDictionary<string, object?> values,
        string name) =>
        values.TryGetValue(name, out var value)
        && value switch
        {
            bool boolean => boolean,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            _ => bool.TryParse(value?.ToString(), out var parsed) && parsed
        };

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
                McopConstants.ExchangeProviderCode,
                null),
            false,
            true);

    private sealed class MockMailboxState
    {
        public required string MailboxType { get; set; }
        public required string PrimarySmtpAddress { get; set; }
        public required string[] Aliases { get; set; }
        public required string[] AcceptedDomains { get; set; }
        public long ProhibitSendQuotaBytes { get; set; }
        public long TotalItemSizeBytes { get; set; }
        public required string ArchiveStatus { get; set; }
        public long ArchiveTotalItemSizeBytes { get; set; }
        public bool LitigationHoldEnabled { get; set; }
        public int InPlaceHoldsCount { get; set; }
        public bool RetentionHoldEnabled { get; set; }
        public string? ForwardingAddress { get; set; }
        public string? ForwardingSmtpAddress { get; set; }
        public bool DeliverToMailboxAndForward { get; set; }
        public bool ExternalForwarding { get; set; }
        public required string AutomaticReplyState { get; set; }
        public required string AutomaticReplyAudience { get; set; }
        public bool HasInternalReplyMessage { get; set; }
        public bool HasExternalReplyMessage { get; set; }
    }

    private sealed record MockMailboxDelegation(
        string PermissionType,
        string TrusteeExternalId,
        string TrusteeObjectType,
        string ProjectionType,
        bool AutoMapping);
}
