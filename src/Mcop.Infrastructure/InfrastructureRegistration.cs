using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Mcop.Infrastructure;

public static class InfrastructureRegistration
{
    public static IServiceCollection AddMcopInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var provider = configuration["MCOP_DATABASE_PROVIDER"]?.Trim().ToLowerInvariant()
            ?? (environment.EnvironmentName == "Testing" ? "sqlite" : "postgres");
        if (provider == "sqlite")
        {
            if (!environment.IsDevelopment() && environment.EnvironmentName != "Testing")
            {
                throw new InvalidOperationException(
                    "The SQLite provider is restricted to Development and Testing. Production requires PostgreSQL.");
            }

            var path = configuration["MCOP_SQLITE_PATH"] ?? "data/mcop-dev.db";
            var fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            services.AddDbContext<McopDbContext>(options => options.UseSqlite($"Data Source={fullPath}"));
        }
        else if (provider == "postgres")
        {
            var connection = configuration["MCOP_DATABASE_CONNECTION"];
            if (string.IsNullOrWhiteSpace(connection))
            {
                throw new InvalidOperationException("MCOP_DATABASE_CONNECTION is required for PostgreSQL.");
            }

            var passwordFile = configuration["MCOP_POSTGRES_PASSWORD_FILE"];
            if (!string.IsNullOrWhiteSpace(passwordFile))
            {
                var password = File.ReadAllText(passwordFile).Trim();
                connection = $"{connection.TrimEnd(';')};Password={password}";
            }

            services.AddDbContext<McopDbContext>(options => options.UseNpgsql(connection));
        }
        else
        {
            throw new InvalidOperationException($"Unsupported MCOP_DATABASE_PROVIDER '{provider}'.");
        }

