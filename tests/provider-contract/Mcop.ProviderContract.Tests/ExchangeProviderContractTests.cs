using Mcop.Application;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Mcop.ProviderContract.Tests;

public sealed class ExchangeProviderContractTests
{
    [Fact]
    public async Task MailboxInventory_IsPagedContainsNoContentAndKeepsDelegationTypesDistinct()
    {
        await using var fixture = await ExchangeFixture.CreateAsync();
        var first = await fixture.Adapter.GetInventoryPageAsync(
            fixture.Context,
            new ProviderInventoryRequest("full", "mailboxes", null, null, 1),
            CancellationToken.None);

        Assert.Equal(25, first.Items.Count);
        Assert.False(first.Completed);
        Assert.Equal("exchange:25", first.NextContinuation);
        Assert.All(first.Items, mailbox =>
        {
            Assert.Equal("exchange.mailbox", mailbox.ObjectType);
            Assert.False(Assert.IsType<bool>(mailbox.Properties["contentRetrieved"]));
            Assert.DoesNotContain(mailbox.Properties.Keys, key =>
                key.Contains("messageBody", StringComparison.OrdinalIgnoreCase));
        });
        Assert.Contains(
            first.Items.SelectMany(item => item.Relationships ?? []),
            item => item.RelationshipType == "MAILBOX_FULLACCESS");
        Assert.Contains(
            first.Items.SelectMany(item => item.Relationships ?? []),
            item => item.RelationshipType == "MAILBOX_SENDAS");
        Assert.Contains(
            first.Items.SelectMany(item => item.Relationships ?? []),
            item => item.RelationshipType == "MAILBOX_SENDONBEHALF");
    }

    [Fact]
    public async Task AliasAndDelegationActions_AreTypedIdempotentAndValidateLiveState()
    {
        await using var fixture = await ExchangeFixture.CreateAsync();
        var mailbox = await fixture.Adapter.RefreshObjectAsync(
            fixture.Context,
            "mock-mailbox-002",
            "exchange.mailbox",
            CancellationToken.None);
        Assert.NotNull(mailbox);

        var addAlias = new ProviderIdentityActionRequest(
            "ACT-MBX-007",
            mailbox.ExternalId,
            mailbox.ObjectType,
            new Dictionary<string, object?>
            {
                ["smtpAddress"] = "new.alias@northwind.example",
                ["reason"] = "Providercontract aliascontrole"
            },
            mailbox.ProviderVersion,
            "exchange-contract-alias-0001");
        var added = await fixture.Adapter.ExecuteIdentityActionAsync(
            fixture.Context,
            addAlias,
            CancellationToken.None);
        Assert.Equal("succeeded", added.Status);
        Assert.Contains(
            "new.alias@northwind.example",
            Assert.IsType<string[]>(added.Target.Properties["aliases"]));

        var noOp = await fixture.Adapter.ExecuteIdentityActionAsync(
            fixture.Context,
            addAlias with { ExpectedProviderVersion = added.Target.ProviderVersion },
            CancellationToken.None);
        Assert.Equal("noOp", noOp.Status);

        var delegateRequest = new ProviderIdentityActionRequest(
            "ACT-MBX-001",
            mailbox.ExternalId,
            mailbox.ObjectType,
            new Dictionary<string, object?>
            {
                ["trusteeExternalId"] = "mock-user-020",
                ["trusteeObjectType"] = "identity.user",
                ["autoMapping"] = true,
                ["reason"] = "Providercontract Full Access"
            },
            noOp.Target.ProviderVersion,
            "exchange-contract-delegate-01");
        var delegated = await fixture.Adapter.ExecuteIdentityActionAsync(
            fixture.Context,
            delegateRequest,
            CancellationToken.None);
        Assert.Contains(delegated.Relationships, item =>
            item.RelationshipType == "MAILBOX_FULLACCESS"
            && item.TargetExternalId == "mock-user-020");
    }

