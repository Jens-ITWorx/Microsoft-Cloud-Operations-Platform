using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Mcop.Infrastructure;

/// <summary>Licentie-SKU's en gebruikerstoewijzingen.</summary>
public sealed partial class EfMcopStore
{
    public async Task<LicenseInventoryData> GetLicenseInventoryAsync(
        Guid tenantId,
        Guid? userObjectId,
        CancellationToken cancellationToken)
    {
        var skus = await context.LicenseSkus
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.DeletedAt == null)
            .OrderBy(item => item.SkuPartNumber)
            .ToListAsync(cancellationToken);
        var assignmentQuery = context.UserLicenseAssignments
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.DeletedAt == null);
        if (userObjectId.HasValue)
        {
            assignmentQuery = assignmentQuery.Where(item => item.UserObjectId == userObjectId.Value);
        }

        var assignments = await assignmentQuery
            .OrderBy(item => item.UserObjectId)
            .ThenBy(item => item.ExternalSkuId)
            .ToListAsync(cancellationToken);
        var timestamps = skus.Select(item => (item.CollectedAt, item.FreshUntil))
            .Concat(assignments.Select(item => (item.CollectedAt, item.FreshUntil)))
            .ToArray();
        return new LicenseInventoryData(
            skus,
            assignments,
            timestamps.Length == 0 ? null : timestamps.Min(item => item.CollectedAt),
            timestamps.Length == 0 ? null : timestamps.Min(item => item.FreshUntil));
    }

    public async Task UpsertLicenseInventoryPageAsync(
        InventorySyncRun run,
        ProviderLicenseInventoryPage page,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await RenewInventoryLeaseAsync(run, now, cancellationToken);
        await UpsertLicenseDataAsync(
            run.TenantId,
            run.ProviderCode,
            page.Skus,
            page.Assignments,
            now,
            run.Id,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpsertLicenseSnapshotAsync(
        Guid tenantId,
        string providerCode,
        ProviderLicenseSnapshot snapshot,
        DateTimeOffset now,
        Guid? syncRunId,
        CancellationToken cancellationToken)
    {
        await UpsertLiveObjectAsync(
            tenantId,
            providerCode,
            snapshot.User,
            now,
            cancellationToken);
        await UpsertLicenseDataAsync(
            tenantId,
            providerCode,
            snapshot.Skus,
            snapshot.Assignments,
            now,
            syncRunId,
            cancellationToken);
        await MarkMissingUserLicenseAssignmentsAsync(
            tenantId,
            providerCode,
            snapshot.User.ExternalId,
            snapshot.Assignments,
            now,
            cancellationToken);
    }
}
