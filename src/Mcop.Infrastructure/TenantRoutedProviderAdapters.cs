using Mcop.Application;
using Mcop.Domain;
using Microsoft.Extensions.Configuration;

namespace Mcop.Infrastructure;

internal static class TenantProviderRouting
{
    public static bool UseMock(IConfiguration configuration, ProviderAdapterContext context) =>
        context.TenantId == McopConstants.MockTenantId
        || string.Equals(configuration["MCOP_PROFILE"], "mock", StringComparison.OrdinalIgnoreCase);
}

public sealed class TenantRoutedGraphProviderAdapter(
    IConfiguration configuration,
    MockMicrosoftGraphProviderAdapter mock,
    GraphRestProviderAdapter live) : ILicensingProviderAdapter
{
    public ProviderDefinition Definition =>
        string.Equals(configuration["MCOP_PROFILE"], "mock", StringComparison.OrdinalIgnoreCase)
            ? mock.Definition
            : live.Definition;

    private ILicensingProviderAdapter Select(ProviderAdapterContext context) =>
        TenantProviderRouting.UseMock(configuration, context) ? mock : live;

    public Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken) =>
        Select(context).DiagnoseAsync(context, cancellationToken);

    public Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken) =>
        Select(context).GetInventoryPageAsync(context, request, cancellationToken);

    public Task<ProviderInventoryObject?> RefreshObjectAsync(
        ProviderAdapterContext context,
        string externalId,
        string objectType,
        CancellationToken cancellationToken) =>
        Select(context).RefreshObjectAsync(context, externalId, objectType, cancellationToken);

    public Task<ProviderIdentityActionResult> ExecuteIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken) =>
        Select(context).ExecuteIdentityActionAsync(context, request, cancellationToken);

    public Task<ProviderIdentityActionValidationResult> ValidateIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionValidationRequest request,
        CancellationToken cancellationToken) =>
        Select(context).ValidateIdentityActionAsync(context, request, cancellationToken);

    public Task<ProviderLicenseInventoryPage> GetLicenseInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken) =>
        Select(context).GetLicenseInventoryPageAsync(context, request, cancellationToken);

    public Task<ProviderLicenseSnapshot> RefreshLicensingAsync(
        ProviderAdapterContext context,
        string userExternalId,
        CancellationToken cancellationToken) =>
        Select(context).RefreshLicensingAsync(context, userExternalId, cancellationToken);
}

public sealed class TenantRoutedExchangeProviderAdapter(
    IConfiguration configuration,
    MockExchangeProviderAdapter mock,
    ExchangePowerShellProviderAdapter live) : IExchangeProviderAdapter
{
    public ProviderDefinition Definition =>
        string.Equals(configuration["MCOP_PROFILE"], "mock", StringComparison.OrdinalIgnoreCase)
            ? mock.Definition
            : live.Definition;

    private IExchangeProviderAdapter Select(ProviderAdapterContext context) =>
        TenantProviderRouting.UseMock(configuration, context) ? mock : live;

    public Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken) =>
        Select(context).DiagnoseAsync(context, cancellationToken);

    public Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken) =>
        Select(context).GetInventoryPageAsync(context, request, cancellationToken);

    public Task<ProviderInventoryObject?> RefreshObjectAsync(
        ProviderAdapterContext context,
        string externalId,
        string objectType,
        CancellationToken cancellationToken) =>
        Select(context).RefreshObjectAsync(context, externalId, objectType, cancellationToken);

    public Task<ProviderIdentityActionResult> ExecuteIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken) =>
        Select(context).ExecuteIdentityActionAsync(context, request, cancellationToken);

    public Task<ProviderIdentityActionValidationResult> ValidateIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionValidationRequest request,
        CancellationToken cancellationToken) =>
        Select(context).ValidateIdentityActionAsync(context, request, cancellationToken);
}

public sealed class TenantRoutedAzureProviderAdapter(
    IConfiguration configuration,
    MockAzureProviderAdapter mock,
    AzureRestProviderAdapter live) : IAzureProviderAdapter
{
    public ProviderDefinition Definition =>
        string.Equals(configuration["MCOP_PROFILE"], "mock", StringComparison.OrdinalIgnoreCase)
            ? mock.Definition
            : live.Definition;

    private IAzureProviderAdapter Select(ProviderAdapterContext context) =>
        TenantProviderRouting.UseMock(configuration, context) ? mock : live;

    public Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken) =>
        Select(context).DiagnoseAsync(context, cancellationToken);

    public Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken) =>
        Select(context).GetInventoryPageAsync(context, request, cancellationToken);

    public Task<ProviderInventoryObject?> RefreshObjectAsync(
        ProviderAdapterContext context,
        string externalId,
        string objectType,
        CancellationToken cancellationToken) =>
        Select(context).RefreshObjectAsync(context, externalId, objectType, cancellationToken);

    public Task<ProviderIdentityActionResult> ExecuteIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken) =>
        Select(context).ExecuteIdentityActionAsync(context, request, cancellationToken);

    public Task<ProviderIdentityActionValidationResult> ValidateIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionValidationRequest request,
        CancellationToken cancellationToken) =>
        Select(context).ValidateIdentityActionAsync(context, request, cancellationToken);
}
