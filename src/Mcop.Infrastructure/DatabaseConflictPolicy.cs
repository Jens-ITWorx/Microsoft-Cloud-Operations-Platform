using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mcop.Infrastructure;

/// <summary>
/// Bounded retry voor PostgreSQL-conflicten die uitsluitend uit gelijktijdigheid
/// voortkomen. De platformschrijfpaden draaien op <see cref="System.Data.IsolationLevel.Serializable"/>
/// met handmatige transacties, waardoor de retrying execution strategy van
/// Npgsql niet bruikbaar is; deze policy vult dat gat.
///
/// Een operatie mag hier alleen doorheen wanneer zij haar volledige state binnen
/// de transactie opnieuw afleidt. Alle huidige aanroepers claimen of muteren op
/// basis van een verse read en zijn daarmee idempotent per poging.
/// </summary>
public static class DatabaseConflictPolicy
{
    private const int MaximumAttempts = 4;
    private const int BaseDelayMilliseconds = 20;

    /// <summary>Serialization failure — de transactie kan veilig opnieuw.</summary>
    private const string SerializationFailure = "40001";

    /// <summary>Deadlock detected — PostgreSQL koos een slachtoffer; opnieuw is veilig.</summary>
    private const string DeadlockDetected = "40P01";

    public static async Task<T> ExecuteAsync<T>(
        McopDbContext context,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(cancellationToken);
            }
            catch (Exception exception) when (attempt < MaximumAttempts && IsTransientConflict(exception))
            {
                // De mislukte transactie liet getrackte, deels gemuteerde entities
                // achter; een volgende poging moet vanaf een schone tracker lezen.
                context.ChangeTracker.Clear();
                await Task.Delay(
                    TimeSpan.FromMilliseconds(BaseDelayMilliseconds * (1 << (attempt - 1))),
                    cancellationToken);
            }
        }
    }

    public static async Task ExecuteAsync(
        McopDbContext context,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken) =>
        await ExecuteAsync<object?>(
            context,
            async token =>
            {
                await operation(token);
                return null;
            },
            cancellationToken);

    /// <summary>
    /// Herkent een gelijktijdigheidsconflict, ook wanneer EF Core het in een
    /// <see cref="DbUpdateException"/> heeft verpakt.
    /// </summary>
    public static bool IsTransientConflict(Exception? exception)
    {
        for (var candidate = exception; candidate is not null; candidate = candidate.InnerException)
        {
            if (candidate is PostgresException postgres
                && postgres.SqlState is SerializationFailure or DeadlockDetected)
            {
                return true;
            }
        }

        return false;
    }
}
