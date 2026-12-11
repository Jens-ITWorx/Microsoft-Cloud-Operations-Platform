using Mcop.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mcop.Integration.Tests;

/// <summary>
/// Draait de integratiesuite tegen een echte PostgreSQL wanneer
/// <c>MCOP_TEST_POSTGRES_CONNECTION</c> is gezet. Zonder die variabele blijft
/// alles op de bestaande SQLite-testprovider draaien, zodat de native gate geen
/// Docker nodig heeft.
///
/// De datalaag splitst op verschillende plaatsen bewust tussen SQLite en
/// PostgreSQL. Alleen deze modus bewijst dat de PostgreSQL-tak — de tak die in
/// productie draait — daadwerkelijk klopt.
///
/// Elke testdatabase wordt gekloond uit één gemigreerd sjabloon. Migreren kost
/// seconden, <c>CREATE DATABASE ... TEMPLATE</c> kost milliseconden.
/// </summary>
internal static class PostgresTestDatabase
{
    private const string ConnectionVariable = "MCOP_TEST_POSTGRES_CONNECTION";
    private const string TemplateDatabase = "mcop_test_template";
    private const string DatabasePrefix = "mcop_test_";

    private static readonly Lock Gate = new();
    private static readonly SemaphoreSlim TemplateGate = new(1, 1);
    private static bool templateReady;

    /// <summary>De beheerderverbinding, of null wanneer deze modus uit staat.</summary>
    public static string? AdminConnectionString =>
        Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 } value
            ? value
            : null;

    public static bool Enabled => AdminConnectionString is not null;

    /// <summary>
    /// Levert een verbindingsreeks naar een verse, gemigreerde database.
    /// Dezelfde <paramref name="stableKey"/> levert dezelfde database op, zodat
    /// tests die een herstart simuleren hun gegevens terugvinden.
    /// </summary>
    public static string CreateDatabase(string? stableKey)
    {
        var admin = AdminConnectionString
            ?? throw new InvalidOperationException($"{ConnectionVariable} is niet gezet.");
        EnsureTemplate(admin);

        var name = stableKey is null
            ? $"{DatabasePrefix}{Guid.NewGuid():N}"
            : $"{DatabasePrefix}{StableSuffix(stableKey)}";
        lock (Gate)
        {
            using var connection = new NpgsqlConnection(admin);
            connection.Open();
            if (stableKey is null || !DatabaseExists(connection, name))
            {
                Execute(connection, $"""CREATE DATABASE "{name}" TEMPLATE "{TemplateDatabase}";""");
            }
        }

        return WithDatabase(admin, name);
    }

    public static void DropDatabase(string connectionString)
    {
        var admin = AdminConnectionString;
        if (admin is null)
        {
            return;
        }

        var name = new NpgsqlConnectionStringBuilder(connectionString).Database;
        if (string.IsNullOrEmpty(name) || !name.StartsWith(DatabasePrefix, StringComparison.Ordinal))
        {
            return;
        }

        NpgsqlConnection.ClearAllPools();
        try
        {
            using var connection = new NpgsqlConnection(admin);
            connection.Open();
            Execute(connection, $"""DROP DATABASE IF EXISTS "{name}" WITH (FORCE);""");
        }
        catch (NpgsqlException)
        {
            // Een achtergebleven database in een wegwerpcontainer mag een test
            // niet laten falen; de container wordt na de gate verwijderd.
        }
    }

    private static void EnsureTemplate(string admin)
    {
        if (Volatile.Read(ref templateReady))
        {
            return;
        }

        TemplateGate.Wait();
        try
        {
            if (templateReady)
            {
                return;
            }

            using (var connection = new NpgsqlConnection(admin))
            {
                connection.Open();
                Execute(connection, $"""DROP DATABASE IF EXISTS "{TemplateDatabase}" WITH (FORCE);""");
                Execute(connection, $"""CREATE DATABASE "{TemplateDatabase}";""");
            }

            var options = new DbContextOptionsBuilder<McopDbContext>()
                .UseNpgsql(WithDatabase(admin, TemplateDatabase))
                .Options;
            using (var context = new McopDbContext(options))
            {
                context.Database.Migrate();
            }

            NpgsqlConnection.ClearAllPools();
            Volatile.Write(ref templateReady, true);
        }
        finally
        {
            TemplateGate.Release();
        }
    }

    private static bool DatabaseExists(NpgsqlConnection connection, string name)
    {
        using var command = new NpgsqlCommand(
            "SELECT 1 FROM pg_database WHERE datname = @name;",
            connection);
        command.Parameters.AddWithValue("name", name);
        return command.ExecuteScalar() is not null;
    }

    private static void Execute(NpgsqlConnection connection, string sql)
    {
        using var command = new NpgsqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }

    private static string WithDatabase(string connectionString, string database) =>
        new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = database,
            Pooling = true,
            // De suite draait tientallen geisoleerde databases naast elkaar. Zonder
            // deze grens claimt elke pool tot honderd verbindingen en loopt de
            // server tegen max_connections aan.
            MaxPoolSize = 8,
            Timeout = 30
        }.ConnectionString;

    /// <summary>
    /// Zet een testpad om in een stabiele, geldige databasenaam. PostgreSQL staat
    /// maximaal 63 tekens toe, dus een hash in plaats van het pad zelf.
    /// </summary>
    private static string StableSuffix(string key) =>
        Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(key)))[..32]
            .ToLowerInvariant();
}
