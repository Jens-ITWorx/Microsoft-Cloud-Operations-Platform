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

/// <summary>Bulklicentieruns en hun verwerking.</summary>
public sealed partial class EfMcopStore
{
    public Task AddBulkRunAsync(
        BulkLicenseRun run,
        IReadOnlyList<BulkLicenseRow> rows,
        AuditEvent auditEvent,
        BulkImportLimits limits,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => AddBulkRunAsyncCoreAsync(run, rows, auditEvent, limits, token),
            cancellationToken);

    public async Task<BulkLicenseData?> GetBulkRunAsync(
        Guid tenantId,
        Guid runId,
        CancellationToken cancellationToken)
    {
        var run = await context.BulkLicenseRuns
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.Id == runId,
                cancellationToken);
        if (run is null)
        {
            return null;
        }

        var rows = await context.BulkLicenseRows
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.BulkRunId == runId)
            .OrderBy(item => item.RowNumber)
            .ToListAsync(cancellationToken);
        return new BulkLicenseData(run, rows);
    }

    public Task SaveBulkRunAsync(
        BulkLicenseRun run,
        IReadOnlyList<BulkLicenseRow> rows,
        AuditEvent? auditEvent,
        CancellationToken cancellationToken) =>
        DatabaseConflictPolicy.ExecuteAsync(
            context,
            token => SaveBulkRunAsyncCoreAsync(run, rows, auditEvent, token),
            cancellationToken);
}
