using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mcop.Infrastructure;

public sealed class ExchangePowerShellProviderAdapter(
    IExchangeTokenProvider tokenProvider,
    IExchangeCommandExecutor executor,
    IConfiguration configuration) : IExchangeProviderAdapter
{
    /// <summary>
    /// Aantal mailboxen per bridge-invocatie. Exchange Online kent geen bulkvorm
    /// voor FullAccess- en SendAs-permissies, dus elke mailbox in een pagina kost
    /// twee extra cmdlets. Een grotere pagina bespaart procesopstart en
    /// Connect-ExchangeOnline, maar verlengt één invocatie navenant; verhoog hem
    /// samen met MCOP_EXCHANGE_WORKER_TIMEOUT_SECONDS.
    /// </summary>
    private readonly int mailboxPageSize = ReadBoundedInteger(
        configuration,
        "MCOP_EXCHANGE_MAILBOX_PAGE_SIZE",
        defaultValue: 25,
        minimum: 1,
        maximum: 100);

    private static int ReadBoundedInteger(
        IConfiguration configuration,
        string key,
        int defaultValue,
        int minimum,
        int maximum) =>
        int.TryParse(configuration[key], out var configured)
            ? Math.Clamp(configured, minimum, maximum)
            : defaultValue;

    public ProviderDefinition Definition { get; } = new(
        McopConstants.ExchangeProviderCode,
        "Exchange Online",
        "ExchangeOnlineManagement/3.10.0",
        true,
        true,
        false);

    public async Task<ProviderDiagnosticResult> DiagnoseAsync(
        ProviderAdapterContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteAsync(
                context,
                "ExchangeOnline.Diagnostics.V1",
                new Dictionary<string, object?>(),
                cancellationToken);
            if (result.Error is not null)
            {
                return DiagnosticError(result.Error, context);
            }

            var observed = CapabilityRefreshService.ParseObservedState(
                context.Connection.ConfigurationJson);
            var permissions = result.Diagnostics
                .Where(item => item.StartsWith("cmdlet:", StringComparison.Ordinal))
                .Append("Exchange.Manage")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var roles = result.Diagnostics
                .Where(item => item.StartsWith("role:", StringComparison.Ordinal))
                .Select(item => item["role:".Length..])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return new ProviderDiagnosticResult(
                "connected",
                Definition.Version,
                observed with
                {
                    GrantedPermissions = permissions,
                    DirectoryRoles = roles,
                    Licenses = ["Exchange Online"],
                    LiveWritesEnabled = permissions.Contains(
                        "cmdlet:Set-Mailbox:EmailAddresses",
                        StringComparer.OrdinalIgnoreCase)
                },
                result.Diagnostics
                    .Where(item => !item.StartsWith("role:", StringComparison.Ordinal))
                    .ToArray(),
                DateTimeOffset.UtcNow);
        }
        catch (ProviderAuthenticationException exception)
        {
            return new ProviderDiagnosticResult(
                exception.ConnectionStatus,
                Definition.Version,
                CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson) with
                {
                    LiveWritesEnabled = false
                },
                [exception.SafeMessage],
                DateTimeOffset.UtcNow);
        }
        catch (ProviderIdentityActionException exception)
        {
            return new ProviderDiagnosticResult(
                "degraded",
                Definition.Version,
                CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson) with
                {
                    LiveWritesEnabled = false
                },
                [exception.SafeMessage],
                DateTimeOffset.UtcNow);
        }
    }

    public async Task<ProviderInventoryPage> GetInventoryPageAsync(
        ProviderAdapterContext context,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (McopConstants.ExchangeCollaborationInventoryScopes.Contains(request.Scope))
        {
            if (request.Mode == "delta")
            {
                return ErrorPage(
                    "inventory.deltaUnsupported",
                    "Exchange Collaborationmetadata gebruikt een volledige polling-reconciliation.");
            }

            try
            {
                var result = await ExecuteAsync(
                    context,
                    McopConstants.ExchangeCollaborationInventoryOperationCode,
                    new Dictionary<string, object?>
                    {
                        ["scope"] = request.Scope,
                        ["continuation"] = request.Continuation,
                        ["pageSize"] = 100
                    },
                    cancellationToken);
                return new ProviderInventoryPage(
                    result.Items,
                    result.NextContinuation,
                    null,
                    result.Error,
                    false,
                    result.NextContinuation is null);
            }
            catch (ProviderAuthenticationException exception)
            {
                return ErrorPage(exception.Code, exception.SafeMessage);
            }
            catch (ProviderIdentityActionException exception)
            {
                return ErrorPage(
                    exception.Code,
                    exception.SafeMessage,
                    exception.Retryable,
                    exception.RetryAfterSeconds);
            }
        }

        if (request.Scope != McopConstants.MailboxInventoryScope)
        {
            return ErrorPage("mailboxScopeInvalid", "De Exchangeprovider accepteert uitsluitend scope mailboxes.");
        }

        try
        {
            var result = await ExecuteAsync(
                context,
                "ExchangeOnline.Mailbox.Inventory.V1",
                new Dictionary<string, object?>
                {
                    ["mode"] = request.Mode,
                    ["continuation"] = request.Continuation,
                    ["pageSize"] = mailboxPageSize
                },
                cancellationToken);
            return new ProviderInventoryPage(
                result.Items,
                result.NextContinuation,
                result.NextContinuation is null
                    ? $"exchange-poll:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}"
                    : null,
                result.Error,
                false,
                result.NextContinuation is null);
        }
        catch (ProviderAuthenticationException exception)
        {
            return ErrorPage(exception.Code, exception.SafeMessage);
        }
        catch (ProviderIdentityActionException exception)
        {
            return ErrorPage(
                exception.Code,
                exception.SafeMessage,
                exception.Retryable,
                exception.RetryAfterSeconds);
        }
    }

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

        var result = await ExecuteAsync(
            context,
            "ExchangeOnline.Mailbox.Refresh.V1",
            new Dictionary<string, object?> { ["externalId"] = externalId },
            cancellationToken);
        if (result.Error is not null)
        {
            throw ProviderError(result.Error);
        }

        return result.Items.SingleOrDefault();
    }

    public async Task<ProviderIdentityActionResult> ExecuteIdentityActionAsync(
        ProviderAdapterContext context,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken)
    {
        var parameters = request.Parameters.ToDictionary(
            item => item.Key,
            item => item.Value,
            StringComparer.Ordinal);
        parameters["actionCode"] = request.ActionCode;
        parameters["targetExternalId"] = request.TargetExternalId;
        parameters["targetObjectType"] = request.TargetObjectType;
        parameters["expectedProviderVersion"] = request.ExpectedProviderVersion;
        parameters["idempotencyKey"] = request.IdempotencyKey;
        var result = await ExecuteAsync(
            context,
            "ExchangeOnline.Mailbox.Action.V1",
            parameters,
            cancellationToken);
        if (result.Error is not null)
        {
            throw ProviderError(result.Error);
        }

        var target = result.Items.SingleOrDefault()
            ?? throw new ProviderIdentityActionException(
                "mailboxValidationMissing",
                "Exchange heeft geen gevalideerde mailboxsnapshot teruggegeven.");
        return new ProviderIdentityActionResult(
            result.Status,
            target,
            result.Relationships,
            result.ProviderRequestIds,
            result.Status == "pendingExternal" ? "pendingExternal" : "succeeded",
            result.Status == "pendingExternal"
                ? "Exchangepropagatie is nog bezig; bounded polling heeft geen inconsistent write herhaald."
                : "De mailbox is na de providerwrite opnieuw gelezen en gevalideerd.");
    }

    private async Task<ExchangeCommandResult> ExecuteAsync(
        ProviderAdapterContext context,
        string operationCode,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        if (context.Session?.CredentialReference is not { Length: > 3 } userPrincipalName)
        {
            throw new ProviderAuthenticationException(
                "reauthenticationRequired",
                "De Exchange-sessie bevat geen bruikbare delegated accountbinding.",
                "reauthenticationRequired");
        }

        var token = await tokenProvider.AcquireAccessTokenAsync(context, cancellationToken);
        try
        {
            return await executor.ExecuteAsync(
                new ExchangeCommandRequest(
                    operationCode,
                    context.ExternalTenantId,
                    userPrincipalName,
                    token,
                    parameters),
                cancellationToken);
        }
        finally
        {
            token = string.Empty;
        }
    }

    private ProviderDiagnosticResult DiagnosticError(
        NormalizedProviderError error,
        ProviderAdapterContext context) =>
        new(
            error.Code == "tokenExpired" ? "reauthenticationRequired" : "degraded",
            Definition.Version,
            CapabilityRefreshService.ParseObservedState(context.Connection.ConfigurationJson) with
            {
                LiveWritesEnabled = false
            },
            [error.SafeMessage],
            DateTimeOffset.UtcNow);

    private static ProviderInventoryPage ErrorPage(
        string code,
        string message,
        bool retryable = false,
        int? retryAfterSeconds = null) =>
        new(
            [],
            null,
            null,
            new NormalizedProviderError(
                code switch
                {
                    "tokenExpired" or "reauthenticationRequired" => "authentication",
                    "exchangeWorkerIsolationRequired" or "exchangeWorkerUnavailable" => "configuration",
                    _ => "provider"
                },
                code,
                message,
                retryable,
                retryAfterSeconds,
                McopConstants.ExchangeProviderCode,
                null),
            false,
            true);

    private static ProviderIdentityActionException ProviderError(NormalizedProviderError error) =>
        new(error.Code, error.SafeMessage, error.Retryable, error.RetryAfterSeconds);
}

