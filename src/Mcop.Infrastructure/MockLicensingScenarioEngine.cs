using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public static class MockLicensingScenarioEngine
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int PageSize = 30;

    public static async Task<ProviderLicenseInventoryPage> GetPageAsync(
        McopDbContext database,
        Guid tenantId,
        string scenario,
        ProviderInventoryRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Scope != McopConstants.LicenseInventoryScope)
        {
            return Error("licenseScopeInvalid", "De mocklicentieprovider accepteert uitsluitend scope licenses.");
        }

        if (request.Mode == "delta")
        {
            return Error(
                "licenseDeltaUnsupported",
                "Microsoft Graph user delta volgt wijzigingen in licenseAssignmentStates niet; gebruik full of incremental polling.");
        }

        if (scenario == "expired-token")
        {
            return Error("tokenExpired", "De delegated providersessie is verlopen.");
        }

        if (scenario == "wrong-tenant")
        {
            return Error("wrongTenant", "De providerorganisatie hoort bij een andere tenant.");
        }

        if (scenario is "missing-permission" or "license-missing-permission")
        {
            return Error("missingLicensePermission", "LicenseAssignment.Read.All ontbreekt voor licentie-inventory.");
        }

        if (scenario == "provider-unavailable")
        {
            return Error("providerUnavailable", "De provider is tijdelijk niet beschikbaar.", true, 1);
        }

        if (scenario == "throttling" && request.Attempt < 3)
        {
            return Error("TooManyRequests", "De provider vraagt om begrensd later opnieuw proberen.", true, 0);
        }

        var offset = int.TryParse(request.Continuation, out var parsed) ? parsed : 0;
        var assignments = await database.MockProviderLicenseAssignments
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .OrderBy(item => item.UserObjectId)
            .ThenBy(item => item.ExternalSkuId)
            .Skip(offset)
            .Take(PageSize)
            .ToListAsync(cancellationToken);
        var users = await database.MockProviderUsers
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .ToDictionaryAsync(item => item.ObjectId, cancellationToken);
        var groups = await database.MockProviderGroups
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .ToDictionaryAsync(item => item.ObjectId, cancellationToken);
        var total = await database.MockProviderLicenseAssignments
            .CountAsync(item => item.TenantId == tenantId, cancellationToken);
        var mappedAssignments = assignments.Select(item =>
        {
            var user = users[item.UserObjectId];
            var groupExternalId = item.AssignedByGroupObjectId.HasValue
                && groups.TryGetValue(item.AssignedByGroupObjectId.Value, out var group)
                    ? group.ExternalId
                    : null;
            return new ProviderLicenseAssignment(
                user.ExternalId,
                item.ExternalSkuId,
                item.IsDirect,
                groupExternalId,
                DeserializeStrings(item.DisabledPlanIdsJson),
                item.AssignmentState,
                item.AssignmentError,
                DeserializePlans(item.ServicePlanStatusesJson),
                item.Version);
        }).ToArray();

        var skus = offset == 0
            ? await MapSkusAsync(database, tenantId, cancellationToken)
            : [];
        var next = offset + assignments.Count < total
            ? (offset + assignments.Count).ToString()
            : null;
        var error = scenario == "partial-sync" && offset >= PageSize
            ? new NormalizedProviderError(
                "provider",
                "mockPartialLicenseSync",
                "Een begrensde mockpagina is niet beschikbaar; eerder opgeslagen licentiedata blijft bruikbaar.",
                false,
                null,
                McopConstants.GraphProviderCode,
                null)
            : null;
        return new ProviderLicenseInventoryPage(
            skus,
            mappedAssignments,
            error is null ? next : null,
            error,
            error is not null || next is null);
    }

    public static async Task<ProviderLicenseSnapshot> RefreshAsync(
        McopDbContext database,
        Guid tenantId,
        string scenario,
        string userExternalId,
        CancellationToken cancellationToken)
    {
        if (scenario == "expired-token")
        {
            throw new ProviderIdentityActionException(
                "tokenExpired",
                "De delegated providersessie is verlopen.");
        }

        if (scenario is "missing-permission" or "license-missing-permission")
        {
            throw new ProviderIdentityActionException(
                "missingLicensePermission",
                "LicenseAssignment.Read.All ontbreekt voor live licentieverificatie.");
        }

        var user = await MockIdentityScenarioEngine.RefreshObjectAsync(
            database,
            tenantId,
            scenario,
            userExternalId,
            "identity.user",
            cancellationToken)
            ?? throw new ProviderIdentityActionException(
                "targetNotFound",
                "De gebruiker bestaat niet meer bij de provider.");
        var providerUser = await database.MockProviderUsers
            .AsNoTracking()
            .SingleAsync(
                item => item.TenantId == tenantId && item.ExternalId == userExternalId,
                cancellationToken);
        var page = await GetPageForUserAsync(
            database,
            tenantId,
            providerUser.ObjectId,
            cancellationToken);
        return new ProviderLicenseSnapshot(user, page.Skus, page.Assignments, DateTimeOffset.UtcNow);
    }

    public static async Task<ProviderIdentityActionResult> ExecuteAsync(
        McopDbContext database,
        Guid tenantId,
        string scenario,
        ProviderIdentityActionRequest request,
        CancellationToken cancellationToken)
    {
        if (scenario == "expired-token")
        {
            throw new ProviderIdentityActionException("tokenExpired", "De delegated providersessie is verlopen.");
        }

        if (scenario is "missing-permission" or "license-missing-permission")
        {
            throw new ProviderIdentityActionException(
                "missingLicensePermission",
                "LicenseAssignment.ReadWrite.All ontbreekt voor de licentiewrite.");
        }

        if (scenario == "provider-unavailable")
        {
            throw new ProviderIdentityActionException(
                "providerUnavailable",
                "De provider is tijdelijk niet beschikbaar.",
                true,
                1);
        }

        var user = await database.MockProviderUsers.SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.ExternalId == request.TargetExternalId,
            cancellationToken)
            ?? throw new ProviderIdentityActionException("targetNotFound", "De gebruiker bestaat niet meer.");
        var skuId = RequiredGuid(request.Parameters, "skuId");
        var sku = await database.MockProviderLicenseSkus.SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.ExternalSkuId == skuId,
            cancellationToken)
            ?? throw new ProviderIdentityActionException("licenseSkuNotFound", "De SKU bestaat niet meer.");
        var direct = await database.MockProviderLicenseAssignments.SingleOrDefaultAsync(
            item => item.TenantId == tenantId
                && item.UserObjectId == user.ObjectId
                && item.ExternalSkuId == skuId
                && item.IsDirect,
            cancellationToken);
        var noOp = false;
        if (request.ActionCode == McopConstants.AssignLicenseActionCode)
        {
            if (string.IsNullOrWhiteSpace(user.UsageLocation))
            {
                throw new ProviderIdentityActionException(
                    "usageLocationRequired",
                    "Stel eerst een geldige gebruikslocatie op de gebruiker in.");
            }

            var consumed = await database.MockProviderLicenseAssignments
                .Where(item => item.TenantId == tenantId
                    && item.ExternalSkuId == skuId
                    && item.AssignmentState != "Disabled")
                .Select(item => item.UserObjectId)
                .Distinct()
                .CountAsync(cancellationToken);
            if (direct is null && consumed >= sku.EnabledUnits)
            {
                throw new ProviderIdentityActionException(
                    "licenseCapacityExceeded",
                    "Er is geen vrije capaciteit voor deze SKU.");
            }

            var disabledPlans = OptionalGuidArray(request.Parameters, "disabledPlanIds");
            var serializedDisabledPlans = JsonSerializer.Serialize(disabledPlans, JsonOptions);
            if (direct is null)
            {
                direct = new MockProviderLicenseAssignment
                {
                    Id = DeterministicGuid.Create(
                        $"mcop:mock-license-assignment:{user.ObjectId:D}:{skuId}:False"),
                    TenantId = tenantId,
                    UserObjectId = user.ObjectId,
                    ExternalSkuId = skuId,
                    IsDirect = true,
                    DisabledPlanIdsJson = "[]",
                    AssignmentState = "Active",
                    ServicePlanStatusesJson = sku.ServicePlansJson,
                    Version = 0,
                    LastChangedAt = DateTimeOffset.UtcNow
                };
                database.MockProviderLicenseAssignments.Add(direct);
            }
            else
            {
                noOp = string.Equals(
                    direct.DisabledPlanIdsJson,
                    serializedDisabledPlans,
                    StringComparison.Ordinal);
            }

            direct.DisabledPlanIdsJson = serializedDisabledPlans;
            direct.AssignmentState = scenario == "replication-delay" ? "ActiveWithError" : "Active";
            direct.AssignmentError = null;
            direct.ServicePlanStatusesJson = scenario == "replication-delay"
                ? PendingPlans(sku.ServicePlansJson)
                : sku.ServicePlansJson;
            direct.Version++;
            direct.LastChangedAt = DateTimeOffset.UtcNow;
        }
        else
        {
            if (direct is null)
            {
                noOp = true;
            }
            else
            {
                database.MockProviderLicenseAssignments.Remove(direct);
            }
        }

        sku.Version++;
        sku.LastChangedAt = DateTimeOffset.UtcNow;
        await database.SaveChangesAsync(cancellationToken);
        var snapshot = await RefreshAsync(
            database,
            tenantId,
            scenario,
            request.TargetExternalId,
            cancellationToken);
        var pending = snapshot.Assignments.Any(item =>
            item.IsDirect
            && item.ExternalSkuId == skuId
            && item.ServicePlanStatuses.Any(plan => plan.ProvisioningStatus == "PendingProvisioning"));
        return new ProviderIdentityActionResult(
            noOp ? "noOp" : pending ? "accepted" : "succeeded",
            snapshot.User,
            snapshot.User.Relationships ?? [],
            [$"mock-request-{DeterministicGuid.Create(request.IdempotencyKey):N}"],
            pending ? "pendingExternal" : "succeeded",
            noOp
                ? "De gewenste directe licentiestatus bestond al; de operation was idempotent."
                : pending
                    ? "De mockprovider accepteerde de assignment; serviceplanprovisioning is nog in behandeling."
                    : request.ActionCode == McopConstants.AssignLicenseActionCode
                        ? "De directe mocklicentietoewijzing is live herlezen."
                        : "De directe mocklicentietoewijzing is verwijderd; geërfde assignments zijn behouden.",
            snapshot);
    }

    private static async Task<ProviderLicenseInventoryPage> GetPageForUserAsync(
        McopDbContext database,
        Guid tenantId,
        Guid userObjectId,
        CancellationToken cancellationToken)
    {
        var user = await database.MockProviderUsers
            .AsNoTracking()
            .SingleAsync(item => item.TenantId == tenantId && item.ObjectId == userObjectId, cancellationToken);
        var groups = await database.MockProviderGroups
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .ToDictionaryAsync(item => item.ObjectId, cancellationToken);
        var assignments = await database.MockProviderLicenseAssignments
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.UserObjectId == userObjectId)
            .OrderBy(item => item.ExternalSkuId)
            .Select(item => item)
            .ToListAsync(cancellationToken);
        var mapped = assignments.Select(item => new ProviderLicenseAssignment(
            user.ExternalId,
            item.ExternalSkuId,
            item.IsDirect,
            item.AssignedByGroupObjectId.HasValue
                && groups.TryGetValue(item.AssignedByGroupObjectId.Value, out var group)
                    ? group.ExternalId
                    : null,
            DeserializeStrings(item.DisabledPlanIdsJson),
            item.AssignmentState,
            item.AssignmentError,
            DeserializePlans(item.ServicePlanStatusesJson),
            item.Version)).ToArray();
        return new ProviderLicenseInventoryPage(
            await MapSkusAsync(database, tenantId, cancellationToken),
            mapped,
            null,
            null,
            true);
    }

    private static async Task<IReadOnlyList<ProviderLicenseSku>> MapSkusAsync(
        McopDbContext database,
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var skus = await database.MockProviderLicenseSkus
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .OrderBy(item => item.SkuPartNumber)
            .ToListAsync(cancellationToken);
        var consumed = await database.MockProviderLicenseAssignments
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.AssignmentState != "Disabled")
            .GroupBy(item => item.ExternalSkuId)
            .Select(group => new { SkuId = group.Key, Count = group.Select(item => item.UserObjectId).Distinct().Count() })
            .ToDictionaryAsync(item => item.SkuId, item => item.Count, cancellationToken);
        return skus.Select(item => new ProviderLicenseSku(
            item.ExternalSkuId,
            item.SkuPartNumber,
            item.CapabilityStatus,
            item.AppliesTo,
            item.EnabledUnits,
            item.WarningUnits,
            item.SuspendedUnits,
            item.LockedOutUnits,
            consumed.GetValueOrDefault(item.ExternalSkuId),
            DeserializePlans(item.ServicePlansJson),
            item.Version)).ToArray();
    }

    private static IReadOnlyList<string> DeserializeStrings(string json) =>
        JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];

    private static IReadOnlyList<ProviderLicenseServicePlan> DeserializePlans(string json) =>
        JsonSerializer.Deserialize<ProviderLicenseServicePlan[]>(json, JsonOptions) ?? [];

    private static string RequiredGuid(
        IReadOnlyDictionary<string, object?> parameters,
        string name)
    {
        if (!parameters.TryGetValue(name, out var value))
        {
            throw new ProviderIdentityActionException("parameterInvalid", $"Parameter {name} ontbreekt.");
        }

        var text = value is JsonElement element && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : value?.ToString();
        return Guid.TryParse(text, out var parsed)
            ? parsed.ToString("D")
            : throw new ProviderIdentityActionException("parameterInvalid", $"Parameter {name} is ongeldig.");
    }

    private static IReadOnlyList<string> OptionalGuidArray(
        IReadOnlyDictionary<string, object?> parameters,
        string name)
    {
        if (!parameters.TryGetValue(name, out var value) || value is null)
        {
            return [];
        }

        var values = value is JsonElement { ValueKind: JsonValueKind.Array } element
            ? element.EnumerateArray().Select(item => item.GetString()).ToArray()
            : value is IEnumerable<string> strings
                ? strings.Cast<string?>().ToArray()
                : throw new ProviderIdentityActionException("parameterInvalid", $"Parameter {name} is ongeldig.");
        return values.Select(item => Guid.TryParse(item, out var parsed)
                ? parsed.ToString("D")
                : throw new ProviderIdentityActionException("parameterInvalid", $"Parameter {name} is ongeldig."))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static string PendingPlans(string json)
    {
        var plans = JsonSerializer.Deserialize<ProviderLicenseServicePlan[]>(json, JsonOptions) ?? [];
        return JsonSerializer.Serialize(
            plans.Select(item => item with { ProvisioningStatus = "PendingProvisioning" }),
            JsonOptions);
    }

    private static ProviderLicenseInventoryPage Error(
        string code,
        string safeMessage,
        bool retryable = false,
        int? retryAfterSeconds = null) =>
        new(
            [],
            [],
            null,
            new NormalizedProviderError(
                "provider",
                code,
                safeMessage,
                retryable,
                retryAfterSeconds,
                McopConstants.GraphProviderCode,
                null),
            true);
}
