using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mcop.Infrastructure;

/// <summary>
/// Bouwt het opstartprofiel voor een Exchange PowerShellbridge. Beide bridges —
/// de eenmalige en de herbruikbare — starten via dezelfde geharde configuratie,
/// zodat er geen tweede, afwijkend opstartpad kan ontstaan.
/// </summary>
public sealed class ExchangeBridgeLauncher(
    IConfiguration configuration,
    IHostEnvironment environment)
{
    public const string OneShotScript = "Invoke-McopExchangeBridge.ps1";
    public const string SessionScript = "Invoke-McopExchangeBridgeSession.ps1";

    public void EnsureExecutionBoundary()
    {
        if (environment.IsDevelopment() || environment.EnvironmentName == "Testing")
        {
            return;
        }

        if (!string.Equals(
                configuration["MCOP_EXCHANGE_EXECUTION_BOUNDARY"],
                "isolated-worker-v1",
                StringComparison.Ordinal))
        {
            throw new ProviderIdentityActionException(
                "exchangeWorkerIsolationRequired",
                "Live Exchange-uitvoering vereist een expliciet geconfigureerde geïsoleerde workerboundary.");
        }
    }

    public ProcessStartInfo CreateStartInfo(string scriptFileName)
    {
        var executable = configuration["MCOP_EXCHANGE_POWERSHELL_PATH"] ?? "pwsh";
        var configured = configuration["MCOP_EXCHANGE_BRIDGE_PATH"];
        var directory = configured is { Length: > 0 }
            ? Path.GetDirectoryName(Path.GetFullPath(configured))
            : Path.Combine(
                environment.ContentRootPath,
                "powershell",
                "Providers",
                "Mcop.Provider.Exchange");
        var script = Path.GetFullPath(Path.Combine(
            directory ?? throw new ProviderIdentityActionException(
                "exchangeWorkerUnavailable",
                "De getypeerde Exchange PowerShellbridge is niet geïnstalleerd."),
            scriptFileName));
        if (!File.Exists(script))
        {
            throw new ProviderIdentityActionException(
                "exchangeWorkerUnavailable",
                "De getypeerde Exchange PowerShellbridge is niet geïnstalleerd.");
        }

        var start = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        // Het contract tussen API en bridge is UTF-8 JSON. Zonder deze expliciete
        // keuze volgt .NET de consolecodepagina van het host-OS en kan niet-ASCII
        // in namen of foutteksten onderweg beschadigen.
        start.StandardInputEncoding = new UTF8Encoding(false);
        start.StandardOutputEncoding = new UTF8Encoding(false);
        start.StandardErrorEncoding = new UTF8Encoding(false);
        start.Environment.Clear();
        start.Environment["HOME"] = Path.GetTempPath();
        start.Environment["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
        if (configuration["MCOP_EXCHANGE_PSMODULE_PATH"] is { Length: > 0 } modulePath)
        {
            start.Environment["PSModulePath"] = modulePath;
        }

        return start;
    }
}

/// <summary>
/// Houdt hooguit één levend bridge-proces per tenant en account aan, zodat
/// opeenvolgende alleen-lezen operations niet elk een nieuwe
/// <c>Connect-ExchangeOnline</c> van seconden betalen.
///
/// Dit is standaard uitgeschakeld. Het eenmalige pad garandeert structureel dat
/// geen Exchange-sessie langer leeft dan één operation; hergebruik vervangt die
/// structurele garantie door een afgedwongen invariant:
///
///   1. elk verzoek draagt het volledige accesstoken dat de adapter zojuist heeft
///      opgehaald, en de PowerShellmodule weigert het verzoek wanneer tenant,
///      account of token afwijkt van de sessie waarmee is verbonden;
///   2. deze pool recyclet daarnaast zelf zodra de tokenvingerafdruk wijzigt, en
///      begrenst zowel de inactieve als de totale levensduur;
///   3. muterende operations gebruiken nooit een hergebruikte sessie.
///
/// Zet <c>MCOP_EXCHANGE_BRIDGE_REUSE=true</c> pas na validatie tegen de eigen
/// tenant; verhoog dan ook <c>MCOP_EXCHANGE_MAILBOX_PAGE_SIZE</c>.
/// </summary>
public sealed class ExchangeBridgeSessionPool(
    ExchangeBridgeLauncher launcher,
    IConfiguration configuration,
    ILogger<ExchangeBridgeSessionPool> logger) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Muterende operations blijven altijd op een verse, eenmalige sessie.</summary>
    private static readonly IReadOnlySet<string> ReusableOperations = new HashSet<string>(
        [
            "ExchangeOnline.Diagnostics.V1",
            "ExchangeOnline.Mailbox.Inventory.V1",
            "ExchangeOnline.Mailbox.Refresh.V1",
            McopConstants.ExchangeCollaborationInventoryOperationCode
        ],
        StringComparer.Ordinal);

    private static readonly TimeSpan MaximumIdle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaximumLifetime = TimeSpan.FromMinutes(20);

    private readonly ConcurrentDictionary<string, BridgeSession> sessions = new(StringComparer.Ordinal);
    private readonly bool enabled = configuration["MCOP_EXCHANGE_BRIDGE_REUSE"] is { Length: > 0 } value
        && bool.TryParse(value, out var parsed)
        && parsed;

    public bool CanReuse(string operationCode) =>
        enabled && ReusableOperations.Contains(operationCode);

    public async Task<ExchangeCommandResult> ExecuteAsync(
        ExchangeCommandRequest request,
        TimeSpan operationTimeout,
        CancellationToken cancellationToken)
    {
        launcher.EnsureExecutionBoundary();
        var key = $"{request.TenantId}\n{request.UserPrincipalName}";
        var fingerprint = Fingerprint(request.TenantId, request.UserPrincipalName, request.AccessToken);
        var session = sessions.GetOrAdd(key, _ => new BridgeSession());
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!session.IsUsable(fingerprint, MaximumIdle, MaximumLifetime))
            {
                await session.ResetAsync(launcher, fingerprint);
            }

            try
            {
                return await session.SendAsync(request, operationTimeout, cancellationToken);
            }
            catch (Exception exception)
            {
                // Fail-closed en zonder uitzondering: na elke onderbroken uitwisseling
                // staat het regelgebaseerde protocol niet meer synchroon, ook wanneer
                // de onderbreking een timeout of een annulering was. Een volgend
                // verzoek zou dan het antwoord op het vorige lezen.
                await session.TerminateAsync();
                if (exception is OperationCanceledException
                    && !cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(
                        "Reusable Exchange bridge exceeded the {TimeoutSeconds}s timeout for operation {OperationCode}.",
                        operationTimeout.TotalSeconds,
                        request.OperationCode);
                    throw new ProviderIdentityActionException(
                        "exchangeWorkerTimeout",
                        "De Exchange PowerShelloperation overschreed de veilige timeout.");
                }

                if (exception is not OperationCanceledException)
                {
                    logger.LogWarning(
                        "Reusable Exchange bridge for operation {OperationCode} failed and was recycled.",
                        request.OperationCode);
                }

                throw;
            }
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in sessions.Values)
        {
            await session.TerminateAsync();
            session.Gate.Dispose();
        }

        sessions.Clear();
    }

    private static string Fingerprint(string tenantId, string userPrincipalName, string accessToken) =>
        Convert.ToHexString(
                SHA256.HashData(
                    Encoding.UTF8.GetBytes($"{tenantId}\n{userPrincipalName}\n{accessToken}")))
            .ToLowerInvariant();

    private sealed class BridgeSession
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        private Process? process;
        private string? fingerprint;
        private DateTimeOffset startedAt;
        private DateTimeOffset lastUsedAt;

        public bool IsUsable(string expectedFingerprint, TimeSpan maximumIdle, TimeSpan maximumLifetime)
        {
            if (process is null || process.HasExited)
            {
                return false;
            }

            if (!string.Equals(fingerprint, expectedFingerprint, StringComparison.Ordinal))
            {
                return false;
            }

            var now = DateTimeOffset.UtcNow;
            return now - lastUsedAt <= maximumIdle && now - startedAt <= maximumLifetime;
        }

        public async Task ResetAsync(ExchangeBridgeLauncher launcher, string newFingerprint)
        {
            await TerminateAsync();
            var start = launcher.CreateStartInfo(ExchangeBridgeLauncher.SessionScript);
            var started = new Process { StartInfo = start };
            try
            {
                if (!started.Start())
                {
                    throw new ProviderIdentityActionException(
                        "exchangeWorkerUnavailable",
                        "De getypeerde Exchange PowerShellworker is niet beschikbaar.");
                }
            }
            catch (Exception exception) when (exception is not ProviderIdentityActionException)
            {
                started.Dispose();
                throw new ProviderIdentityActionException(
                    "exchangeWorkerUnavailable",
                    "De getypeerde Exchange PowerShellworker is niet beschikbaar.");
            }

            process = started;
            fingerprint = newFingerprint;
            startedAt = DateTimeOffset.UtcNow;
            lastUsedAt = startedAt;
        }

        public async Task<ExchangeCommandResult> SendAsync(
            ExchangeCommandRequest request,
            TimeSpan operationTimeout,
            CancellationToken cancellationToken)
        {
            var live = process
                ?? throw new ProviderIdentityActionException(
                    "exchangeWorkerUnavailable",
                    "De getypeerde Exchange PowerShellworker is niet beschikbaar.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(operationTimeout);
            var payload = JsonSerializer.Serialize(request, JsonOptions);
            await live.StandardInput.WriteLineAsync(payload.AsMemory(), timeout.Token);
            await live.StandardInput.FlushAsync(timeout.Token);

            var line = await live.StandardOutput.ReadLineAsync(timeout.Token)
                ?? throw new ProviderIdentityActionException(
                    "exchangeWorkerContractInvalid",
                    "De Exchangeworker gaf geen genormaliseerd contract terug.");
            lastUsedAt = DateTimeOffset.UtcNow;

            BridgeEnvelope? envelope;
            try
            {
                envelope = JsonSerializer.Deserialize<BridgeEnvelope>(line, JsonOptions);
            }
            catch (JsonException)
            {
                throw new ProviderIdentityActionException(
                    "exchangeWorkerContractInvalid",
                    "De Exchangeworker gaf geen geldig genormaliseerd contract terug.");
            }

            if (envelope is null || !envelope.Ok || envelope.Result is null)
            {
                throw new ProviderIdentityActionException(
                    "exchangeWorkerFailed",
                    "De getypeerde Exchange PowerShelloperation is veilig mislukt.");
            }

            return envelope.Result;
        }

        public async Task TerminateAsync()
        {
            var live = process;
            process = null;
            fingerprint = null;
            if (live is null)
            {
                return;
            }

            try
            {
                if (!live.HasExited)
                {
                    live.StandardInput.Close();
                    using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await live.WaitForExitAsync(grace.Token);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or IOException)
            {
                try
                {
                    live.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Het proces was al gestopt.
                }
            }
            finally
            {
                live.Dispose();
            }
        }
    }

    private sealed record BridgeEnvelope(bool Ok, ExchangeCommandResult? Result, string? Error);
}