    [Fact]
    public async Task PrimarySmtpRemovalAndUnauthorizedConversion_AreFailClosed()
    {
        await using var fixture = await ExchangeFixture.CreateAsync();
        var mailbox = await fixture.Adapter.RefreshObjectAsync(
            fixture.Context,
            "mock-mailbox-002",
            "exchange.mailbox",
            CancellationToken.None);
        var primary = Assert.IsType<string>(mailbox!.Properties["primarySmtpAddress"]);

        var primaryError = await Assert.ThrowsAsync<ProviderIdentityActionException>(() =>
            fixture.Adapter.ExecuteIdentityActionAsync(
                fixture.Context,
                new ProviderIdentityActionRequest(
                    "ACT-MBX-008",
                    mailbox.ExternalId,
                    mailbox.ObjectType,
                    new Dictionary<string, object?>
                    {
                        ["smtpAddress"] = primary,
                        ["reason"] = "Negatieve primary SMTP test"
                    },
                    mailbox.ProviderVersion,
                    "exchange-contract-primary-01"),
                CancellationToken.None));
        Assert.Equal("primarySmtpRemovalBlocked", primaryError.Code);

        var conversionError = await Assert.ThrowsAsync<ProviderIdentityActionException>(() =>
            fixture.Adapter.ExecuteIdentityActionAsync(
                fixture.Context,
                new ProviderIdentityActionRequest(
                    "ACT-MBX-010",
                    mailbox.ExternalId,
                    mailbox.ObjectType,
                    new Dictionary<string, object?>
                    {
                        ["reason"] = "Geen workflowcontext",
                        ["offboardingAuthorized"] = false
                    },
                    mailbox.ProviderVersion,
                    "exchange-contract-convert-01"),
                CancellationToken.None));
        Assert.Equal("offboardingContextRequired", conversionError.Code);
    }

