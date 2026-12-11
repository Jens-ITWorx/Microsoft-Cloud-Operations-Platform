using System.Globalization;
using System.Text.Json;
using Mcop.Domain;

namespace Mcop.Application;

public static class ProviderIdentityActionValidation
{
    public static async Task<ProviderIdentityActionValidationResult> ReadbackAsync(
        IIdentityProviderAdapter adapter,
        ProviderAdapterContext context,
        ProviderIdentityActionValidationRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Action.ActionCode is McopConstants.AssignLicenseActionCode
            or McopConstants.RemoveLicenseActionCode)
        {
            if (adapter is not ILicensingProviderAdapter licensingAdapter)
            {
                return Unknown(
                    "validationContractMissing",
                    "De provider heeft geen typed licentiereadbackcontract.");
            }

            var snapshot = await licensingAdapter.RefreshLicensingAsync(
                context,
                request.Action.TargetExternalId,
                cancellationToken);
            return EvaluateLicensing(request, snapshot);
        }

        var target = await adapter.RefreshObjectAsync(
            context,
            request.Action.TargetExternalId,
            request.Action.TargetObjectType,
            cancellationToken);
        if (target is null)
        {
            return Unknown(
                "validationTargetMissing",
                "Het providerobject kon na acceptatie niet meer live worden gevonden.");
        }

