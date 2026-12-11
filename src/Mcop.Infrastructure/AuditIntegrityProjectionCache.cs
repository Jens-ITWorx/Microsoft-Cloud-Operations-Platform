using System.Collections.Concurrent;
using Mcop.Contracts;

namespace Mcop.Infrastructure;

/// <summary>
/// Keeps the expensive, tenant-scoped audit integrity projection out of the
/// high-frequency operations overview path. The explicit integrity endpoint
/// still performs and stores a fresh scan.
/// </summary>
public sealed class AuditIntegrityProjectionCache
{
    private const int MaximumTenantEntries = 256;
    private const int GateStripeCount = 64;

    private sealed record CacheEntry(AuditIntegrityDto Value, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<Guid, CacheEntry> entries = new();
    private readonly SemaphoreSlim[] tenantGates = Enumerable.Range(0, GateStripeCount)
        .Select(static _ => new SemaphoreSlim(1, 1))
        .ToArray();

    public async Task<AuditIntegrityDto> GetOrCreateAsync(
        Guid tenantId,
        DateTimeOffset now,
        TimeSpan lifetime,
        Func<CancellationToken, Task<AuditIntegrityDto>> factory,
        CancellationToken cancellationToken)
    {
        if (entries.TryGetValue(tenantId, out var cached) && cached.ExpiresAt > now)
        {
            return cached.Value;
        }

        var gate = tenantGates[(tenantId.GetHashCode() & int.MaxValue) % tenantGates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (entries.TryGetValue(tenantId, out cached) && cached.ExpiresAt > now)
            {
                return cached.Value;
            }

            var value = await factory(cancellationToken);
            Store(tenantId, value, lifetime);
            return value;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Store(Guid tenantId, AuditIntegrityDto value, TimeSpan lifetime)
    {
        entries[tenantId] = new CacheEntry(value, value.CheckedAt.Add(lifetime));
        Prune(value.CheckedAt);
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var item in entries.Where(item => item.Value.ExpiresAt <= now))
        {
            entries.TryRemove(item.Key, out _);
        }

        var overflow = entries.Count - MaximumTenantEntries;
        if (overflow <= 0)
        {
            return;
        }

        foreach (var item in entries
                     .OrderBy(item => item.Value.ExpiresAt)
                     .ThenBy(item => item.Key)
                     .Take(overflow))
        {
            entries.TryRemove(item.Key, out _);
        }
    }
}