    [Theory]
    [InlineData("exchange-expired-token", "tokenExpired", false)]
    [InlineData("exchange-wrong-tenant", "wrongTenant", false)]
    [InlineData("exchange-unavailable", "providerUnavailable", true)]
    public async Task NegativeProviderStates_AreNormalizedWithoutSecretMaterial(
        string scenario,
        string expectedCode,
        bool retryable)
    {
        await using var fixture = await ExchangeFixture.CreateAsync(scenario);
        var page = await fixture.Adapter.GetInventoryPageAsync(
            fixture.Context,
            new ProviderInventoryRequest("full", "mailboxes", null, null, 1),
            CancellationToken.None);
        Assert.Equal(expectedCode, page.Error?.Code);
        Assert.Equal(retryable, page.Error?.Retryable);
        Assert.DoesNotContain("token", page.Error?.SafeMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PartialPageFailure_PreservesFirstPageAndInvalidDeltaRequestsFullFallback()
    {
        await using var partialFixture = await ExchangeFixture.CreateAsync("exchange-partial-sync");
        var first = await partialFixture.Adapter.GetInventoryPageAsync(
            partialFixture.Context,
            new ProviderInventoryRequest("full", "mailboxes", null, null, 1),
            CancellationToken.None);
        Assert.Equal(25, first.Items.Count);
        var failure = await partialFixture.Adapter.GetInventoryPageAsync(
            partialFixture.Context,
            new ProviderInventoryRequest("full", "mailboxes", null, first.NextContinuation, 1),
            CancellationToken.None);
        Assert.Equal("partialPageFailure", failure.Error?.Code);
        Assert.False(failure.CursorInvalid);

        await using var invalidFixture = await ExchangeFixture.CreateAsync("exchange-invalid-delta");
        var invalid = await invalidFixture.Adapter.GetInventoryPageAsync(
            invalidFixture.Context,
            new ProviderInventoryRequest("delta", "mailboxes", "opaque-polling-state", null, 1),
            CancellationToken.None);
        Assert.True(invalid.CursorInvalid);
        Assert.Equal("syncStateNotFound", invalid.Error?.Code);
    }

    [Fact]
    public async Task CollaborationInventory_SeparatesMailFlowDnsAndCertificateCoverageWithoutContent()
    {
        await using var fixture = await ExchangeFixture.CreateAsync();
        var mailFlow = await fixture.Adapter.GetInventoryPageAsync(
            fixture.Context,
            new ProviderInventoryRequest(
                "full",
                McopConstants.ExchangeMailFlowInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);
        var domainHealth = await fixture.Adapter.GetInventoryPageAsync(
            fixture.Context,
            new ProviderInventoryRequest(
                "full",
                McopConstants.ExchangeDomainHealthInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Null(mailFlow.Error);
        Assert.Contains(mailFlow.Items, item => item.ObjectType == "exchange.acceptedDomain");
        Assert.Contains(mailFlow.Items, item => item.ObjectType == "exchange.transportRule");
        Assert.Contains(mailFlow.Items, item => item.ObjectType == "exchange.inboundConnector");
        Assert.Contains(mailFlow.Items, item => item.ObjectType == "exchange.outboundConnector");
        Assert.Contains(domainHealth.Items, item => item.ObjectType == "exchange.dkimConfig");
        Assert.Contains(domainHealth.Items, item => item.ObjectType == "exchange.emailAuthentication");
        Assert.Contains(domainHealth.Items, item => item.ObjectType == "collaboration.dnsHealth");
        Assert.Contains(domainHealth.Items, item => item.ObjectType == "collaboration.certificateHealth");
        var serialized = System.Text.Json.JsonSerializer.Serialize(
            mailFlow.Items.Concat(domainHealth.Items));
        Assert.DoesNotContain("messageBody", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("privateKeyPem", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("accessToken", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("exchange-missing-permission", "missingPermission", false)]
    [InlineData("exchange-expired-token", "tokenExpired", false)]
    [InlineData("exchange-unavailable", "providerUnavailable", true)]
    public async Task CollaborationNegativeScenarios_ReturnSafeNormalizedErrors(
        string scenario,
        string expectedCode,
        bool retryable)
    {
        await using var fixture = await ExchangeFixture.CreateAsync(scenario);
        var page = await fixture.Adapter.GetInventoryPageAsync(
            fixture.Context,
            new ProviderInventoryRequest(
                "full",
                McopConstants.ExchangeMailFlowInventoryScope,
                null,
                null,
                1),
            CancellationToken.None);

        Assert.Equal(expectedCode, page.Error?.Code);
        Assert.Equal(retryable, page.Error?.Retryable);
        Assert.Empty(page.Items);
    }

    private sealed class ExchangeFixture : IAsyncDisposable
    {
        private readonly SqliteConnection connection;
        private readonly McopDbContext database;

        private ExchangeFixture(
            SqliteConnection connection,
            McopDbContext database,
            MockExchangeProviderAdapter adapter,
            ProviderAdapterContext context)
        {
            this.connection = connection;
            this.database = database;
            Adapter = adapter;
            Context = context;
        }

        public MockExchangeProviderAdapter Adapter { get; }
        public ProviderAdapterContext Context { get; }

        public static async Task<ExchangeFixture> CreateAsync(string scenario = "healthy")
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<McopDbContext>()
                .UseSqlite(connection)
                .Options;
            var database = new McopDbContext(options);
            await database.Database.EnsureCreatedAsync();
            await MockTenantSeeder.SeedAsync(database, scenario, CancellationToken.None);
            var provider = await database.ProviderConnections.SingleAsync(item =>
                item.TenantId == McopConstants.MockTenantId
                && item.ProviderCode == McopConstants.ExchangeProviderCode);
            var state = MockTenantSeederExchangeState.ForScenario(scenario);
            provider.Status = scenario switch
            {
                "exchange-expired-token" => "reauthenticationRequired",
                "exchange-unavailable" or "exchange-wrong-tenant" => "unavailable",
                _ => "connected"
            };
            provider.ConfigurationJson = System.Text.Json.JsonSerializer.Serialize(
                state with { Scenario = scenario },
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            await database.SaveChangesAsync();
            return new ExchangeFixture(
                connection,
                database,
                new MockExchangeProviderAdapter(database),
                new ProviderAdapterContext(
                    McopConstants.MockTenantId,
                    McopConstants.MockActorId,
                    "northwind-cloud-lab.example",
                    provider,
                    null));
        }

        public async ValueTask DisposeAsync()
        {
            await database.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