public sealed class PowerShellExchangeCommandExecutor(
    IConfiguration configuration,
    ExchangeBridgeLauncher launcher,
    ExchangeBridgeSessionPool sessionPool,
    ILogger<PowerShellExchangeCommandExecutor> logger) : IExchangeCommandExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Bovengrens voor gelogde bridge-diagnostiek.</summary>
    private const int DiagnosticsLogLimit = 2000;

    /// <summary>
    /// Maximale looptijd van één bridge-invocatie. De inventoryoperations schalen
    /// met MCOP_EXCHANGE_MAILBOX_PAGE_SIZE; verhoog beide samen. De ondergrens
    /// houdt een verkeerd ingestelde waarde bruikbaar voor een enkele actie.
    /// </summary>
    private readonly TimeSpan operationTimeout = TimeSpan.FromSeconds(
        int.TryParse(configuration["MCOP_EXCHANGE_WORKER_TIMEOUT_SECONDS"], out var configuredTimeout)
            ? Math.Clamp(configuredTimeout, 30, 900)
            : 120);

    /// <summary>
    /// Herkent tokens, secrets en wachtwoorden in vrije PowerShell-foutteksten.
    /// Diagnostiek gaat naar de serverlog, dus dit moet fail-closed redigeren.
    /// </summary>
    private static readonly Regex SecretLikeText = new(
        @"(?i)\b(?:bearer\s+[\w\-\.~\+/]+=*|eyJ[\w\-\.]+|(?:password|secret|token|credential|apikey|api[_-]?key)\s*[:=]\s*\S+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));
    private static readonly IReadOnlySet<string> AllowedOperations = new HashSet<string>(
        [
            "ExchangeOnline.Diagnostics.V1",
            "ExchangeOnline.Mailbox.Inventory.V1",
            "ExchangeOnline.Mailbox.Refresh.V1",
            "ExchangeOnline.Mailbox.Action.V1",
            McopConstants.ExchangeCollaborationInventoryOperationCode
        ],
        StringComparer.Ordinal);

    public async Task<ExchangeCommandResult> ExecuteAsync(
        ExchangeCommandRequest request,
        CancellationToken cancellationToken)
    {
        if (!AllowedOperations.Contains(request.OperationCode))
        {
            throw new ProviderIdentityActionException(
                "exchangeOperationNotAllowlisted",
                "De Exchangeoperation staat niet in de versioned allowlist.");
        }

        launcher.EnsureExecutionBoundary();
        if (sessionPool.CanReuse(request.OperationCode))
        {
            return await sessionPool.ExecuteAsync(request, operationTimeout, cancellationToken);
        }

        var start = launcher.CreateStartInfo(ExchangeBridgeLauncher.OneShotScript);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
            {
                throw WorkerUnavailable();
            }
        }
        catch (Exception exception) when (exception is not ProviderIdentityActionException)
        {
            throw WorkerUnavailable();
        }

        var outputTask = ReadBoundedAsync(process.StandardOutput, 16 * 1024 * 1024, cancellationToken);
        var errorTask = ReadBoundedAsync(process.StandardError, 8 * 1024, cancellationToken);
        var payload = JsonSerializer.Serialize(request, JsonOptions);
        await process.StandardInput.WriteAsync(payload.AsMemory(), cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(operationTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            logger.LogError(
                "Exchange bridge operation {OperationCode} exceeded the {TimeoutSeconds}s timeout and was terminated.",
                request.OperationCode,
                operationTimeout.TotalSeconds);
            throw new ProviderIdentityActionException(
                "exchangeWorkerTimeout",
                "De Exchange PowerShelloperation overschreed de veilige timeout.");
        }

        var output = await outputTask;
        var diagnostics = await errorTask;
        if (process.ExitCode != 0)
        {
            // Het clientcontract blijft generiek, maar serverside moet een echte
            // Exchangefout diagnosticeerbaar zijn; zonder deze regel was de
            // oorzaak van een exitcode niet te achterhalen.
            logger.LogError(
                "Exchange bridge operation {OperationCode} exited with {ExitCode}. Redacted diagnostics: {Diagnostics}",
                request.OperationCode,
                process.ExitCode,
                RedactDiagnostics(diagnostics));
            throw new ProviderIdentityActionException(
                "exchangeWorkerFailed",
                "De getypeerde Exchange PowerShelloperation is veilig mislukt.");
        }

        try
        {
            return JsonSerializer.Deserialize<ExchangeCommandResult>(output, JsonOptions)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new ProviderIdentityActionException(
                "exchangeWorkerContractInvalid",
                "De Exchangeworker gaf geen geldig genormaliseerd contract terug.");
        }
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        int limit,
        CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var builder = new StringBuilder();
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
            {
                return builder.ToString();
            }

            if (builder.Length + read > limit)
            {
                throw new ProviderIdentityActionException(
                    "exchangeWorkerOutputLimit",
                    "De Exchangeworker overschreed de veilige outputlimiet.");
            }

            builder.Append(buffer, 0, read);
        }
    }

    private static ProviderIdentityActionException WorkerUnavailable() =>
        new(
            "exchangeWorkerUnavailable",
            "De getypeerde Exchange PowerShellworker is niet beschikbaar.");

    private static string RedactDiagnostics(string diagnostics)
    {
        if (string.IsNullOrWhiteSpace(diagnostics))
        {
            return "(geen diagnostiek op stderr)";
        }

        string redacted;
        try
        {
            redacted = SecretLikeText.Replace(diagnostics, "[redacted]");
        }
        catch (RegexMatchTimeoutException)
        {
            return "(diagnostiek onderdrukt: redactie overschreed de tijdslimiet)";
        }

        redacted = redacted.ReplaceLineEndings(" ").Trim();
        return redacted.Length <= DiagnosticsLogLimit
            ? redacted
            : $"{redacted[..DiagnosticsLogLimit]}… (afgekapt)";
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Process already stopped.
        }
    }
}
