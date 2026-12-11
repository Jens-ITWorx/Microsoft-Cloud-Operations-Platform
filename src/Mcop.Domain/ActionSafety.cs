using System.Security.Cryptography;
using System.Text;

namespace Mcop.Domain;

public sealed record UserStateSnapshot(
    Guid ObjectId,
    Guid TenantId,
    string ExternalId,
    string DisplayName,
    string SourceOfAuthority,
    bool AccountEnabled,
    long ProviderVersion,
    bool IsPrivileged,
    string? ProtectionLevel);

public sealed record GuardrailDecision(
    bool Blocked,
    string? BlockCode,
    string? BlockReason,
    IReadOnlyList<string> Warnings)
{
    public static GuardrailDecision Allow(params string[] warnings) =>
        new(false, null, null, warnings);

    public static GuardrailDecision Block(string code, string reason, params string[] warnings) =>
        new(true, code, reason, warnings);
}

public sealed record ProtectedObjectDecision(
    bool Blocked,
    bool RequiresStrongConfirmation,
    IReadOnlyList<string> Warnings);

public static class ProtectedObjectPolicy
{
    public static ProtectedObjectDecision Evaluate(string? level, bool bulk)
    {
        if (level is null)
        {
            return new(false, false, []);
        }

        return level switch
        {
            "Observe" => new(
                false,
                false,
                ["Protected-objectniveau Observe: controleer de doel- en impactcontext."]),
            "StrongConfirm" => new(
                false,
                true,
                ["Protected-objectniveau StrongConfirm: getypte bevestiging is verplicht."]),
            "BlockBulk" when bulk => new(
                true,
                false,
                ["Protected-objectniveau BlockBulk: voer deze doelwijziging alleen individueel uit."]),
            "BlockBulk" => new(
                false,
                false,
                ["Protected-objectniveau BlockBulk: individuele uitvoering blijft toegestaan."]),
            "BlockWrite" or "Immutable" => new(
                true,
                false,
                [$"Protected-objectniveau {level}: writes zijn geblokkeerd."]),
            _ => new(
                true,
                false,
                ["Onbekend protected-objectniveau: de write faalt dicht."])
        };
    }
}

public static class DisableUserPolicy
{
    public static GuardrailDecision Evaluate(
        UserStateSnapshot target,
        string actorDirectoryExternalId,
        bool capabilityAvailable,
        bool actorRoleAllowed)
    {
        if (!actorRoleAllowed)
        {
            return GuardrailDecision.Block(
                "authorization.denied",
                "Uw platformrol staat deze actie niet toe.");
        }

        if (!capabilityAvailable)
        {
            return GuardrailDecision.Block(
                "capability.unavailable",
                "De capability user.disable is niet beschikbaar.");
        }

        if (string.Equals(target.ExternalId, actorDirectoryExternalId, StringComparison.Ordinal))
        {
            return GuardrailDecision.Block(
                "protected.currentActor",
                "U kunt uw eigen aanmelding niet blokkeren.");
        }

        var protectedObject = ProtectedObjectPolicy.Evaluate(target.ProtectionLevel, bulk: false);
        if (protectedObject.Blocked)
        {
            return GuardrailDecision.Block(
                "protected.object",
                "Dit object is beschermd tegen schrijfwijzigingen.",
                protectedObject.Warnings.ToArray());
        }

        if (protectedObject.RequiresStrongConfirmation)
        {
            return GuardrailDecision.Block(
                "protected.strongConfirmationRequired",
                "Gebruik de versioned actionflow die een getypte bevestiging kan afdwingen.",
                protectedObject.Warnings.ToArray());
        }

        if (!string.Equals(target.SourceOfAuthority, "cloud", StringComparison.OrdinalIgnoreCase))
        {
            return GuardrailDecision.Block(
                "sourceOfAuthority.readOnly",
                "Dit account wordt buiten de cloud beheerd en is hier alleen-lezen.");
        }

        var warnings = protectedObject.Warnings.ToList();
        if (target.IsPrivileged)
        {
            warnings.Add("Dit account heeft verhoogde rechten; controleer de impact zorgvuldig.");
        }

        return GuardrailDecision.Allow(warnings.ToArray());
    }
}
public static class DisableUserFingerprint
{
    public static string Create(
        UserStateSnapshot state,
        string normalizedReason,
        int actionVersion = McopConstants.DisableUserActionVersion)
    {
        var canonical = string.Join(
            '\n',
            McopConstants.DisableUserActionCode,
            actionVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            state.TenantId.ToString("D"),
            state.ObjectId.ToString("D"),
            state.ExternalId,
            state.ProviderVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            state.AccountEnabled ? "true" : "false",
            normalizedReason.Trim());

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}

public static class ActionStateHash
{
    public static string Create(string canonicalStateJson) =>
        Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(canonicalStateJson)))
            .ToLowerInvariant();
}
