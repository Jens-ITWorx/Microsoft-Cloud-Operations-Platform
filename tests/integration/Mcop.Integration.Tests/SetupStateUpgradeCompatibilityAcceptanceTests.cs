using Mcop.Domain;
using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mcop.Integration.Tests;

public sealed class SetupStateUpgradeCompatibilityAcceptanceTests
{
    [Fact]
    public async Task LegacyLiveSetupBoundOnlyToDemo_IsRecoveredWithoutTouchingRealInstallations()
    {
        using var factory = new McopWebApplicationFactory(
            "healthy",
            autoBootstrapMock: false,
            profile: "live",
            configurationOverrides: new Dictionary<string, string?>
            {
                ["MCOP_ENABLE_DEMO"] = "true",
                ["MCOP_DEMO_SCALE"] = "1"
            });
        _ = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        Assert.False(await database.Tenants.AnyAsync(item =>
            item.Id != McopConstants.MockTenantId
            && item.Id != McopConstants.MockCustomerTenantId));

        var state = await database.PlatformSetupStates.SingleAsync();
        state.State = "complete";
        state.Profile = "live";
        state.AuthenticationMode = "configured";
        state.TenantId = McopConstants.MockTenantId;
        state.BootstrapActorId = McopConstants.MockActorId;
        state.CompletedAt = DateTimeOffset.UtcNow;
        state.RowVersion++;
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();

        await PlatformSetupService.EnsureSetupStateAsync(
            database,
            "live",
            autoBootstrapMock: false,
            CancellationToken.None);

        var recovered = await database.PlatformSetupStates.AsNoTracking().SingleAsync();
        Assert.Equal("notBootstrapped", recovered.State);
        Assert.Equal("live", recovered.Profile);
        Assert.Equal("unconfigured", recovered.AuthenticationMode);
        Assert.Null(recovered.TenantId);
        Assert.Null(recovered.BootstrapActorId);
        Assert.Null(recovered.InitialSyncRunId);
        Assert.Null(recovered.CompletedAt);
    }
}
