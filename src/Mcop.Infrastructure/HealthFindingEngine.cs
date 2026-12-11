using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public sealed record FindingCandidate(
    string RuleCode,
    int RuleVersion,
    string Severity,
    string Status,
    Guid? TargetObjectId,
    string TargetType,
    string Title,
    string Fingerprint,
    IReadOnlyDictionary<string, object?> Evidence,
    string Recommendation);

public sealed record FindingEvaluationSnapshot(
    IReadOnlyList<FindingCandidate> Candidates,
    IReadOnlyList<string> VerifiableRuleCodes,
    IReadOnlyList<string> Diagnostics,
    DateTimeOffset EvaluatedAt);

public sealed record FindingReconciliationResult(
    int Created,
    int Updated,
    int Reopened,
    int Resolved,
    int UnableToVerify,
    IReadOnlyDictionary<string, int> ActiveBySeverity);

public sealed class HealthFindingEngine(McopDbContext database, IClock clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, RuleDefinition> Rules =
        new[]
        {
            Rule("FND-IDENTITY-001", "low", "identity.user", "Gebruiker heeft geen manager", "user.read", "Wijs een passende manager toe."),
            Rule("FND-IDENTITY-002", "critical", "identity.user", "Beschermd of privileged account zit in bulkdoelgroep", null, "Verwijder het beschermde doel uit de bulkpreview."),
            Rule("FND-IDENTITY-003", "medium", "identity.user", "Source of authority is onbekend", "user.read", "Herstel de bronclassificatie vóór een wijziging."),
            Rule("FND-GROUP-001", "medium", "identity.group", "Groep heeft geen eigenaar", "group.read", "Wijs minimaal één actieve eigenaar toe."),
            Rule("FND-GROUP-002", "high", "identity.group", "Direct lidmaatschapsbeheer is niet geldig voor deze groep", "group.read", "Gebruik de geldige bron of membershipregel."),
            Rule("FND-LIC-001", "high", "identity.user", "Licentieprovisioning bevat fouten", "license.read", "Onderzoek de genormaliseerde assignmentfout."),
            Rule("FND-LIC-002", "high", "identity.user", "Gelicenseerde gebruiker heeft geen gebruikslocatie", "license.read", "Stel eerst een geldige ISO-gebruikslocatie in."),
            Rule("FND-LIC-003", "high", "licensing.sku", "Onvoldoende licentiecapaciteit voor het gevraagde profiel", "license.read", "Verlaag de batch of verhoog beschikbare capaciteit."),
            Rule("FND-MBX-001", "high", "exchange.mailbox", "Externe mailboxforwarding is ingeschakeld", "mailbox.forwarding.read", "Controleer het externe doel en schakel forwarding uit wanneer die niet is toegestaan."),
            Rule("FND-MBX-002", "medium", "exchange.mailbox", "Mailboxdelegatie verwijst naar een onoplosbare of verwijderde principal", "mailbox.delegation.read", "Verwijder of herstel de onoplosbare delegatie."),
            Rule("FND-AZ-001", "medium", "azure.resource", "Resource mist owner-tag", "azure.resource.read", "Voeg een geldige owner-tag toe volgens governancebeleid."),
            Rule("FND-AZ-002", "medium", "azure.resource", "Managed disk lijkt niet gekoppeld", "azure.resource.read", "Verifieer afhankelijkheden en ruim de disk gecontroleerd op."),
            Rule("FND-AZ-003", "medium", "azure.resource", "Publiek IP-adres lijkt niet gekoppeld", "azure.resource.read", "Verifieer associaties en ruim het adres gecontroleerd op."),
            Rule("FND-PLATFORM-001", "medium", "platform.providerConnection", "Providerpermissions zijn onvolledig", null, "Herconnect met de minimaal vereiste delegated permissions en rollen."),
            Rule("FND-PLATFORM-002", "high", "platform.providerConnection", "Inventaris is te oud", null, "Herstel de provider en voer een begrensde inventorysync uit."),
            Rule("FND-PLATFORM-003", "high", "platform.providerConnection", "Worker- of providermodule is incompatibel", null, "Herstel de gepinde worker- en providerversies."),
            Rule("FND-PLATFORM-012", "critical", "platform.audit", "Auditwrite of integriteitscontrole is mislukt", null, "Stop wijzigingen en herstel auditintegriteit.")
        }.ToDictionary(item => item.Code, StringComparer.Ordinal);

    public async Task<FindingEvaluationSnapshot> EvaluateAsync(
        Guid tenantId,
        Guid actorId,
        IReadOnlyList<string> requestedScopes,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var scopes = NormalizeScopes(requestedScopes);
        var candidates = new List<FindingCandidate>();
        var diagnostics = new List<string>();
        var verifiable = new HashSet<string>(StringComparer.Ordinal);
        var objects = await database.ManagedObjects.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.DeletedAt == null)
            .ToListAsync(cancellationToken);
        var relationships = await database.ManagedRelationships.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.DeletedAt == null)
            .ToListAsync(cancellationToken);
        var capabilities = await database.Capabilities.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.ActorId == actorId)
            .ToDictionaryAsync(item => item.Code, StringComparer.Ordinal, cancellationToken);
        var providers = await database.ProviderConnections.AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .ToListAsync(cancellationToken);

        if (forceRefresh)
        {
            diagnostics.Add("Force-refresh is gevraagd; M8 evalueert uitsluitend terugleesbare inventory en markeert ontbrekende of oude dekking als UnableToVerify.");
        }

        bool CanEvaluate(string ruleCode, string providerCode)
        {
            var definition = Rules[ruleCode];
            if (definition.Capability is null)
            {
                verifiable.Add(ruleCode);
                return true;
            }

            if (capabilities.TryGetValue(definition.Capability, out var capability)
                && capability.Availability is "available" or "readOnly"
                && (capability.ValidUntil is null || capability.ValidUntil > now))
            {
                verifiable.Add(ruleCode);
                return true;
            }

            var provider = providers.FirstOrDefault(item => item.ProviderCode == providerCode);
            AddCandidate(
                candidates,
                ruleCode,
                provider?.Id,
                "platform.providerConnection",
                $"permission:{definition.Capability}",
                "unableToVerify",
                new Dictionary<string, object?>
                {
                    ["fact"] = "requiredCapabilityUnavailable",
                    ["requiredCapability"] = definition.Capability,
                    ["provider"] = providerCode,
                    ["availability"] = capability?.Availability ?? "unavailable",
                    ["reasonCode"] = capability?.ReasonCode ?? "capability.missing",
                    ["freshness"] = "unknown",
                    ["missingData"] = new[] { definition.TargetType },
                    ["automaticRemediation"] = false
                });
            diagnostics.Add($"{ruleCode} is niet verifieerbaar: capability {definition.Capability} ontbreekt.");
            return false;
        }

        if (scopes.Contains("identity"))
        {
            if (CanEvaluate("FND-IDENTITY-001", McopConstants.GraphProviderCode))
            {
                var managerSources = relationships
                    .Where(item => item.RelationshipType == "MANAGED_BY" && item.FreshUntil > now)
                    .Select(item => item.SourceObjectId)
                    .ToHashSet();
                foreach (var user in objects.Where(item => item.ObjectType == "identity.user" && item.Status == "active"))
                {
                    if (managerSources.Contains(user.Id))
                    {
                        continue;
                    }

                    var coverage = Json(user.CoverageJson);
                    var managerCoverage = String(coverage, "manager") ?? "unknown";
                    AddCandidate(
                        candidates,
                        "FND-IDENTITY-001",
                        user.Id,
                        user.ObjectType,
                        "manager",
                        user.FreshUntil > now && managerCoverage == "complete" ? "new" : "unableToVerify",
                        Evidence(user, "managerAbsent", new Dictionary<string, object?>
                        {
                            ["managerCoverage"] = managerCoverage,
                            ["missingData"] = managerCoverage == "complete" ? Array.Empty<string>() : new[] { "managerRelation" }
                        }));
                }
            }

            if (CanEvaluate("FND-IDENTITY-003", McopConstants.GraphProviderCode))
            {
                foreach (var user in objects.Where(item =>
                             item.ObjectType == "identity.user"
                             && string.Equals(item.SourceOfAuthority, "unknown", StringComparison.OrdinalIgnoreCase)))
                {
                    AddCandidate(candidates, "FND-IDENTITY-003", user.Id, user.ObjectType, "sourceOfAuthority", "new",
                        Evidence(user, "sourceOfAuthorityUnknown"));
                }
            }
        }

        if (scopes.Contains("groups") && CanEvaluate("FND-GROUP-001", McopConstants.GraphProviderCode))
        {
            var owners = relationships
                .Where(item => item.RelationshipType == "OWNED_BY" && item.FreshUntil > now)
                .Select(item => item.SourceObjectId)
                .ToHashSet();
            foreach (var group in objects.Where(item => item.ObjectType == "identity.group" && !owners.Contains(item.Id)))
            {
                var coverage = String(Json(group.CoverageJson), "owners") ?? "unknown";
                AddCandidate(
                    candidates,
                    "FND-GROUP-001",
                    group.Id,
                    group.ObjectType,
                    "owner",
                    group.FreshUntil > now && coverage == "complete" ? "new" : "unableToVerify",
                    Evidence(group, "ownerAbsent", new Dictionary<string, object?>
                    {
                        ["ownerCoverage"] = coverage,
                        ["missingData"] = coverage == "complete" ? Array.Empty<string>() : new[] { "owners" }
                    }));
            }

            verifiable.Add("FND-GROUP-002");
            foreach (var group in objects.Where(item => item.ObjectType == "identity.group"))
            {
                var properties = Json(group.PropertiesJson);
                if (String(properties, "membershipType") == "dynamic" || Boolean(properties, "readOnly"))
                {
                    AddCandidate(candidates, "FND-GROUP-002", group.Id, group.ObjectType, "membershipPolicy", "new",
                        Evidence(group, "directMembershipUnsupported", new Dictionary<string, object?>
                        {
                            ["membershipType"] = String(properties, "membershipType"),
                            ["readOnly"] = Boolean(properties, "readOnly")
                        }));
                }
            }
        }

        if (scopes.Contains("licensing") && CanEvaluate("FND-LIC-001", McopConstants.GraphProviderCode))
        {
            var assignments = await database.UserLicenseAssignments.AsNoTracking()
                .Where(item => item.TenantId == tenantId && item.DeletedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var group in assignments
                         .Where(item => item.AssignmentState.Contains("error", StringComparison.OrdinalIgnoreCase)
                             || item.AssignmentError != null)
                         .GroupBy(item => item.UserObjectId))
            {
                var target = objects.FirstOrDefault(item => item.Id == group.Key);
                if (target is null)
                {
                    continue;
                }

                AddCandidate(candidates, "FND-LIC-001", target.Id, target.ObjectType, "assignmentError", "new",
                    Evidence(target, "licenseAssignmentError", new Dictionary<string, object?>
                    {
                        ["assignmentStates"] = group.Select(item => item.AssignmentState).Distinct().Order().ToArray(),
                        ["errorCodes"] = group.Select(item => item.AssignmentError).Where(item => item != null).Distinct().Order().ToArray()
                    }));
            }

            verifiable.Add("FND-LIC-002");
            foreach (var group in assignments.GroupBy(item => item.UserObjectId))
            {
                var user = objects.FirstOrDefault(item => item.Id == group.Key);
                if (user is null)
                {
                    continue;
                }

                var usageLocation = String(Json(user.PropertiesJson), "usageLocation");
                if (string.IsNullOrWhiteSpace(usageLocation))
                {
                    AddCandidate(candidates, "FND-LIC-002", user.Id, user.ObjectType, "usageLocation", "new",
                        Evidence(user, "licensedWithoutUsageLocation", new Dictionary<string, object?>
                        {
                            ["effectiveAssignmentCount"] = group.Count(),
                            ["usageLocation"] = null
                        }));
                }
            }
        }

        if (scopes.Contains("exchange"))
        {
            if (CanEvaluate("FND-MBX-001", McopConstants.ExchangeProviderCode))
            {
                foreach (var mailbox in objects.Where(item => item.ObjectType == "exchange.mailbox"))
                {
                    var state = Json(mailbox.PropertiesJson);
                    if (Boolean(state, "externalForwarding"))
                    {
                        AddCandidate(candidates, "FND-MBX-001", mailbox.Id, mailbox.ObjectType, "externalForwarding", "new",
                            Evidence(mailbox, "externalForwardingEnabled", new Dictionary<string, object?>
                            {
                                ["externalForwarding"] = true,
                                ["forwardingTargetClass"] = "external"
                            }));
                    }
                }
            }

            if (CanEvaluate("FND-MBX-002", McopConstants.ExchangeProviderCode))
            {
                var activeIds = objects.Select(item => item.Id).ToHashSet();
                foreach (var relationship in relationships.Where(item =>
                             item.RelationshipType.StartsWith("MAILBOX_", StringComparison.Ordinal)
                             && !activeIds.Contains(item.TargetObjectId)))
                {
                    var mailbox = objects.FirstOrDefault(item => item.Id == relationship.SourceObjectId);
                    if (mailbox is not null)
                    {
                        AddCandidate(candidates, "FND-MBX-002", mailbox.Id, mailbox.ObjectType,
                            $"delegation:{relationship.Id:D}", "new",
                            Evidence(mailbox, "delegationPrincipalUnresolved", new Dictionary<string, object?>
                            {
                                ["relationshipId"] = relationship.Id,
                                ["permissionType"] = relationship.RelationshipType,
                                ["principalResolved"] = false
                            }));
                    }
                }
            }
        }

        if (scopes.Contains("azure") && CanEvaluate("FND-AZ-001", McopConstants.AzureProviderCode))
        {
            var azure = objects.Where(item => item.ProviderCode == McopConstants.AzureProviderCode).ToArray();
            var referencedResources = azure
                .SelectMany(item => Strings(Json(item.PropertiesJson), "dependencyResourceIds"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var resource in azure)
            {
                var properties = Json(resource.PropertiesJson);
                var tags = properties.TryGetProperty("tags", out var tagElement)
                    && tagElement.ValueKind == JsonValueKind.Object
                    ? tagElement
                    : default;
                var environment = String(properties, "environment");
                var owner = tags.ValueKind == JsonValueKind.Object ? String(tags, "owner") : null;
                if (!string.IsNullOrWhiteSpace(environment) && string.IsNullOrWhiteSpace(owner))
                {
                    AddCandidate(candidates, "FND-AZ-001", resource.Id, resource.ObjectType, "ownerTag", "new",
                        Evidence(resource, "ownerTagMissing", new Dictionary<string, object?>
                        {
                            ["environment"] = environment,
                            ["ownerTagPresent"] = false
                        }));
                }

                var resourceType = String(properties, "resourceType");
                if (resourceType == "microsoft.compute/disks" && !referencedResources.Contains(resource.ExternalId))
                {
                    AddCandidate(candidates, "FND-AZ-002", resource.Id, resource.ObjectType, "attachment", "new",
                        Evidence(resource, "diskAttachmentAbsent", new Dictionary<string, object?>
                        {
                            ["dependencyCoverage"] = "complete",
                            ["associated"] = false
                        }));
                }
                else if (resourceType == "microsoft.network/publicipaddresses"
                         && !referencedResources.Contains(resource.ExternalId))
                {
                    AddCandidate(candidates, "FND-AZ-003", resource.Id, resource.ObjectType, "association", "new",
                        Evidence(resource, "publicIpAssociationAbsent", new Dictionary<string, object?>
                        {
                            ["dependencyCoverage"] = "complete",
                            ["associated"] = false
                        }));
                }
            }

            verifiable.Add("FND-AZ-002");
            verifiable.Add("FND-AZ-003");
        }

        if (scopes.Contains("platform"))
        {
            verifiable.UnionWith(["FND-PLATFORM-001", "FND-PLATFORM-002", "FND-PLATFORM-003", "FND-PLATFORM-012"]);
            var requiredCapabilities = Rules.Values
                .Where(item => item.Capability is not null)
                .Select(item => item.Capability!)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            foreach (var provider in providers)
            {
                var missing = capabilities.Values
                    .Where(item => item.Provider == provider.ProviderCode
                        && requiredCapabilities.Contains(item.Code, StringComparer.Ordinal)
                        && item.Availability is not ("available" or "readOnly"))
                    .Select(item => new { item.Code, item.Availability, item.ReasonCode })
                    .OrderBy(item => item.Code)
                    .ToArray();
                if (missing.Length > 0)
                {
                    AddCandidate(candidates, "FND-PLATFORM-001", provider.Id, "platform.providerConnection",
                        "requiredCapabilities", "new", new Dictionary<string, object?>
                        {
                            ["fact"] = "providerPermissionsIncomplete",
                            ["provider"] = provider.ProviderCode,
                            ["missingCapabilities"] = missing,
                            ["checkedAt"] = now,
                            ["freshness"] = "current",
                            ["automaticRemediation"] = false
                        });
                }

                var providerObjects = objects.Where(item => item.ProviderCode == provider.ProviderCode).ToArray();
                if (providerObjects.Length > 0 && providerObjects.Any(item => item.FreshUntil <= now))
                {
                    AddCandidate(candidates, "FND-PLATFORM-002", provider.Id, "platform.providerConnection",
                        "inventoryFreshness", "new", new Dictionary<string, object?>
                        {
                            ["fact"] = "inventoryFreshnessExceeded",
                            ["provider"] = provider.ProviderCode,
                            ["staleObjectCount"] = providerObjects.Count(item => item.FreshUntil <= now),
                            ["oldestCollectedAt"] = providerObjects.Min(item => item.CollectedAt),
                            ["checkedAt"] = now,
                            ["freshness"] = "stale",
                            ["automaticRemediation"] = false
                        });
                }

                if (string.IsNullOrWhiteSpace(provider.ModuleOrApiVersionsJson)
                    || provider.ModuleOrApiVersionsJson == "{}")
                {
                    AddCandidate(candidates, "FND-PLATFORM-003", provider.Id, "platform.providerConnection",
                        "moduleCompatibility", "new", new Dictionary<string, object?>
                        {
                            ["fact"] = "providerVersionUnknown",
                            ["provider"] = provider.ProviderCode,
                            ["checkedAt"] = now,
                            ["automaticRemediation"] = false
                        });
                }
            }

            if (await database.AuditEvents.AsNoTracking().AnyAsync(item =>
                    item.TenantId == tenantId
                    && (item.EventType == "AuditIntegrityFailed" || item.EventType == "AuditWriteFailed"),
                    cancellationToken))
            {
                AddCandidate(candidates, "FND-PLATFORM-012", null, "platform.audit", "auditIntegrity", "new",
                    new Dictionary<string, object?>
                    {
                        ["fact"] = "auditIntegrityFailureRecorded",
                        ["checkedAt"] = now,
                        ["freshness"] = "current",
                        ["automaticRemediation"] = false
                    });
            }
        }

        return new FindingEvaluationSnapshot(
            candidates
                .Select(item => item with { Fingerprint = Hash($"{tenantId:D}|{item.Fingerprint}") })
                .OrderBy(item => item.RuleCode)
                .ThenBy(item => item.TargetObjectId)
                .ToArray(),
            verifiable.Order().ToArray(),
            diagnostics,
            now);
    }

    public async Task<FindingReconciliationResult> ReconcileAsync(
        Guid tenantId,
        Guid actorId,
        string correlationId,
        FindingEvaluationSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var existing = await database.Findings
            .Where(item => item.TenantId == tenantId)
            .ToListAsync(cancellationToken);
        var exceptions = await database.FindingExceptions
            .Where(item => item.TenantId == tenantId && item.Status == "active")
            .ToListAsync(cancellationToken);
        var byFingerprint = existing.ToDictionary(item => item.Fingerprint, StringComparer.Ordinal);
        var observed = snapshot.Candidates.Select(item => item.Fingerprint).ToHashSet(StringComparer.Ordinal);
        var created = 0;
        var updated = 0;
        var reopened = 0;
        var resolved = 0;

        foreach (var candidate in snapshot.Candidates)
        {
            if (!byFingerprint.TryGetValue(candidate.Fingerprint, out var finding))
            {
                finding = new Finding
                {
                    Id = DeterministicGuid.Create($"mcop:finding:{tenantId:D}:{candidate.Fingerprint}"),
                    TenantId = tenantId,
                    TargetObjectId = candidate.TargetObjectId,
                    TargetType = candidate.TargetType,
                    RuleCode = candidate.RuleCode,
                    RuleVersion = candidate.RuleVersion,
                    Fingerprint = candidate.Fingerprint,
                    Severity = candidate.Severity,
                    Status = candidate.Status,
                    Title = candidate.Title,
                    EvidenceJson = Serialize(candidate.Evidence),
                    Recommendation = candidate.Recommendation,
                    DueAt = snapshot.EvaluatedAt.Add(DefaultSla(candidate.Severity)),
                    FirstDetectedAt = snapshot.EvaluatedAt,
                    LastDetectedAt = snapshot.EvaluatedAt,
                    CreatedAt = now,
                    UpdatedAt = now,
                    RowVersion = 1
                };
                database.Findings.Add(finding);
                byFingerprint.Add(finding.Fingerprint, finding);
                created++;
                continue;
            }

            var activeException = exceptions.FirstOrDefault(item => item.FindingId == finding.Id);
            if (activeException is not null && activeException.ExpiresAt <= now)
            {
                activeException.Status = "expired";
                activeException.UpdatedAt = now;
                finding.Status = "reopened";
                finding.DueAt = snapshot.EvaluatedAt.Add(DefaultSla(finding.Severity));
                reopened++;
            }
            else if (activeException is null && finding.Status == "resolved")
            {
                finding.Status = "reopened";
                finding.ResolvedAt = null;
                finding.DueAt = snapshot.EvaluatedAt.Add(DefaultSla(finding.Severity));
                reopened++;
            }
            else if (activeException is null && candidate.Status == "unableToVerify")
            {
                finding.Status = "unableToVerify";
            }
            else if (activeException is null && finding.Status == "unableToVerify" && candidate.Status == "new")
            {
                finding.Status = "new";
            }

            finding.EvidenceJson = Serialize(candidate.Evidence);
            finding.LastDetectedAt = snapshot.EvaluatedAt;
            finding.UpdatedAt = now;
            finding.RowVersion++;
            updated++;
        }

        var verifiable = snapshot.VerifiableRuleCodes.ToHashSet(StringComparer.Ordinal);
        foreach (var finding in existing.Where(item =>
                     !observed.Contains(item.Fingerprint)
                     && verifiable.Contains(item.RuleCode)
                     && item.Status is not "resolved"))
        {
            finding.Status = "resolved";
            finding.ResolvedAt = now;
            finding.UpdatedAt = now;
            finding.RowVersion++;
            foreach (var activeException in exceptions.Where(item => item.FindingId == finding.Id))
            {
                activeException.Status = "superseded";
                activeException.UpdatedAt = now;
            }

            resolved++;
        }

        var active = byFingerprint.Values
            .Where(item => item.Status != "resolved")
            .GroupBy(item => item.Severity)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var payload = new
        {
            workflowCode = McopConstants.HealthWorkflowCode,
            workflowVersion = McopConstants.HealthWorkflowVersion,
            created,
            updated,
            reopened,
            resolved,
            unableToVerify = snapshot.Candidates.Count(item => item.Status == "unableToVerify"),
            activeBySeverity = active,
            ruleCount = Rules.Count,
            automaticRemediation = false
        };
        var payloadJson = Serialize(payload);
        database.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = actorId,
            OccurredAt = now,
            EventType = "FindingReconciliationCompleted",
            TargetType = "tenant",
            TargetId = tenantId.ToString("D"),
            CorrelationId = correlationId,
            Classification = "confidential",
            Summary = "De versioned healthscan heeft findings deterministisch gereconcileerd zonder automatische remediation.",
            PayloadJson = payloadJson,
            PayloadHash = Hash(payloadJson)
        });
        await database.SaveChangesAsync(cancellationToken);
        return new FindingReconciliationResult(
            created,
            updated,
            reopened,
            resolved,
            snapshot.Candidates.Count(item => item.Status == "unableToVerify"),
            active);
    }

    private static HashSet<string> NormalizeScopes(IReadOnlyList<string> requested)
    {
        var allowed = new HashSet<string>(
            ["identity", "groups", "licensing", "exchange", "azure", "platform"],
            StringComparer.Ordinal);
        if (requested.Count == 0)
        {
            return allowed;
        }

        var normalized = requested
            .Select(item => item.Trim().ToLowerInvariant())
            .Where(allowed.Contains)
            .ToHashSet(StringComparer.Ordinal);
        return normalized;
    }

    private static TimeSpan DefaultSla(string severity) => severity switch
    {
        "critical" => TimeSpan.FromHours(4),
        "high" => TimeSpan.FromDays(1),
        "medium" => TimeSpan.FromDays(7),
        "low" => TimeSpan.FromDays(30),
        _ => TimeSpan.FromDays(30)
    };

    private IReadOnlyDictionary<string, object?> Evidence(
        ManagedObject target,
        string fact,
        IReadOnlyDictionary<string, object?>? additional = null)
    {
        var evidence = new Dictionary<string, object?>
        {
            ["fact"] = fact,
            ["source"] = target.ProviderCode,
            ["targetExternalId"] = target.ExternalId,
            ["providerVersion"] = target.ProviderVersion,
            ["inventoryVersion"] = target.InventoryVersion,
            ["collectedAt"] = target.CollectedAt,
            ["freshUntil"] = target.FreshUntil,
            ["freshness"] = target.FreshUntil > clock.UtcNow ? "fresh" : "stale",
            ["coverage"] = Json(target.CoverageJson),
            ["automaticRemediation"] = false
        };
        if (additional is not null)
        {
            foreach (var item in additional)
            {
                evidence[item.Key] = item.Value;
            }
        }

        return evidence;
    }

    private static void AddCandidate(
        ICollection<FindingCandidate> candidates,
        string ruleCode,
        Guid? targetId,
        string targetType,
        string evidenceKey,
        string status,
        IReadOnlyDictionary<string, object?> evidence)
    {
        var rule = Rules[ruleCode];
        var stableTarget = targetId?.ToString("D") ?? "tenant";
        var fingerprint = Hash($"{rule.Code}|1|{stableTarget}|{evidenceKey}");
        if (candidates.Any(item => item.Fingerprint == fingerprint))
        {
            return;
        }

        candidates.Add(new FindingCandidate(
            rule.Code,
            1,
            rule.Severity,
            status,
            targetId,
            targetType,
            rule.Title,
            fingerprint,
            evidence,
            rule.Recommendation));
    }

    private static JsonElement Json(string json) =>
        JsonSerializer.Deserialize<JsonElement>(json, JsonOptions);

    private static string? String(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool Boolean(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.True;

    private static IReadOnlyList<string> Strings(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .Where(item => item is not null)
                .Cast<string>()
                .ToArray()
            : [];

    private static string Serialize(object value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static RuleDefinition Rule(
        string code,
        string severity,
        string targetType,
        string title,
        string? capability,
        string recommendation) =>
        new(code, severity, targetType, title, capability, recommendation);

    private sealed record RuleDefinition(
        string Code,
        string Severity,
        string TargetType,
        string Title,
        string? Capability,
        string Recommendation);
}
