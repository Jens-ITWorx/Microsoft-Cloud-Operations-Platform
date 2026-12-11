using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Mcop.Infrastructure;

/// <summary>
/// Ordenen en begrenzen dat op beide ondersteunde providers hetzelfde resultaat
/// geeft. De SQLite-provider kan <see cref="DateTimeOffset"/> niet vertalen naar
/// een sorteerbare kolomexpressie; PostgreSQL kan dat wel. Zonder deze grens
/// werd overal de volledige tabel geladen om er een handvol rijen uit te nemen,
/// ook in productie.
/// </summary>
public static class PortableQuery
{
    public static async Task<List<T>> LatestAsync<T>(
        DatabaseFacade database,
        IQueryable<T> query,
        Expression<Func<T, DateTimeOffset>> orderedBy,
        int count,
        CancellationToken cancellationToken)
    {
        if (!database.IsSqlite())
        {
            return await query
                .OrderByDescending(orderedBy)
                .Take(count)
                .ToListAsync(cancellationToken);
        }

        var key = orderedBy.Compile();
        return (await query.ToListAsync(cancellationToken))
            .OrderByDescending(key)
            .Take(count)
            .ToList();
    }

    public static async Task<List<T>> LatestAsync<T>(
        DatabaseFacade database,
        IQueryable<T> query,
        Expression<Func<T, DateTimeOffset?>> orderedBy,
        int count,
        CancellationToken cancellationToken)
    {
        if (!database.IsSqlite())
        {
            return await query
                .OrderByDescending(orderedBy)
                .Take(count)
                .ToListAsync(cancellationToken);
        }

        var key = orderedBy.Compile();
        return (await query.ToListAsync(cancellationToken))
            .OrderByDescending(key)
            .Take(count)
            .ToList();
    }

    /// <summary>
    /// Beperkt een set tot rijen vanaf een tijdstip. Identiek gemotiveerd als
    /// <see cref="LatestAsync{T}(DatabaseFacade, IQueryable{T}, Expression{Func{T, DateTimeOffset}}, int, CancellationToken)"/>.
    /// </summary>
    public static async Task<List<T>> SinceAsync<T>(
        DatabaseFacade database,
        IQueryable<T> query,
        Expression<Func<T, DateTimeOffset>> timestamp,
        DateTimeOffset since,
        CancellationToken cancellationToken)
    {
        if (!database.IsSqlite())
        {
            // Een Expression.Constant zou als SQL-literal worden vertaald, wat per
            // grenswaarde een andere querytekst oplevert. Een member access op een
            // houder laat EF Core er een parameter van maken.
            var boundary = Expression.Property(
                Expression.Constant(new Boundary(since)),
                nameof(Boundary.Value));
            var predicate = Expression.Lambda<Func<T, bool>>(
                Expression.GreaterThanOrEqual(timestamp.Body, boundary),
                timestamp.Parameters[0]);
            return await query.Where(predicate).ToListAsync(cancellationToken);
        }

        var key = timestamp.Compile();
        return (await query.ToListAsync(cancellationToken))
            .Where(item => key(item) >= since)
            .ToList();
    }

    /// <summary>Houder zodat EF Core de grenswaarde als parameter behandelt.</summary>
    private sealed record Boundary(DateTimeOffset Value);

}