        return EvaluateObject(request, target);
    }

    private static ProviderIdentityActionValidationResult EvaluateLicensing(
        ProviderIdentityActionValidationRequest request,
        ProviderLicenseSnapshot snapshot)
    {
        var skuId = StringParameter(request.Action.Parameters, "skuId");
        if (skuId is null)
        {
            return Unknown(
                "validationInputInvalid",
                "De persisted licentie-intent bevat geen geldige SKU-binding.",
                snapshot.User,
                snapshot.User.Relationships,
                snapshot);
        }

        var direct = snapshot.Assignments.FirstOrDefault(item =>
            item.IsDirect
            && string.Equals(item.ExternalSkuId, skuId, StringComparison.OrdinalIgnoreCase));
        if (request.Action.ActionCode == McopConstants.RemoveLicenseActionCode)
        {
            return direct is null
                ? Succeeded(
                    "licenseAssignmentAbsent",
                    "De directe licentietoewijzing is niet meer aanwezig; de providerdoelstate is live bevestigd.",
                    snapshot.User,
                    snapshot.User.Relationships,
                    snapshot)
                : Pending(
                    "licenseRemovalPending",
                    "De directe licentietoewijzing is nog zichtbaar; begrensde readback wordt later hervat.",
                    snapshot.User,
                    snapshot.User.Relationships,
                    snapshot);
        }

        if (direct is null)
        {
            return Pending(
                "licenseAssignmentPending",
                "De geaccepteerde directe licentietoewijzing is nog niet zichtbaar.",
                snapshot.User,
                snapshot.User.Relationships,
                snapshot);
        }

        if (direct.AssignmentState.Equals("Error", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(direct.AssignmentError))
        {
            return Manual(
                "licenseProvisioningFailed",
                "De provider rapporteert een provisioningfout na acceptatie; herstel vereist handmatige beoordeling.",
                snapshot.User,
                snapshot.User.Relationships,
                snapshot);
        }

        var pending = direct.AssignmentState.Equals("ActiveWithError", StringComparison.OrdinalIgnoreCase)
            || direct.ServicePlanStatuses.Any(item =>
                item.ProvisioningStatus is "PendingProvisioning" or "PendingInput");
        return pending
            ? Pending(
                "licenseProvisioningPending",
                "De assignment is zichtbaar, maar minstens één serviceplan is nog in provisioning.",
                snapshot.User,
                snapshot.User.Relationships,
                snapshot)
            : Succeeded(
                "licenseProvisioningValidated",
                "De directe licentietoewijzing en serviceplanstate zijn live bevestigd.",
                snapshot.User,
                snapshot.User.Relationships,
                snapshot);
    }

    private static ProviderIdentityActionValidationResult EvaluateObject(
        ProviderIdentityActionValidationRequest request,
        ProviderInventoryObject target)
    {
        var relationships = target.Relationships ?? [];
        var action = request.Action.ActionCode;
        if (action == McopConstants.RevokeSessionsActionCode)
        {
            return Pending(
                "sessionRevocationNotObservable",
                "De provider biedt geen betrouwbare completionreadback voor alle bestaande sessies; de acceptatie wordt niet opnieuw verstuurd.",
                target,
                relationships);
        }

        if (action == McopConstants.SyncDeviceActionCode)
        {
            var lastSync = DateTimeProperty(target.Properties, "lastSyncDateTime");
            return lastSync >= request.AcceptedAt
                ? Succeeded(
                    "deviceSyncObserved",
                    "Een devicecheck-in na de geaccepteerde syncopdracht is live waargenomen.",
                    target,
                    relationships)
                : Pending(
                    "deviceSyncPending",
                    "Er is nog geen devicecheck-in na de geaccepteerde syncopdracht waargenomen.",
                    target,
                    relationships);
        }

        if (action == McopConstants.RestartDeviceActionCode)
        {
            var physicalCompletion = StringProperty(target.Properties, "physicalCompletion");
            var completed = physicalCompletion is "succeeded" or "completed"
                || CompletedDeviceAction(target.Properties.GetValueOrDefault("deviceActionResults"), "rebootNow");
            return completed
                ? Succeeded(
                    "deviceRestartObserved",
                    "De providerreadback bevestigt de afgeronde deviceherstart.",
                    target,
                    relationships)
                : Pending(
                    "deviceRestartNotObservable",
                    "De herstartopdracht is geaccepteerd, maar fysieke voltooiing is nog niet betrouwbaar zichtbaar.",
                    target,
                    relationships);
        }

        if (action is McopConstants.StartAzureVmActionCode
            or McopConstants.DeallocateAzureVmActionCode
            or McopConstants.RestartAzureVmActionCode)
        {
            var expected = action == McopConstants.DeallocateAzureVmActionCode
                ? "deallocated"
                : "running";
            return string.Equals(
                    StringProperty(target.Properties, "powerState"),
                    expected,
                    StringComparison.OrdinalIgnoreCase)
                ? Succeeded(
                    "azurePowerStateValidated",
                    $"De live instance view bevestigt PowerState/{expected}.",
                    target,
                    relationships)
                : Pending(
                    "azurePowerStatePending",
                    $"De live instance view bevestigt PowerState/{expected} nog niet.",
                    target,
                    relationships);
        }

        if (action.StartsWith("ACT-MBX-", StringComparison.Ordinal))
        {
            return EvaluateMailbox(request.Action, target, relationships);
        }

        var matches = action switch
        {
            McopConstants.DisableUserActionCode => !target.AccountEnabled,
            McopConstants.EnableUserActionCode => target.AccountEnabled,
            McopConstants.SetUsageLocationActionCode => PropertyEqualsParameter(
                target.Properties,
                request.Action.Parameters,
                "usageLocation"),
            McopConstants.UpdateUserProfileActionCode =>
                new[] { "department", "jobTitle", "officeLocation" }
                    .Where(request.Action.Parameters.ContainsKey)
                    .All(field => PropertyEqualsParameter(
                        target.Properties,
                        request.Action.Parameters,
                        field))
                && (!request.Action.Parameters.ContainsKey("managerExternalId")
                    || RelationshipMatches(
                        relationships,
                        "MANAGER",
                        StringParameter(request.Action.Parameters, "managerExternalId"),
                        expectedPresent: StringParameter(request.Action.Parameters, "managerExternalId") is not null)),
            McopConstants.AddGroupMemberActionCode => RelationshipMatches(
                relationships,
                "MEMBER",
                StringParameter(request.Action.Parameters, "memberExternalId"),
                expectedPresent: true),
            McopConstants.RemoveGroupMemberActionCode => RelationshipMatches(
                relationships,
                "MEMBER",
                StringParameter(request.Action.Parameters, "memberExternalId"),
                expectedPresent: false),
            McopConstants.RefreshObjectActionCode => true,
            _ => false
        };
        return matches
            ? Succeeded(
                "desiredStateValidated",
                "De live providerstate komt overeen met de persisted action-intent.",
                target,
                relationships)
            : Pending(
                "desiredStatePending",
                "De persisted action-intent is nog niet volledig zichtbaar in de live providerreadback.",
                target,
                relationships);
    }

    private static ProviderIdentityActionValidationResult EvaluateMailbox(
        ProviderIdentityActionRequest action,
        ProviderInventoryObject target,
        IReadOnlyList<ProviderInventoryRelationship> relationships)
    {
        var code = action.ActionCode;
        bool matches;
        if (code is "ACT-MBX-001" or "ACT-MBX-002" or "ACT-MBX-003" or "ACT-MBX-004"
            or "ACT-MBX-005" or "ACT-MBX-006")
        {
            var relation = code switch
            {
                "ACT-MBX-001" or "ACT-MBX-002" => "FULLACCESS",
                "ACT-MBX-003" or "ACT-MBX-004" => "SENDAS",
                _ => "SENDONBEHALF"
            };
            var expectedPresent = code is "ACT-MBX-001" or "ACT-MBX-003" or "ACT-MBX-005";
            matches = RelationshipMatches(
                relationships,
                relation,
                StringParameter(action.Parameters, "trusteeExternalId"),
                expectedPresent);
        }
        else if (code is "ACT-MBX-007" or "ACT-MBX-008")
        {
            var expectedPresent = code == "ACT-MBX-007";
            var alias = StringParameter(action.Parameters, "smtpAddress");
            var present = StringValues(target.Properties.GetValueOrDefault("aliases"))
                .Contains(alias, StringComparer.OrdinalIgnoreCase);
            matches = present == expectedPresent;
        }
        else if (code == "ACT-MBX-009")
        {
            matches = BooleanProperty(target.Properties, "externalForwarding") == false
                && StringProperty(target.Properties, "forwardingAddress") is null
                && StringProperty(target.Properties, "forwardingSmtpAddress") is null;
        }
        else if (code == "ACT-MBX-010")
        {
            matches = string.Equals(
                StringProperty(target.Properties, "mailboxType"),
                "SharedMailbox",
                StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            return Unknown(
                "validationContractMissing",
                "De mailboxaction heeft geen typed readbackcontract.",
                target,
                relationships);
        }

        return matches
            ? Succeeded(
                "mailboxStateValidated",
                "De mailboxdoelstate is via typed readback bevestigd.",
                target,
                relationships)
            : Pending(
                "mailboxPropagationPending",
                "De mailboxdoelstate is nog niet volledig zichtbaar; alleen readback wordt herhaald.",
                target,
                relationships);
    }

    private static bool RelationshipMatches(
        IReadOnlyList<ProviderInventoryRelationship> relationships,
        string relationshipToken,
        string? targetExternalId,
        bool expectedPresent)
    {
        if (targetExternalId is null)
        {
            return false;
        }

        var present = relationships.Any(item =>
            item.RelationshipType.Contains(relationshipToken, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.TargetExternalId, targetExternalId, StringComparison.OrdinalIgnoreCase));
        return present == expectedPresent;
    }

    private static bool PropertyEqualsParameter(
        IReadOnlyDictionary<string, object?> properties,
        IReadOnlyDictionary<string, object?> parameters,
        string name)
    {
        parameters.TryGetValue(name, out var expected);
        properties.TryGetValue(name, out var actual);
        return string.Equals(StringValue(actual), StringValue(expected), StringComparison.OrdinalIgnoreCase);
    }

    private static string? StringParameter(
        IReadOnlyDictionary<string, object?> parameters,
        string name) =>
        parameters.TryGetValue(name, out var value) ? StringValue(value) : null;

    private static string? StringProperty(
        IReadOnlyDictionary<string, object?> properties,
        string name) =>
        properties.TryGetValue(name, out var value) ? StringValue(value) : null;

    private static string? StringValue(object? value) => value switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        JsonElement element => element.ToString(),
        _ => value.ToString()
    };

    private static bool? BooleanProperty(
        IReadOnlyDictionary<string, object?> properties,
        string name)
    {
        if (!properties.TryGetValue(name, out var value))
        {
            return null;
        }

        return value switch
        {
            bool boolean => boolean,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            _ when bool.TryParse(StringValue(value), out var parsed) => parsed,
            _ => null
        };
    }

    private static DateTimeOffset? DateTimeProperty(
        IReadOnlyDictionary<string, object?> properties,
        string name) =>
        DateTimeOffset.TryParse(
            StringProperty(properties, name),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var parsed)
                ? parsed
                : null;

    private static IReadOnlyList<string> StringValues(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Array } element => element
            .EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString())
            .Where(item => item is not null)
            .Cast<string>()
            .ToArray(),
        IEnumerable<string> strings => strings.ToArray(),
        _ => []
    };

    private static bool CompletedDeviceAction(object? value, string expectedAction)
    {
        if (value is not JsonElement element)
        {
            return false;
        }

        return CompletedDeviceAction(element, expectedAction);
    }

    private static bool CompletedDeviceAction(JsonElement element, string expectedAction)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            return element.EnumerateArray().Any(item => CompletedDeviceAction(item, expectedAction));
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string? action = null;
        string? state = null;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name is "actionName" or "action" or "actionType")
            {
                action = property.Value.ToString();
            }
            else if (property.Name is "actionState" or "state" or "status")
            {
                state = property.Value.ToString();
            }
        }

        return action?.Contains(expectedAction, StringComparison.OrdinalIgnoreCase) == true
            && state is not null
            && (state.Equals("done", StringComparison.OrdinalIgnoreCase)
                || state.Equals("succeeded", StringComparison.OrdinalIgnoreCase)
                || state.Equals("completed", StringComparison.OrdinalIgnoreCase));
    }

    private static ProviderIdentityActionValidationResult Succeeded(
        string code,
        string explanation,
        ProviderInventoryObject target,
        IReadOnlyList<ProviderInventoryRelationship>? relationships,
        ProviderLicenseSnapshot? licensing = null) =>
        new("succeeded", code, explanation, target, relationships ?? [], licensing);

    private static ProviderIdentityActionValidationResult Pending(
        string code,
        string explanation,
        ProviderInventoryObject target,
        IReadOnlyList<ProviderInventoryRelationship>? relationships,
        ProviderLicenseSnapshot? licensing = null) =>
        new("pendingExternal", code, explanation, target, relationships ?? [], licensing, 2);

    private static ProviderIdentityActionValidationResult Unknown(
        string code,
        string explanation,
        ProviderInventoryObject? target = null,
        IReadOnlyList<ProviderInventoryRelationship>? relationships = null,
        ProviderLicenseSnapshot? licensing = null) =>
        new("validationUnknown", code, explanation, target, relationships ?? [], licensing);

    private static ProviderIdentityActionValidationResult Manual(
        string code,
        string explanation,
        ProviderInventoryObject? target = null,
        IReadOnlyList<ProviderInventoryRelationship>? relationships = null,
        ProviderLicenseSnapshot? licensing = null) =>
        new("needsManualIntervention", code, explanation, target, relationships ?? [], licensing);
}
