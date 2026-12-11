using Mcop.Application;
using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Mcop.ProviderContract.Tests;

public sealed class ExchangePowerShellProviderContractTests
{
    [Fact]
    public async Task MissingIsolatedBoundary_ReturnsSafeDegradedDiagnostic()
    {
        var adapter = Adapter();

        var diagnostic = await adapter.DiagnoseAsync(
            Context(),
            CancellationToken.None);

        Assert.Equal("degraded", diagnostic.Status);
        Assert.False(diagnostic.ObservedState.LiveWritesEnabled);
        Assert.Contains(
            "geïsoleerde workerboundary",
            Assert.Single(diagnostic.Diagnostics),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(McopConstants.MailboxInventoryScope)]
    [InlineData(McopConstants.ExchangeMailFlowInventoryScope)]
    public async Task MissingIsolatedBoundary_ReturnsNormalizedNonRetryableInventoryError(
        string scope)
    {
        var adapter = Adapter();

        var page = await adapter.GetInventoryPageAsync(
            Context(),
            new ProviderInventoryRequest("full", scope, null, null, 1),
            CancellationToken.None);

        Assert.Empty(page.Items);
        Assert.True(page.Completed);
        Assert.Equal("configuration", page.Error?.Category);
        Assert.Equal("exchangeWorkerIsolationRequired", page.Error?.Code);
        Assert.False(page.Error?.Retryable);
    }

    private static ExchangePowerShellProviderAdapter Adapter() =>
        new(
            new SyntheticExchangeTokenProvider(),
            new MissingBoundaryExecutor(),
            new ConfigurationBuilder().Build());

    private static ProviderAdapterContext Context()
    {
        var connection = new ProviderConnection
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            ProviderCode = McopConstants.ExchangeProviderCode,
            AuthMode = "delegated",
            Status = "connected",
            ConfigurationJson = "{}",
            HealthJson = "{}",
            ModuleOrApiVersionsJson = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        return new ProviderAdapterContext(
            connection.TenantId,
            Guid.NewGuid(),
            Guid.NewGuid().ToString("D"),
            connection,
            new ProviderSessionRecord
            {
                Id = Guid.NewGuid(),
                ProviderConnectionId = connection.Id,
                ActorId = Guid.NewGuid(),
                AccountSubject = "synthetic-account",
                ResourceAudience = "https://outlook.office365.com/",
                GrantedScopesJson = "[\"Exchange.Manage\"]",
                ObservedRolesJson = "[]",
                CredentialReference = "synthetic.user@example.invalid",
                Status = "active",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
    }

    private sealed class SyntheticExchangeTokenProvider : IExchangeTokenProvider
    {
        public Task<string> AcquireAccessTokenAsync(
            ProviderAdapterContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult("synthetic-exchange-token");
    }

    private sealed class MissingBoundaryExecutor : IExchangeCommandExecutor
    {
        public Task<ExchangeCommandResult> ExecuteAsync(
            ExchangeCommandRequest request,
            CancellationToken cancellationToken) =>
            throw new ProviderIdentityActionException(
                "exchangeWorkerIsolationRequired",
                "Live Exchange-uitvoering vereist een expliciet geconfigureerde geïsoleerde workerboundary.");
    }
}
