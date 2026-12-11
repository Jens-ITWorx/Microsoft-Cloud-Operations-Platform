using Mcop.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mcop.Integration.Tests;

public class McopWebApplicationFactory : WebApplicationFactory<Program>
{
    public const string WorkerSecret = "integration-only-worker-key-0000000001";
    private readonly SqliteConnection? keeperConnection;
    private readonly string connectionString;
    private readonly bool usePostgres = PostgresTestDatabase.Enabled;
    private readonly bool keepPostgresDatabase;
    private readonly string scenario;
    private readonly bool autoBootstrapMock;
    private readonly string profile;
    private readonly string? bootstrapTokenFile;
    private readonly bool requireBootstrapToken;
    private readonly string? dataProtectionKeyFile;
    private readonly IReadOnlyDictionary<string, string?> configurationOverrides;
    private readonly bool disableIdentityActionWorker;
    private readonly string exportPath = Path.Combine(
        Path.GetTempPath(),
        $"mcop-test-exports-{Guid.NewGuid():N}");

    public McopWebApplicationFactory() : this("healthy")
    {
    }

    internal McopWebApplicationFactory(
        string scenario,
        string? databasePath = null,
        bool autoBootstrapMock = true,
        string profile = "mock",
        string? bootstrapTokenFile = null,
        bool requireBootstrapToken = false,
        string? dataProtectionKeyFile = null,
        IReadOnlyDictionary<string, string?>? configurationOverrides = null,
        bool disableIdentityActionWorker = false)
    {
        this.scenario = scenario;
        this.autoBootstrapMock = autoBootstrapMock;
        this.profile = profile;
        this.bootstrapTokenFile = bootstrapTokenFile;
        this.requireBootstrapToken = requireBootstrapToken;
        this.dataProtectionKeyFile = dataProtectionKeyFile;
        this.configurationOverrides = configurationOverrides
            ?? new Dictionary<string, string?>();
        this.disableIdentityActionWorker = disableIdentityActionWorker;
        // Een testpad wordt door meerdere opeenvolgende factories hergebruikt om
        // een herstart te simuleren; die database mag niet bij de eerste dispose
        // verdwijnen. De wegwerpcontainer ruimt hem na de gate op.
        keepPostgresDatabase = databasePath is not null;
        if (usePostgres)
        {
            // Een testpad betekent "deze database moet een herstart overleven";
            // dat vertaalt naar een stabiele databasenaam in plaats van een pad.
            connectionString = PostgresTestDatabase.CreateDatabase(databasePath);
        }
        else if (databasePath is null)
        {
            connectionString = $"Data Source=mcop-tests-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
            keeperConnection = new SqliteConnection(connectionString);
            keeperConnection.Open();
        }
        else
        {
            // File-backed restart tests run beside other xUnit classes. Disabling
            // pooling lets each factory release only its own database without a
            // process-wide ClearAllPools call that can invalidate active statements
            // in an unrelated concurrent test.
            connectionString = $"Data Source={databasePath};Cache=Shared;Pooling=False";
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Minimal-hosting leest enkele beveiligingskritieke waarden al tijdens
        // Program.cs-opbouw. UseSetting zorgt dat een aangevraagd live-profiel
        // en OIDC/public-origin overrides niet pas ná die bootstrap als
        // IConfiguration zichtbaar worden; anders testte de factory ongemerkt
        // een mock-startup met live serviceconfiguratie.
        builder.UseSetting("MCOP_PROFILE", profile);
        builder.UseSetting("MCOP_ALLOW_MOCK_AUTH", (profile == "mock").ToString());
        builder.UseSetting("MCOP_AUTO_BOOTSTRAP_MOCK", autoBootstrapMock.ToString());
        builder.UseSetting(
            "MCOP_PUBLIC_ORIGIN",
            profile == "mock" ? "http://localhost:3000" : "https://localhost");
        builder.UseSetting("MCOP_ALLOWED_HOSTS", "localhost");
        if (usePostgres)
        {
            builder.UseSetting("MCOP_DATABASE_PROVIDER", "postgres");
            builder.UseSetting("MCOP_DATABASE_CONNECTION", connectionString);
        }

        foreach (var (key, value) in configurationOverrides)
        {
            if (value is not null)
            {
                builder.UseSetting(key, value);
            }
        }
        builder.UseEnvironment("Testing");
        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            if (string.Equals(
                    Environment.GetEnvironmentVariable("MCOP_TEST_CONSOLE_LOG"),
                    "true",
                    StringComparison.OrdinalIgnoreCase))
            {
                logging.AddSimpleConsole(options => options.SingleLine = true);
                logging.SetMinimumLevel(LogLevel.Error);
            }
        });
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MCOP_PROFILE"] = profile,
                ["MCOP_ALLOW_MOCK_AUTH"] = (profile == "mock").ToString(),
                ["MCOP_AUTO_BOOTSTRAP_MOCK"] = autoBootstrapMock.ToString(),
                ["MCOP_BOOTSTRAP_TOKEN_FILE"] = bootstrapTokenFile,
                ["MCOP_REQUIRE_BOOTSTRAP_TOKEN"] = requireBootstrapToken.ToString(),
                ["MCOP_DATA_PROTECTION_KEY_FILE"] = dataProtectionKeyFile,
                ["MCOP_PUBLIC_ORIGIN"] = profile == "mock"
                    ? "http://localhost:3000"
                    : "https://localhost",
                ["MCOP_ALLOWED_HOSTS"] = "localhost",
                ["MCOP_DATABASE_PROVIDER"] = usePostgres ? "postgres" : "sqlite",
                ["MCOP_SQLITE_PATH"] = "data/ignored-test.db",
                ["MCOP_DATABASE_CONNECTION"] = usePostgres ? connectionString : null,
                ["MCOP_WORKER_SECRET"] = WorkerSecret,
                ["MCOP_READINESS_REQUIRE_EXTERNAL_WORKER"] = "false",
                ["MCOP_READINESS_REQUIRE_PERSISTENT_KEYRING"] = "false",
                ["MCOP_MOCK_SCENARIO"] = scenario,
                ["MCOP_EXPORT_PATH"] = exportPath
            });
            configuration.AddInMemoryCollection(configurationOverrides);
        });
        builder.ConfigureServices(services =>
        {
            if (disableIdentityActionWorker)
            {
                var workerDescriptors = services
                    .Where(item => item.ServiceType == typeof(IHostedService)
                        && item.ImplementationType == typeof(IdentityActionWorker))
                    .ToArray();
                foreach (var descriptor in workerDescriptors)
                {
                    services.Remove(descriptor);
                }
            }

            if (usePostgres)
            {
                // AddMcopInfrastructure heeft de Npgsql-provider al geregistreerd
                // op basis van de bovenstaande instellingen. Een tweede registratie
                // zou een tweede providerimplementatie in dezelfde container zetten.
                return;
            }

            services.RemoveAll<DbContextOptions<McopDbContext>>();
            services.RemoveAll<McopDbContext>();
            services.AddDbContext<McopDbContext>(options => options.UseSqlite(connectionString));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            keeperConnection?.Dispose();
            if (usePostgres && !keepPostgresDatabase)
            {
                PostgresTestDatabase.DropDatabase(connectionString);
            }

            if (Directory.Exists(exportPath))
            {
                Directory.Delete(exportPath, recursive: true);
            }
        }
    }
}
