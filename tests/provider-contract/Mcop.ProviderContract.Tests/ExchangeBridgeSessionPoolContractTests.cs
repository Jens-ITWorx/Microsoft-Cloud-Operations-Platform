using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mcop.ProviderContract.Tests;

/// <summary>
/// Sessiehergebruik verruilt een structurele securitygarantie voor een
/// afgedwongen invariant. Deze tests leggen de grenzen aan de C#-kant vast; de
/// tokenbinding zelf wordt in de PowerShellmodule getest.
/// </summary>
public sealed class ExchangeBridgeSessionPoolContractTests
{
    [Fact]
    public void Reuse_IsDisabledWithoutExplicitConfiguration()
    {
        var pool = Pool(reuse: null);

        Assert.False(pool.CanReuse("ExchangeOnline.Mailbox.Inventory.V1"));
        Assert.False(pool.CanReuse("ExchangeOnline.Diagnostics.V1"));
    }

    [Fact]
    public void Reuse_StaysDisabledForUnparsableConfiguration()
    {
        var pool = Pool(reuse: "yes-please");

        Assert.False(pool.CanReuse("ExchangeOnline.Mailbox.Inventory.V1"));
    }

    [Theory]
    [InlineData("ExchangeOnline.Diagnostics.V1")]
    [InlineData("ExchangeOnline.Mailbox.Inventory.V1")]
    [InlineData("ExchangeOnline.Mailbox.Refresh.V1")]
    [InlineData(McopConstants.ExchangeCollaborationInventoryOperationCode)]
    public void EnabledReuse_AppliesToReadOnlyOperations(string operationCode)
    {
        var pool = Pool(reuse: "true");

        Assert.True(pool.CanReuse(operationCode));
    }

    [Fact]
    public void EnabledReuse_NeverAppliesToMutatingOperations()
    {
        var pool = Pool(reuse: "true");

        Assert.False(pool.CanReuse("ExchangeOnline.Mailbox.Action.V1"));
    }

    [Fact]
    public void UnknownOperation_IsNeverReused()
    {
        var pool = Pool(reuse: "true");

        Assert.False(pool.CanReuse("ExchangeOnline.Something.Else.V1"));
    }

    private static ExchangeBridgeSessionPool Pool(string? reuse)
    {
        var settings = new Dictionary<string, string?>();
        if (reuse is not null)
        {
            settings["MCOP_EXCHANGE_BRIDGE_REUSE"] = reuse;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
        return new ExchangeBridgeSessionPool(
            new ExchangeBridgeLauncher(configuration, new SyntheticHostEnvironment()),
            configuration,
            NullLogger<ExchangeBridgeSessionPool>.Instance);
    }

    private sealed class SyntheticHostEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "Mcop.ProviderContract.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
