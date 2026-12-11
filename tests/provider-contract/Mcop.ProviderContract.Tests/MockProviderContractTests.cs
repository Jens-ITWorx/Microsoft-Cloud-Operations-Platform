using Mcop.Application;
using Mcop.Infrastructure;

namespace Mcop.ProviderContract.Tests;

public sealed class MockProviderContractTests
{
    [Fact]
    public async Task HealthyScenario_UsesBoundedPagesAndReturnsOpaqueDeltaCursor()
    {
        var first = await PageAsync("healthy", attempt: 1);
        Assert.Equal(3, first.Items.Count);
        Assert.False(first.Completed);
        Assert.NotNull(first.NextContinuation);
        Assert.Null(first.Error);

        var second = await PageAsync("healthy", attempt: 1, continuation: first.NextContinuation);
        Assert.Equal(2, second.Items.Count);
        Assert.True(second.Completed);
        Assert.StartsWith("mock-delta:graph:", second.DeltaCursor, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing-permission", "missingPermission", false)]
    [InlineData("expired-token", "tokenExpired", false)]
    [InlineData("wrong-tenant", "wrongTenant", false)]
    [InlineData("provider-unavailable", "providerUnavailable", true)]
    public async Task NegativeScenario_ReturnsNormalizedSafeError(
        string scenario,
        string expectedCode,
        bool retryable)
    {
        var page = await PageAsync(scenario, attempt: 1);

        Assert.Empty(page.Items);
        Assert.NotNull(page.Error);
        Assert.Equal(expectedCode, page.Error.Code);
        Assert.Equal(retryable, page.Error.Retryable);
        Assert.DoesNotContain("token=", page.Error.SafeMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ThrottlingScenario_SucceedsOnlyAfterBoundedThirdAttempt()
    {
        var first = await PageAsync("throttling", attempt: 1);
        var second = await PageAsync("throttling", attempt: 2);
        var third = await PageAsync("throttling", attempt: 3);

        Assert.Equal("TooManyRequests", first.Error?.Code);
        Assert.Equal("TooManyRequests", second.Error?.Code);
        Assert.Null(third.Error);
        Assert.NotEmpty(third.Items);
    }

    [Fact]
    public async Task PartialSync_ReturnsDataBeforeTerminalPageFailure()
    {
        var first = await PageAsync("partial-sync", attempt: 1);
        var failure = await PageAsync(
            "partial-sync",
            attempt: 1,
            continuation: first.NextContinuation);

        Assert.Equal(3, first.Items.Count);
        Assert.Equal("partialPageFailure", failure.Error?.Code);
        Assert.False(failure.Error?.Retryable);
    }

    [Fact]
    public async Task InvalidDeltaState_RequestsControlledFullFallback()
    {
        var page = await MockProviderScenarioEngine.GetPageAsync(
            "graph",
            "invalid-delta-state",
            new ProviderInventoryRequest("delta", "users", "opaque-delta", null, 1),
            CancellationToken.None);

        Assert.True(page.CursorInvalid);
        Assert.Equal("syncStateNotFound", page.Error?.Code);
        Assert.Empty(page.Items);
    }

    private static Task<ProviderInventoryPage> PageAsync(
        string scenario,
        int attempt,
        string? continuation = null) =>
        MockProviderScenarioEngine.GetPageAsync(
            "graph",
            scenario,
            new ProviderInventoryRequest("full", "users", null, continuation, attempt),
            CancellationToken.None);
}
