using System.Text.Json;
using System.Text.Json.Serialization;
using Mcop.Application;
using Microsoft.Extensions.Configuration;

namespace Mcop.Infrastructure;

public sealed class ConfigurationLiveWriteControlReader(IConfiguration configuration)
    : ILiveWriteControlReader
{
    private const int MaximumFileBytes = 256 * 1024;
    private const int MaximumAllowlistEntries = 100;
    private const string RequiredPrefix = "MCOP-E2E-";

    private static readonly IReadOnlySet<string> AllowedActionCodes =
        new HashSet<string>(
            [
                "ACT-USER-001",
                "ACT-USER-002",
                "ACT-USER-003",
                "ACT-USER-004",
                "ACT-GROUP-001",
                "ACT-GROUP-002",
                "ACT-LIC-001",
                "ACT-LIC-002",
                "ACT-MBX-001",
                "ACT-MBX-002",
                "ACT-MBX-003",
                "ACT-MBX-004",
                "ACT-MBX-005",
                "ACT-MBX-006",
                "ACT-MBX-007",
                "ACT-MBX-008",
                "ACT-MBX-009",
                "ACT-AZVM-001",
                "ACT-AZVM-002",
                "ACT-AZVM-003"
            ],
            StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public async Task<LiveWriteControlSnapshot> ReadAsync(
        CancellationToken cancellationToken)
    {
        var profile = configuration["MCOP_PROFILE"]?.Trim().ToLowerInvariant() ?? "mock";
        var path = configuration["MCOP_LIVE_WRITE_CONTROL_FILE"]?.Trim();
        var enforcementEnabled = profile != "mock" || !string.IsNullOrWhiteSpace(path);
        if (!enforcementEnabled)
        {
            return Empty(false, "notRequired", "Mockmode gebruikt uitsluitend fictieve, versioned provideroperaties.");
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return Empty(true, "missing", "Het owner-managed live-writecontrolbestand is niet geconfigureerd.");
        }

        try
        {
            var file = new FileInfo(Path.GetFullPath(path));
            if (!file.Exists)
            {
                return Empty(true, "missing", "Het owner-managed live-writecontrolbestand is niet beschikbaar.");
            }

            if (file.Length is <= 0 or > MaximumFileBytes)
            {
                return Empty(true, "invalid", "Het live-writecontrolbestand heeft een ongeldige grootte.");
            }

            var json = await File.ReadAllTextAsync(file.FullName, cancellationToken);
            var document = JsonSerializer.Deserialize<ControlDocument>(json, JsonOptions);
            return Validate(document);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or NotSupportedException)
        {
            return Empty(true, "invalid", "Het live-writecontrolbestand kan niet veilig worden gevalideerd.");
        }
    }

    private static LiveWriteControlSnapshot Validate(ControlDocument? document)
    {
        if (document is null || document.SchemaVersion != 1)
        {
            return Empty(true, "invalid", "Gebruik schemaVersion 1 voor live-writecontrol.");
        }

        var status = document.Status?.Trim().ToLowerInvariant() ?? "invalid";
        if (status is not ("template" or "staged" or "approved"))
        {
            return Empty(true, "invalid", "Controlstatus moet template, staged of approved zijn.");
        }

        var diagnostics = new List<string>();
        if (!string.Equals(document.TestObjectPrefix, RequiredPrefix, StringComparison.Ordinal))
        {
            diagnostics.Add($"Alleen het vaste testobjectprefix {RequiredPrefix} is toegestaan.");
        }

        if (document.WriteAllowlist is null
            || document.WriteAllowlist.Count > MaximumAllowlistEntries)
        {
            diagnostics.Add($"De writeallowlist bevat maximaal {MaximumAllowlistEntries} regels.");
        }

        var entries = new List<LiveWriteAllowlistEntry>();
        var dedupe = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in document.WriteAllowlist ?? [])
        {
            var actionCode = item.ActionCode?.Trim() ?? string.Empty;
            var targetType = item.TargetType?.Trim() ?? string.Empty;
            var targetId = item.TargetId?.Trim() ?? string.Empty;
            var targetName = item.TargetName?.Trim() ?? string.Empty;
            var expectedHash = string.IsNullOrWhiteSpace(item.ExpectedBeforeHash)
                ? null
                : item.ExpectedBeforeHash.Trim().ToLowerInvariant();
            if (!AllowedActionCodes.Contains(actionCode)
                || targetType.Length is < 3 or > 128
                || targetId.Length is < 3 or > 512
                || targetName.Length is < 9 or > 320
                || !targetName.StartsWith(RequiredPrefix, StringComparison.Ordinal)
                || targetId.Any(char.IsWhiteSpace)
                || expectedHash is not null
                    && (expectedHash.Length != 64 || expectedHash.Any(character =>
                        !Uri.IsHexDigit(character))))
            {
                diagnostics.Add("Ten minste één allowlistregel is ongeldig of niet toegestaan.");
                continue;
            }

            if (!dedupe.Add($"{actionCode}\n{targetId}"))
            {
                diagnostics.Add("De writeallowlist bevat een dubbele actie/targetcombinatie.");
                continue;
            }

            entries.Add(new LiveWriteAllowlistEntry(
                actionCode,
                targetType,
                targetId,
                targetName,
                expectedHash));
        }

        var tenantId = document.TenantId?.Trim();
        if (status != "template"
            && (string.IsNullOrWhiteSpace(tenantId) || tenantId.Length > 128))
        {
            diagnostics.Add("Een staged of approved controlbestand vereist exact één tenant-ID.");
        }

        if (document.WriteWindow is not null
            && (document.WriteWindow.StartsAt is null
                || document.WriteWindow.EndsAt is null
                || document.WriteWindow.StartsAt >= document.WriteWindow.EndsAt))
        {
            diagnostics.Add("Het writewindow vereist een geldige UTC-start vóór de eindtijd.");
        }

        if (diagnostics.Count > 0)
        {
            return new LiveWriteControlSnapshot(
                true,
                false,
                "invalid",
                null,
                RequiredPrefix,
                true,
                false,
                null,
                null,
                [],
                diagnostics.Distinct(StringComparer.Ordinal).ToArray());
        }

        return new LiveWriteControlSnapshot(
            true,
            status is "staged" or "approved",
            status,
            tenantId,
            RequiredPrefix,
            document.ReadOnly,
            document.WritesAuthorized,
            document.WriteWindow?.StartsAt,
            document.WriteWindow?.EndsAt,
            entries,
            status == "template"
                ? ["Het versioned template is geen live-writeautorisatie."]
                : []);
    }

    private static LiveWriteControlSnapshot Empty(
        bool enforcementEnabled,
        string status,
        string diagnostic) =>
        new(
            enforcementEnabled,
            false,
            status,
            null,
            RequiredPrefix,
            true,
            false,
            null,
            null,
            [],
            [diagnostic]);

    private sealed record ControlDocument(
        int SchemaVersion,
        string? Status,
        string? TenantId,
        string? PublicOrigin,
        string? OperatorUpn,
        string? ApproverUpn,
        string? TestObjectPrefix,
        bool ReadOnly,
        bool WritesAuthorized,
        string? AzureSubscriptionId,
        string? AzureResourceGroup,
        IReadOnlyList<string>? ProtectedObjectIds,
        WriteWindowDocument? WriteWindow,
        IReadOnlyList<AllowlistEntryDocument>? WriteAllowlist);

    private sealed record WriteWindowDocument(
        DateTimeOffset? StartsAt,
        DateTimeOffset? EndsAt);

    private sealed record AllowlistEntryDocument(
        string? ActionCode,
        string? TargetType,
        string? TargetId,
        string? TargetName,
        string? ExpectedBeforeHash);
}