        services.AddScoped<EfMcopStore>();
        services.AddScoped<IMcopStore>(provider => provider.GetRequiredService<EfMcopStore>());
        services.AddScoped<IProviderFoundationStore>(provider => provider.GetRequiredService<EfMcopStore>());
        services.AddScoped<IInventoryRunStore>(provider => provider.GetRequiredService<EfMcopStore>());
        services.AddScoped<IIdentityStore>(provider => provider.GetRequiredService<EfMcopStore>());
        services.AddScoped<ILicensingStore>(provider => provider.GetRequiredService<EfMcopStore>());
        services.AddScoped<IBulkLicensingStore>(provider => provider.GetRequiredService<EfMcopStore>());
        services.AddScoped<IWorkflowStore, EfWorkflowStore>();
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton(provider => PlatformReadinessOptions.FromConfiguration(
            configuration,
            environment));
        services.AddSingleton<IHostedLoopLivenessRegistry, HostedLoopLivenessRegistry>();
        services.AddSingleton<IPlatformReadinessDependencyProbe, PlatformReadinessDependencyProbe>();
        services.AddSingleton<PlatformReadinessService>();
        services.AddSingleton<ISecretProtector, AesGcmSecretProtector>();
        services.AddHttpClient("mcop-graph", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(45);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MCOP/1.3 collaboration-read");
        }).RemoveAllLoggers();
        services.AddHttpClient("mcop-graph-reports", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(45);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MCOP/1.3 collaboration-reports");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false
        }).RemoveAllLoggers();
        services.AddHttpClient("mcop-azure", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(45);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MCOP/0.6 azure-operations");
        }).RemoveAllLoggers();
        services.AddScoped<GraphAuthorizationClient>();
        services.AddScoped<IGraphAuthorizationClient>(
            provider => provider.GetRequiredService<GraphAuthorizationClient>());
        services.AddScoped<IGraphTokenProvider>(
            provider => provider.GetRequiredService<GraphAuthorizationClient>());
        services.AddScoped<ExchangeAuthorizationClient>();
        services.AddScoped<IExchangeAuthorizationClient>(
            provider => provider.GetRequiredService<ExchangeAuthorizationClient>());
        services.AddScoped<IExchangeTokenProvider>(
            provider => provider.GetRequiredService<ExchangeAuthorizationClient>());
        services.AddScoped<AzureAuthorizationClient>();
        services.AddScoped<IAzureAuthorizationClient>(
            provider => provider.GetRequiredService<AzureAuthorizationClient>());
        services.AddScoped<IAzureTokenProvider>(
            provider => provider.GetRequiredService<AzureAuthorizationClient>());
        services.AddSingleton<ExchangeBridgeLauncher>();
        services.AddSingleton<ExchangeBridgeSessionPool>();
        services.AddScoped<IExchangeCommandExecutor, PowerShellExchangeCommandExecutor>();
        services.AddScoped<IProviderAdapter, MockFoundationProviderAdapter>();
        services.AddScoped<MockMicrosoftGraphProviderAdapter>();
        services.AddScoped<GraphRestProviderAdapter>();
        services.AddScoped<IProviderAdapter, TenantRoutedGraphProviderAdapter>();
        services.AddScoped<MockExchangeProviderAdapter>();
        services.AddScoped<ExchangePowerShellProviderAdapter>();
        services.AddScoped<IProviderAdapter, TenantRoutedExchangeProviderAdapter>();
        services.AddScoped<MockAzureProviderAdapter>();
        services.AddScoped<AzureRestProviderAdapter>();
        services.AddScoped<IProviderAdapter, TenantRoutedAzureProviderAdapter>();
        services.AddScoped<IProviderAdapter, HybridAdProviderAdapter>();
        services.AddScoped<IProviderRegistry, ProviderRegistry>();
        services.AddScoped<ICapabilityRefreshService, CapabilityRefreshService>();
        services.AddSingleton<ILiveWriteControlReader, ConfigurationLiveWriteControlReader>();
        services.AddScoped<IWriteReadinessService, WriteReadinessService>();
        services.AddScoped<M1PlatformService>();
        services.AddScoped<M2PlatformService>();
        services.AddScoped<M3IdentityService>();
        services.AddScoped<M4LicensingService>();
        services.AddScoped<M5ExchangeService>();
        services.AddScoped<M6AzureService>();
        services.AddScoped<M7WorkflowService>();
        services.AddScoped<HealthFindingEngine>();
        services.AddScoped<M8GovernanceService>();
        services.AddScoped<M9OperationsService>();
        services.AddScoped<OperationsPlatformService>();
        services.AddScoped<IdentityGovernanceService>();
        services.AddScoped<CollaborationService>();
        services.AddScoped<DeviceService>();
        services.AddScoped<AzureGovernanceService>();
        services.AddScoped<SecurityOperationsService>();
        services.AddScoped<ConfigurationRecoveryService>();
        services.AddScoped<IntelligenceService>();
        services.AddScoped<TenancyHybridService>();
        services.AddScoped<PlatformSetupService>();
        services.AddSingleton<AuditIntegrityProjectionCache>();
        services.AddSingleton<OperationalExportStorage>();
        services.AddScoped<IWorkflowOperationExecutor, WorkflowOperationExecutor>();
        services.AddScoped<ActionDispatchService>();
        services.AddScoped<BulkLicensingService>();
        services.AddScoped<WorkerControlService>();
        services.AddHostedService<InventoryRunWorker>();
        services.AddHostedService<IdentityActionWorker>();
        services.AddHostedService<WorkflowRunWorker>();
        services.AddHostedService<OperationalExportWorker>();
        services.AddHostedService<OperationsPlatformWorker>();
        services.AddHostedService<SetupCompletionWorker>();
        return services;
    }

    public static async Task InitializeMcopDatabaseAsync(
        this IServiceProvider services,
        string profile,
        CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<McopDbContext>();
        if (context.Database.IsSqlite())
        {
            await context.Database.EnsureCreatedAsync(cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                """
                CREATE TRIGGER IF NOT EXISTS audit_events_no_update
                BEFORE UPDATE ON events
                BEGIN
                    SELECT RAISE(ABORT, 'audit events are append-only');
                END;
                CREATE TRIGGER IF NOT EXISTS audit_events_no_delete
                BEFORE DELETE ON events
                BEGIN
                    SELECT RAISE(ABORT, 'audit events are append-only');
                END;
                CREATE TRIGGER IF NOT EXISTS change_records_no_update
                BEFORE UPDATE ON change_records
                BEGIN
                    SELECT RAISE(ABORT, 'change records are append-only');
                END;
                CREATE TRIGGER IF NOT EXISTS change_records_no_delete
                BEFORE DELETE ON change_records
                BEGIN
                    SELECT RAISE(ABORT, 'change records are append-only');
                END;
                CREATE TRIGGER IF NOT EXISTS evidence_chain_events_no_update
                BEFORE UPDATE ON evidence_chain_events
                BEGIN
                    SELECT RAISE(ABORT, 'security evidence chain events are append-only');
                END;
                CREATE TRIGGER IF NOT EXISTS evidence_chain_events_no_delete
                BEFORE DELETE ON evidence_chain_events
                BEGIN
                    SELECT RAISE(ABORT, 'security evidence chain events are append-only');
                END;
                CREATE TRIGGER IF NOT EXISTS approved_baselines_no_update
                BEFORE UPDATE ON baselines
                WHEN OLD.Status = 'approved'
                BEGIN
                    SELECT RAISE(ABORT, 'approved configuration baselines are immutable');
                END;
                CREATE TRIGGER IF NOT EXISTS approved_baselines_no_delete
                BEFORE DELETE ON baselines
                WHEN OLD.Status = 'approved'
                BEGIN
                    SELECT RAISE(ABORT, 'approved configuration baselines are immutable');
                END;
                CREATE TRIGGER IF NOT EXISTS intelligence_terminal_runs_no_update
                BEFORE UPDATE ON runs
                WHEN OLD.Status IN ('succeeded', 'failed', 'cancelled')
                BEGIN
                    SELECT RAISE(ABORT, 'terminal intelligence runs are immutable');
                END;
                CREATE TRIGGER IF NOT EXISTS intelligence_terminal_runs_no_delete
                BEFORE DELETE ON runs
                WHEN OLD.Status IN ('succeeded', 'failed', 'cancelled')
                BEGIN
                    SELECT RAISE(ABORT, 'terminal intelligence runs are immutable');
                END;
                """,
                cancellationToken);
        }
        else
        {
            var migrationConfiguration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            var migrationOnly = bool.TryParse(
                    migrationConfiguration["MCOP_MIGRATION_ONLY"],
                    out var configuredMigrationOnly)
                && configuredMigrationOnly;
            var targetMigration = migrationConfiguration["MCOP_DATABASE_TARGET_MIGRATION"];
            if (!string.IsNullOrWhiteSpace(targetMigration) && !migrationOnly)
            {
                throw new InvalidOperationException(
                    "MCOP_DATABASE_TARGET_MIGRATION is allowed only with MCOP_MIGRATION_ONLY=true.");
            }

            if (string.IsNullOrWhiteSpace(targetMigration))
            {
                await context.Database.MigrateAsync(cancellationToken);
            }
            else
            {
                await context.GetInfrastructure()
                    .GetRequiredService<IMigrator>()
                    .MigrateAsync(targetMigration, cancellationToken);
            }

            if (migrationOnly)
            {
                return;
            }
        }

        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var autoBootstrapMock = !bool.TryParse(
                configuration["MCOP_AUTO_BOOTSTRAP_MOCK"],
                out var configuredAutoBootstrap)
            || configuredAutoBootstrap;
        var provisionMock = string.Equals(profile, "mock", StringComparison.OrdinalIgnoreCase)
            && autoBootstrapMock;
        var provisionDemo = bool.TryParse(
                configuration["MCOP_ENABLE_DEMO"],
                out var explicitlyEnabledDemo)
            && explicitlyEnabledDemo;
        if (provisionMock || provisionDemo)
        {
            var demoScale = int.TryParse(
                    configuration["MCOP_DEMO_SCALE"],
                    out var configuredDemoScale)
                    ? Math.Clamp(configuredDemoScale, 1, 40)
                    : 1;
            await MockTenantSeeder.SeedAsync(
                context,
                configuration["MCOP_MOCK_SCENARIO"] ?? "healthy",
                demoScale,
                cancellationToken);
            var capabilityRefresh = scope.ServiceProvider.GetRequiredService<ICapabilityRefreshService>();
            await capabilityRefresh.RefreshAsync(
                McopConstants.MockTenantId,
                McopConstants.MockActorId,
                [McopConstants.CloudAdministratorRole, McopConstants.PlatformAdministratorRole],
                (await context.Tenants.SingleAsync(
                    item => item.Id == McopConstants.MockTenantId,
                    cancellationToken)).Mode,
                cancellationToken);
            await capabilityRefresh.RefreshAsync(
                McopConstants.MockCustomerTenantId,
                McopConstants.MockActorId,
                [McopConstants.CloudAdministratorRole, McopConstants.PlatformAdministratorRole],
                (await context.Tenants.SingleAsync(
                    item => item.Id == McopConstants.MockCustomerTenantId,
                    cancellationToken)).Mode,
                cancellationToken);
        }

        await PlatformSetupService.EnsureSetupStateAsync(
            context,
            profile,
            autoBootstrapMock,
            cancellationToken);
    }
}
