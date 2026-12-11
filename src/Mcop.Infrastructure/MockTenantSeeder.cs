using System.Text.Json;
using Mcop.Application;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mcop.Infrastructure;

public static class MockTenantSeeder
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string CanonicalDemoActorRolesJson = JsonSerializer.Serialize(
        new[]
        {
            McopConstants.CloudAdministratorRole,
            McopConstants.PlatformAdministratorRole
        },
        JsonOptions);

    public static async Task SeedAsync(
        McopDbContext context,
        string mockScenario,
        CancellationToken cancellationToken) =>
        await SeedAsync(context, mockScenario, 1, cancellationToken);

    public static async Task SeedAsync(
        McopDbContext context,
        string mockScenario,
        int companyScale,
        CancellationToken cancellationToken)
    {
        await NormalizeCanonicalDemoActorRolesAsync(context, cancellationToken);

        var scale = Math.Clamp(companyScale, 1, 40);
        var userCount = 120 * scale;
        var existingUserCount = await context.ManagedObjects.CountAsync(
            item => item.TenantId == McopConstants.MockTenantId
                && item.ObjectType == "identity.user"
                && item.DeletedAt == null,
            cancellationToken);
        if (await context.Tenants.AnyAsync(cancellationToken)
            && existingUserCount >= userCount)
        {
            await BackfillM3ProviderUsersAsync(context, cancellationToken);
            if (!await context.ManagedObjects.AnyAsync(
                    item => item.TenantId == McopConstants.MockTenantId
                        && item.ObjectType == "identity.group",
                    cancellationToken))
            {
                SeedGroupsAndRelationships(
                    context,
                    McopConstants.MockTenantId,
                    DateTimeOffset.UtcNow);
                await context.SaveChangesAsync(cancellationToken);
            }

            await EnsureLicensingFoundationAsync(context, scale, cancellationToken);
            await EnsureExchangeFoundationAsync(context, scale, cancellationToken);
            await EnsureAzureFoundationAsync(context, scale, cancellationToken);
            await EnsureProviderFoundationAsync(context, mockScenario, scale, cancellationToken);
            await EnsureMultiTenantHybridFoundationAsync(context, mockScenario, cancellationToken);
            await EnsureEnterpriseDemoEvidenceAsync(context, scale, cancellationToken);
            await RefreshExistingDemoFreshnessAsync(context, cancellationToken);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var tenant = await context.Tenants.SingleOrDefaultAsync(
            item => item.Id == McopConstants.MockTenantId,
            cancellationToken);
        if (tenant is null)
        {
            tenant = new Tenant
            {
                Id = McopConstants.MockTenantId,
                ExternalTenantId = "itworx-tech-demo.example",
                DisplayName = "ITWorx.tech Demo",
                PrimaryDomain = "northwind.example",
                Environment = "sandbox",
                Mode = "read-only",
                Cloud = "public",
                CreatedAt = now,
                ConcurrencyVersion = 1
            };
            context.Tenants.Add(tenant);
        }
        else if (tenant.DisplayName != "ITWorx.tech Demo")
        {
            // Hernoem een bestaande demo-tenant naar de publieke demonaam.
            tenant.DisplayName = "ITWorx.tech Demo";
        }

        var actor = await context.PlatformUsers.SingleOrDefaultAsync(
            item => item.Id == McopConstants.MockActorId,
            cancellationToken);
        if (actor is null)
        {
            actor = new PlatformUser
            {
                Id = McopConstants.MockActorId,
                TenantId = tenant.Id,
                DisplayName = "Alex Admin",
                Email = "alex.admin@northwind.example",
                DirectoryExternalId = McopConstants.MockActorDirectoryExternalId,
                RolesJson = CanonicalDemoActorRolesJson
            };
            context.PlatformUsers.Add(actor);
        }

        var givenNames = new[]
        {
            "Mila", "Noor", "Liam", "Yara", "Finn", "Sofia", "Lucas", "Lina", "Mats", "Emma",
            "Jules", "Nina", "Bram", "Sara", "Daan", "Liv", "Sem", "Ella", "Bo", "Tess"
        };
        var surnames = new[]
        {
            "Jansen", "De Smet", "Peeters", "Mulder", "Jacobs", "Willems", "Bos", "Maes", "Visser", "Claes",
            "Smit", "Goossens"
        };

        for (var index = existingUserCount; index < userCount; index++)
        {
            var given = givenNames[index % givenNames.Length];
            var surname = surnames[(index / givenNames.Length + index) % surnames.Length];
            var displayName = index == 0 ? "Mila Jansen" : $"{given} {surname} {index + 1:000}";
            var externalId = $"mock-user-{index + 1:000}";
            var userType = index > 0 && index % 11 == 0 ? "guest" : "member";
            var source = userType == "guest"
                ? "external"
                : index % 17 == 4
                    ? "hybridOnPremises"
                    : index == 7
                        ? "unknown"
                        : "cloud";
            var enabled = index % 13 != 3;
            var privileged = index % 37 == 0 && index > 4;

            if (index == 1)
            {
                displayName = "Emergency Access 01";
                externalId = "mock-breakglass-01";
                privileged = true;
            }
            else if (index == 2)
            {
                displayName = "Alex Admin";
                externalId = McopConstants.MockActorDirectoryExternalId;
                privileged = true;
            }

            var slug = displayName
                .ToLowerInvariant()
                .Replace(' ', '.')
                .Replace("é", "e", StringComparison.Ordinal)
                .Replace("ë", "e", StringComparison.Ordinal);
            var objectId = DeterministicGuid.Create($"mcop:user:{externalId}");
            var properties = new
            {
                userPrincipalName = $"{slug}@northwind.example",
                mail = $"{slug}@northwind.example",
                userType,
                usageLocation = index % 19 == 0 ? null : "BE",
                department = new[] { "Operations", "Finance", "Sales", "Support" }[index % 4],
                jobTitle = new[] { "Cloud specialist", "Analist", "Accountmanager", "Support engineer" }[index % 4],
                officeLocation = new[] { "Brussels", "Antwerp", "Ghent" }[index % 3],
                onPremisesSyncEnabled = source == "hybridOnPremises",
                manager = index % 9 == 0 ? null : "Morgan Manager",
                licenses = index % 7 == 0 ? Array.Empty<string>() : new[] { "M365_E3" }
            };
            context.ManagedObjects.Add(new ManagedObject
            {
                Id = objectId,
                TenantId = tenant.Id,
                ProviderCode = McopConstants.GraphProviderCode,
                ExternalId = externalId,
                ObjectType = "identity.user",
                DisplayName = displayName,
                CanonicalName = $"{slug}@northwind.example",
                Status = enabled ? "active" : "disabled",
                SourceOfAuthority = source,
                Risk = privileged ? "high" : "low",
                Health = enabled ? "healthy" : "attention",
                AccountEnabled = enabled,
                IsPrivileged = privileged,
                PropertiesJson = JsonSerializer.Serialize(properties, JsonOptions),
                ProviderVersion = 1,
                InventoryVersion = 1,
                CollectionMethod = "mock-seed",
                CoverageJson = JsonSerializer.Serialize(new
                {
                    manager = index % 9 == 0 ? "unknown" : "complete",
                    directMembership = "complete",
                    transitiveMembership = "complete"
                }, JsonOptions),
                CollectedAt = now.AddMinutes(-5),
                FreshUntil = now.AddMinutes(25)
            });
            context.MockProviderUsers.Add(new MockProviderUser
            {
                ObjectId = objectId,
                TenantId = tenant.Id,
                ExternalId = externalId,
                AccountEnabled = enabled,
                UsageLocation = index % 19 == 0 ? null : "BE",
                Department = new[] { "Operations", "Finance", "Sales", "Support" }[index % 4],
                JobTitle = new[] { "Cloud specialist", "Analist", "Accountmanager", "Support engineer" }[index % 4],
                OfficeLocation = new[] { "Brussels", "Antwerp", "Ghent" }[index % 3],
                ManagerObjectId = index % 9 == 0
                    ? null
                    : DeterministicGuid.Create("mcop:user:mock-user-010"),
                SourceOfAuthority = source,
                Version = 1,
                LastChangedAt = now.AddMinutes(-5)
            });

            if (index is 1 or 2)
            {
                context.ProtectedObjects.Add(new ProtectedObject
                {
                    Id = DeterministicGuid.Create($"mcop:protection:{externalId}"),
                    TenantId = tenant.Id,
                    ObjectId = objectId,
                    ProtectionLevel = index == 1 ? "Immutable" : "BlockWrite",
                    Reason = index == 1
                        ? "Fictioneel break-glassaccount is onveranderlijk beschermd."
                        : "De huidige actor is beschermd tegen self-lockout.",
                    BlockedActionsJson = JsonSerializer.Serialize(
                        new[]
                        {
                            McopConstants.DisableUserActionCode,
                            McopConstants.EnableUserActionCode,
                            McopConstants.RevokeSessionsActionCode,
                            McopConstants.SetUsageLocationActionCode,
                            McopConstants.UpdateUserProfileActionCode,
                            McopConstants.AddGroupMemberActionCode,
                            McopConstants.RemoveGroupMemberActionCode,
                            McopConstants.AssignLicenseActionCode,
                            McopConstants.RemoveLicenseActionCode
                        },
                        JsonOptions),
                    Immutable = index == 1
                });
            }
        }

        var groupsAlreadySeeded = await context.ManagedObjects.AnyAsync(
            item => item.TenantId == tenant.Id
                && item.ObjectType == "identity.group"
                && item.DeletedAt == null,
            cancellationToken);
        if (groupsAlreadySeeded)
        {
            SeedManagerRelationships(context, tenant.Id, now, existingUserCount, userCount);
        }
        else
        {
            SeedGroupsAndRelationships(context, tenant.Id, now, userCount);
        }

        await context.SaveChangesAsync(cancellationToken);
        await EnsureLicensingFoundationAsync(context, scale, cancellationToken);
        await EnsureExchangeFoundationAsync(context, scale, cancellationToken);
        await EnsureAzureFoundationAsync(context, scale, cancellationToken);
        await EnsureProviderFoundationAsync(context, mockScenario, scale, cancellationToken);
        await EnsureMultiTenantHybridFoundationAsync(context, mockScenario, cancellationToken);
        await EnsureEnterpriseDemoEvidenceAsync(context, scale, cancellationToken);
    }

    private static async Task NormalizeCanonicalDemoActorRolesAsync(
        McopDbContext context,
        CancellationToken cancellationToken)
    {
        var actor = await context.PlatformUsers.SingleOrDefaultAsync(
            item => item.Id == McopConstants.MockActorId
                && item.TenantId == McopConstants.MockTenantId
                && item.DirectoryExternalId == McopConstants.MockActorDirectoryExternalId,
            cancellationToken);
        if (actor is null
            || string.Equals(actor.RolesJson, CanonicalDemoActorRolesJson, StringComparison.Ordinal))
        {
            return;
        }

        actor.RolesJson = CanonicalDemoActorRolesJson;
        await context.SaveChangesAsync(cancellationToken);
    }

    private static async Task EnsureEnterpriseDemoEvidenceAsync(
        McopDbContext context,
        int scale,
        CancellationToken cancellationToken)
    {
        if (scale <= 1) return;
        var now = DateTimeOffset.UtcNow;
        var failedBootstrapRuns = await context.InventorySyncRuns
            .Where(item => item.TenantId == McopConstants.MockTenantId
                && item.ProviderCode == McopConstants.GraphProviderCode
                && item.Scope == McopConstants.LicenseInventoryScope
                && item.Status == "failed"
                && item.CorrelationId.StartsWith("demo-bootstrap-"))
            .ToListAsync(cancellationToken);
        if (failedBootstrapRuns.Count > 0)
        {
            const string reconciliationCorrelationId = "demo-seed-reconciliation-license-inventory";
            var reconciliationRun = await context.InventorySyncRuns.SingleOrDefaultAsync(
                item => item.TenantId == McopConstants.MockTenantId
                    && item.ProviderCode == McopConstants.GraphProviderCode
                    && item.Scope == McopConstants.LicenseInventoryScope
                    && item.CorrelationId == reconciliationCorrelationId,
                cancellationToken);
            if (reconciliationRun is null)
            {
                reconciliationRun = new InventorySyncRun
                {
                    Id = DeterministicGuid.Create("mcop:demo:inventory:license:seed-reconciliation"),
                    TenantId = McopConstants.MockTenantId,
                    ProviderCode = McopConstants.GraphProviderCode,
                    Scope = McopConstants.LicenseInventoryScope,
                    Mode = "full",
                    Status = "succeeded",
                    RequestedBy = McopConstants.MockActorId,
                    StartedAt = now,
                    CompletedAt = now,
                    CountsJson = "{\"source\":\"enterprise-demo-seed\"}",
                    ErrorsJson = "[]",
                    CorrelationId = reconciliationCorrelationId,
                    Attempt = 1
                };
                context.InventorySyncRuns.Add(reconciliationRun);
                await context.SaveChangesAsync(cancellationToken);
            }

            var failedBootstrapRunIds = failedBootstrapRuns.Select(item => item.Id).ToArray();
            var affectedScopeHealth = await context.ProviderInventoryScopeHealth
                .Where(item => item.TenantId == McopConstants.MockTenantId
                    && failedBootstrapRunIds.Contains(item.LastRunId))
                .ToListAsync(cancellationToken);
            foreach (var scopeHealth in affectedScopeHealth)
            {
                scopeHealth.LastRunId = reconciliationRun.Id;
                scopeHealth.ConnectivityStatus = "connected";
                scopeHealth.HealthStatus = "healthy";
                scopeHealth.DiagnosticsJson = "{\"demo\":true,\"source\":\"enterprise-demo-seed\",\"reconciled\":true}";
                scopeHealth.LastCheckedAt = now;
                scopeHealth.LastSuccessAt = now;
                scopeHealth.LastFailureAt = null;
                scopeHealth.RowVersion++;
            }
        }
        if (!await context.LicenseSkus.AnyAsync(item => item.TenantId == McopConstants.MockTenantId, cancellationToken)
            && !await context.InventorySyncRuns.AnyAsync(
                item => item.TenantId == McopConstants.MockTenantId
                    && item.ProviderCode == McopConstants.GraphProviderCode
                    && item.Scope == McopConstants.LicenseInventoryScope
                    && (item.Status == "queued" || item.Status == "running"),
                cancellationToken))
        {
            context.InventorySyncRuns.Add(new InventorySyncRun
            {
                Id = Guid.NewGuid(),
                TenantId = McopConstants.MockTenantId,
                ProviderCode = McopConstants.GraphProviderCode,
                Scope = McopConstants.LicenseInventoryScope,
                Mode = "full",
                Status = "queued",
                RequestedBy = McopConstants.MockActorId,
                StartedAt = now,
                CountsJson = "{}",
                ErrorsJson = "[]",
                CorrelationId = $"demo-bootstrap-{now:yyyyMMddHHmm}",
                Attempt = 0
            });
        }
        var definitions = new (string Type, string Provider, string Label, int BaseCount)[]
        {
            ("identity.directoryRole", McopConstants.GraphProviderCode, "Directoryrol", 3),
            ("identity.roleAssignment", McopConstants.GraphProviderCode, "Privileged roltoewijzing", 5),
            ("identity.roleEligibility", McopConstants.GraphProviderCode, "PIM eligible rol", 4),
            ("identity.authenticationRegistration", McopConstants.GraphProviderCode, "Authenticatieregistratie", 12),
            ("identity.guest", McopConstants.GraphProviderCode, "Gastaccount", 8),
            ("identity.conditionalAccessPolicy", McopConstants.GraphProviderCode, "Conditional Access-policy", 4),
            ("identity.accessReview", McopConstants.GraphProviderCode, "Access review", 3),
            ("identity.application", McopConstants.GraphProviderCode, "Appregistratie", 6),
            ("identity.servicePrincipal", McopConstants.GraphProviderCode, "Enterprise application", 8),
            ("identity.delegatedConsentGrant", McopConstants.GraphProviderCode, "Consent grant", 5),
            ("identity.applicationCredential", McopConstants.GraphProviderCode, "Applicatiecredential", 5),
            ("collaboration.team", McopConstants.GraphProviderCode, "Team", 6),
            ("collaboration.channel", McopConstants.GraphProviderCode, "Kanaal", 15),
            ("collaboration.channelMembership", McopConstants.GraphProviderCode, "Kanaallidmaatschap", 24),
            ("collaboration.teamPolicy", McopConstants.GraphProviderCode, "Teambeleid", 6),
            ("collaboration.sharePointSite", McopConstants.GraphProviderCode, "SharePoint-site", 8),
            ("collaboration.oneDriveAccount", McopConstants.GraphProviderCode, "OneDrive-account", 18),
            ("exchange.transportRule", McopConstants.ExchangeProviderCode, "Transportregel", 4),
            ("exchange.acceptedDomain", McopConstants.ExchangeProviderCode, "Accepted domain", 3),
            ("exchange.dkimConfig", McopConstants.ExchangeProviderCode, "DKIM-configuratie", 3),
            ("collaboration.dnsHealth", McopConstants.ExchangeProviderCode, "DNS-controle", 3),
            ("collaboration.certificateHealth", McopConstants.ExchangeProviderCode, "Certificaatcontrole", 3),
            ("device.managed", McopConstants.GraphProviderCode, "Beheerd apparaat", 30),
            ("device.directory", McopConstants.GraphProviderCode, "Entra-apparaat", 34),
            ("device.autopilotIdentity", McopConstants.GraphProviderCode, "Autopilot-apparaat", 12),
            ("device.compliancePolicy", McopConstants.GraphProviderCode, "Compliancebeleid", 5),
            ("device.configurationProfile", McopConstants.GraphProviderCode, "Configuratieprofiel", 7),
            ("device.application", McopConstants.GraphProviderCode, "Beheerde applicatie", 9),
            ("azure.roleAssignment", McopConstants.AzureProviderCode, "Azure-roltoewijzing", 8),
            ("azure.policyAssignment", McopConstants.AzureProviderCode, "Policy assignment", 5),
            ("azure.resourceLock", McopConstants.AzureProviderCode, "Resource lock", 4),
            ("azure.networkExposure", McopConstants.AzureProviderCode, "Netwerkblootstelling", 6),
            ("azure.advisorRecommendation", McopConstants.AzureProviderCode, "Advisor-aanbeveling", 7),
            ("azure.backupProtection", McopConstants.AzureProviderCode, "Backupbescherming", 6),
            ("azure.hygieneCandidate", McopConstants.AzureProviderCode, "Hygiënekandidaat", 5),
            ("azure.budget", McopConstants.AzureProviderCode, "Budget", 3),
            ("azure.costAllocation", McopConstants.AzureProviderCode, "Kostenallocatie", 8),
            ("azure.optimizationProposal", McopConstants.AzureProviderCode, "Optimalisatievoorstel", 5),
            ("service.m365Health", McopConstants.GraphProviderCode, "Microsoft 365-servicestatus", 4),
            ("service.azureHealth", McopConstants.AzureProviderCode, "Azure-servicestatus", 3),
            ("security.defenderIncident", McopConstants.GraphProviderCode, "Defender-incident", 4),
            ("security.defenderAlert", McopConstants.GraphProviderCode, "Defender-alert", 8),
            ("security.purviewCase", McopConstants.GraphProviderCode, "Purview-case", 3),
            ("security.purviewRetentionLabel", McopConstants.GraphProviderCode, "Retentielabel", 6),
            ("security.sentinelIncident", McopConstants.AzureProviderCode, "Sentinel-incident", 4)
        };

        var existingObjectIds = (await context.ManagedObjects.AsNoTracking()
                .Where(item => item.TenantId == McopConstants.MockTenantId
                    && item.CollectionMethod == "enterprise-demo-seed")
                .Select(item => item.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        foreach (var definition in definitions)
        {
            var count = Math.Max(definition.BaseCount, definition.BaseCount * scale / 2);
            for (var index = 1; index <= count; index++)
            {
                var externalId = $"demo:{definition.Type}:{index:D3}";
                var id = DeterministicGuid.Create($"mcop:{externalId}");
                if (existingObjectIds.Contains(id)) continue;
                var attention = index % 7 == 0;
                context.ManagedObjects.Add(new ManagedObject
                {
                    Id = id,
                    TenantId = McopConstants.MockTenantId,
                    ProviderCode = definition.Provider,
                    ExternalId = externalId,
                    ObjectType = definition.Type,
                    DisplayName = $"{definition.Label} {index:D2}",
                    CanonicalName = $"{definition.Type}/{index:D3}",
                    Status = attention ? "attention" : "active",
                    SourceOfAuthority = "cloud",
                    Risk = attention ? "medium" : "low",
                    Health = attention ? "attention" : "healthy",
                    AccountEnabled = true,
                    IsPrivileged = definition.Type.Contains("role", StringComparison.OrdinalIgnoreCase),
                    PropertiesJson = JsonSerializer.Serialize(new
                    {
                        owner = new[] { "Cloud Operations", "Security", "Workplace", "Finance" }[index % 4],
                        environment = index % 5 == 0 ? "production" : "corporate",
                        state = attention ? "reviewRequired" : "healthy",
                        lastActivityAt = now.AddHours(-index)
                    }, JsonOptions),
                    ProviderVersion = 1,
                    InventoryVersion = 1,
                    CollectionMethod = "enterprise-demo-seed",
                    CoverageJson = "{\"metadata\":\"complete\"}",
                    CollectedAt = now.AddMinutes(-Math.Min(index, 45)),
                    FreshUntil = now.AddHours(4)
                });
                existingObjectIds.Add(id);
            }
        }

        var findingDefinitions = new (string Code, string Severity, string Title, string Recommendation)[]
        {
            ("FND-IDENTITY-002", "high", "Privileged account zonder recente sterke-authenticatie-evidence", "Controleer authenticatiemethoden en leg een access review vast."),
            ("FND-GROUP-001", "medium", "Samenwerkingsgroep zonder actieve eigenaar", "Wijs minimaal twee verantwoordelijke eigenaars toe."),
            ("FND-LIC-001", "medium", "Licentie-intentie zonder gebruikslocatie", "Vul de gebruikslocatie aan vóór de licentiewijziging."),
            ("FND-MBX-001", "high", "Externe mailboxforwarding vereist beoordeling", "Bevestig zakelijke noodzaak en verwijder forwarding indien overbodig."),
            ("FND-AZ-001", "medium", "Productieresource zonder owner-tag", "Koppel een verantwoordelijke eigenaar en kostenplaats."),
            ("FND-PLATFORM-002", "low", "Inventoryrun nadert freshnessgrens", "Plan een nieuwe read-only synchronisatie.")
        };
        var existingFindingIds = (await context.Findings.AsNoTracking()
                .Where(item => item.TenantId == McopConstants.MockTenantId)
                .Select(item => item.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        foreach (var definition in findingDefinitions)
        {
            var id = DeterministicGuid.Create($"mcop:demo:finding:{definition.Code}");
            if (existingFindingIds.Contains(id)) continue;
            context.Findings.Add(new Finding
            {
                Id = id,
                TenantId = McopConstants.MockTenantId,
                TargetType = "tenant",
                RuleCode = definition.Code,
                RuleVersion = 1,
                Fingerprint = $"demo-{definition.Code.ToLowerInvariant()}",
                Severity = definition.Severity,
                Status = "open",
                Title = definition.Title,
                EvidenceJson = "{\"demo\":true,\"source\":\"enterprise-demo-seed\"}",
                Recommendation = definition.Recommendation,
                DueAt = now.AddDays(definition.Severity == "high" ? 2 : 14),
                FirstDetectedAt = now.AddDays(-3),
                LastDetectedAt = now.AddMinutes(-15),
                CreatedAt = now.AddDays(-3),
                UpdatedAt = now.AddMinutes(-15),
                RowVersion = 1
            });
            existingFindingIds.Add(id);
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static async Task EnsureMultiTenantHybridFoundationAsync(
        McopDbContext context,
        string mockScenario,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var primaryTenant = await context.Tenants.SingleAsync(
            item => item.Id == McopConstants.MockTenantId,
            cancellationToken);
        primaryTenant.Status = "active";
        primaryTenant.EncryptionContextId = $"tenant:{primaryTenant.Id:D}";
        primaryTenant.DataResidency = "Europe";

        var customer = await context.Tenants.SingleOrDefaultAsync(
            item => item.Id == McopConstants.MockCustomerTenantId,
            cancellationToken);
        if (customer is null)
        {
            customer = new Tenant
            {
                Id = McopConstants.MockCustomerTenantId,
                ExternalTenantId = "fabrikam-customer-lab.example",
                DisplayName = "Fabrikam Customer Lab · Demo",
                PrimaryDomain = "fabrikam.example",
                Environment = "sandbox",
                Mode = "read-only",
                Cloud = "usGovernment",
                Status = "active",
                EncryptionContextId = $"tenant:{McopConstants.MockCustomerTenantId:D}",
                DataResidency = "United States",
                CreatedAt = now,
                ConcurrencyVersion = 1
            };
            context.Tenants.Add(customer);
        }
        else if (customer.DisplayName != "Fabrikam Customer Lab · Demo")
        {
            customer.DisplayName = "Fabrikam Customer Lab · Demo";
        }
        // Keep pre-existing demo rows on the same public contract and safety
        // invariants as newly seeded rows.
        customer.Environment = "sandbox";
        customer.Mode = "read-only";
        customer.Status = "active";

        if (!await context.PlatformSessions.AnyAsync(
                item => item.Id == McopConstants.MockPlatformSessionId,
                cancellationToken))
        {
            context.PlatformSessions.Add(new PlatformSessionRecord
            {
                Id = McopConstants.MockPlatformSessionId,
                ActorId = McopConstants.MockActorId,
                TenantId = McopConstants.MockTenantId,
                AuthenticationMethod = "mock",
                SessionHash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes("mcop:mock-session")))
                    .ToLowerInvariant(),
                CreatedAt = now,
                LastSeenAt = now,
                IdleExpiresAt = now.AddYears(10),
                AbsoluteExpiresAt = now.AddYears(10),
                TenantContextVersion = 1
            });
        }

        AddAccessGrant(
            context,
            McopConstants.MockTenantId,
            "direct",
            ["identity", "licensing", "exchange", "azure", "security", "configuration", "intelligence", "hybrid", "collaboration", "device"],
            ["read", "compare", "plan", "execute"],
            ["tenant"],
            "direct:northwind",
            now,
            now.AddYears(1));
        AddAccessGrant(
            context,
            McopConstants.MockCustomerTenantId,
            "gdap",
            ["identity", "security", "hybrid"],
            ["read", "compare"],
            ["tenant"],
            "gdap:fabrikam-read",
            now,
            now.AddDays(180));

        if (!await context.DelegatedAdminRelationships.AnyAsync(
                item => item.Id == DeterministicGuid.Create("mcop:delegation:fabrikam:gdap"),
                cancellationToken))
        {
            context.DelegatedAdminRelationships.Add(new DelegatedAdminRelationship
            {
                Id = DeterministicGuid.Create("mcop:delegation:fabrikam:gdap"),
                TenantId = customer.Id,
                Model = "gdap",
                ExternalRelationshipId = "mock-gdap-fabrikam-read",
                ManagingTenantReference = "northwind-msp-lab.example",
                Status = "active",
                RoleScopesJson = JsonSerializer.Serialize(
                    new[] { "Directory Readers", "Security Reader" },
                    JsonOptions),
                ResourceScopesJson = JsonSerializer.Serialize(new[] { "tenant" }, JsonOptions),
                CustomerApprovedAt = now.AddDays(-10),
                ExpiresAt = now.AddDays(180),
                LastVerifiedAt = now
            });
        }

        AddWorkerZone(
            context,
            "public-control",
            "Public cloud control plane",
            "cloud",
            "outbound-provider-api",
            now);
        AddWorkerZone(
            context,
            "fabrikam-hybrid",
            "Fabrikam hybrid collector",
            "hybrid",
            "outbound-only-customer-network",
            now);

        AddWorkerAssignment(
            context,
            "mcop-worker-primary",
            primaryTenant.Id,
            "public-control",
            "*",
            ["*"],
            now);
        AddWorkerAssignment(
            context,
            "mcop-worker-fabrikam-hybrid",
            customer.Id,
            "fabrikam-hybrid",
            McopConstants.HybridAdProviderCode,
            ["inventory.read"],
            now);

        AddHybridProfile(
            context,
            primaryTenant.Id,
            "public-control",
            "northwind.local",
            "northwind.local",
            "entra-cloud-sync",
            now);
        AddHybridProfile(
            context,
            customer.Id,
            "fabrikam-hybrid",
            "corp.fabrikam.local",
            "corp.fabrikam.local",
            "entra-connect-sync",
            now);

        AddHybridObject(
            context,
            primaryTenant.Id,
            "hybrid-user-001",
            "hybrid.user",
            "Northwind Hybrid Connector User",
            "hybrid.connector@northwind.example",
            "northwind.local",
            now);
        AddHybridObject(
            context,
            customer.Id,
            "mock-user-001",
            "hybrid.user",
            "Mila Jansen",
            "mila.jansen@fabrikam.example",
            "corp.fabrikam.local",
            now);
        AddHybridObject(
            context,
            customer.Id,
            "mock-computer-001",
            "hybrid.computer",
            "FAB-LT-001",
            "FAB-LT-001.corp.fabrikam.local",
            "corp.fabrikam.local",
            now);

        foreach (var tenantId in new[] { primaryTenant.Id, customer.Id })
        {
            if (!await context.ProviderConnections.AnyAsync(
                    item => item.TenantId == tenantId
                        && item.ProviderCode == McopConstants.HybridAdProviderCode,
                    cancellationToken))
            {
                context.ProviderConnections.Add(MultiTenantConnection(
                    tenantId,
                    McopConstants.HybridAdProviderCode,
                    "worker-zone",
                    "connected",
                    new ProviderObservedState(
                        NormalizeScenario(mockScenario),
                        [],
                        [],
                        [],
                        false),
                    ["Read-only hybrid metadata is beschikbaar via een expliciet toegewezen workerzone."],
                    "hybrid-contract/1.0-mock",
                    now));
            }
        }

        foreach (var providerCode in new[]
                 {
                     McopConstants.MockProviderCode,
                     McopConstants.GraphProviderCode,
                     McopConstants.ExchangeProviderCode,
                     McopConstants.AzureProviderCode
                 })
        {
            if (!await context.ProviderConnections.AnyAsync(
                    item => item.TenantId == customer.Id
                        && item.ProviderCode == providerCode,
                    cancellationToken))
            {
                var connected = providerCode is McopConstants.MockProviderCode
                    or McopConstants.GraphProviderCode;
                context.ProviderConnections.Add(MultiTenantConnection(
                    customer.Id,
                    providerCode,
                    providerCode == McopConstants.MockProviderCode ? "mock" : "delegated",
                    connected ? "connected" : "notConfigured",
                    new ProviderObservedState(
                        NormalizeScenario(mockScenario),
                        connected ? new[] { "User.Read.All", "Directory.Read.All" } : [],
                        connected ? new[] { "Directory Readers", "Security Reader" } : [],
                        connected ? new[] { "Microsoft Entra ID P1" } : [],
                        false),
                    connected
                        ? ["Fictionele GDAP-readrelatie is actief; writes blijven uitgeschakeld."]
                        : ["Deze provider is niet gedelegeerd voor de klanttenant."],
                    "mock-delegated/1.0",
                    now));
            }
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static void AddAccessGrant(
        McopDbContext context,
        Guid tenantId,
        string model,
        IReadOnlyList<string> domains,
        IReadOnlyList<string> actions,
        IReadOnlyList<string> resources,
        string relationship,
        DateTimeOffset now,
        DateTimeOffset expiresAt)
    {
        var id = DeterministicGuid.Create($"mcop:tenant-grant:{McopConstants.MockActorId:D}:{tenantId:D}");
        if (context.TenantAccessGrants.Local.Any(item => item.Id == id)
            || context.TenantAccessGrants.Any(item => item.Id == id))
        {
            return;
        }

        context.TenantAccessGrants.Add(new TenantAccessGrant
        {
            Id = id,
            ActorId = McopConstants.MockActorId,
            TenantId = tenantId,
            Status = "active",
            DelegationModel = model,
            DomainScopesJson = JsonSerializer.Serialize(domains, JsonOptions),
            ActionScopesJson = JsonSerializer.Serialize(actions, JsonOptions),
            ResourceScopesJson = JsonSerializer.Serialize(resources, JsonOptions),
            RelationshipReference = relationship,
            CustomerApprovedAt = now.AddDays(-10),
            ExpiresAt = expiresAt,
            CreatedAt = now,
            UpdatedAt = now
        });
    }

    private static void AddWorkerZone(
        McopDbContext context,
        string code,
        string displayName,
        string type,
        string boundary,
        DateTimeOffset now)
    {
        if (context.WorkerZones.Local.Any(item => item.Code == code)
            || context.WorkerZones.Any(item => item.Code == code))
        {
            return;
        }

        context.WorkerZones.Add(new WorkerZone
        {
            Code = code,
            DisplayName = displayName,
            ZoneType = type,
            Status = "healthy",
            NetworkBoundary = boundary,
            TrustPolicyJson = JsonSerializer.Serialize(
                new
                {
                    inboundDirectoryAccess = false,
                    workerChoosesTenant = false,
                    secretsInJobs = false,
                    verifiedAt = now
                },
                JsonOptions)
        });
    }

    private static void AddWorkerAssignment(
        McopDbContext context,
        string workerId,
        Guid tenantId,
        string zone,
        string provider,
        IReadOnlyList<string> operations,
        DateTimeOffset now)
    {
        var id = DeterministicGuid.Create($"mcop:worker-assignment:{workerId}:{tenantId:D}:{provider}");
        if (context.WorkerTenantAssignments.Local.Any(item => item.Id == id)
            || context.WorkerTenantAssignments.Any(item => item.Id == id))
        {
            return;
        }

        context.WorkerTenantAssignments.Add(new WorkerTenantAssignment
        {
            Id = id,
            WorkerId = workerId,
            TenantId = tenantId,
            ZoneCode = zone,
            ProviderCode = provider,
            OperationsJson = JsonSerializer.Serialize(operations, JsonOptions),
            Active = true,
            CreatedAt = now
        });
    }

    private static void AddHybridProfile(
        McopDbContext context,
        Guid tenantId,
        string zone,
        string forest,
        string domain,
        string connector,
        DateTimeOffset now)
    {
        var id = DeterministicGuid.Create($"mcop:hybrid-profile:{tenantId:D}");
        if (context.HybridDirectoryProfiles.Local.Any(item => item.Id == id)
            || context.HybridDirectoryProfiles.Any(item => item.Id == id))
        {
            return;
        }

        context.HybridDirectoryProfiles.Add(new HybridDirectoryProfile
        {
            Id = id,
            TenantId = tenantId,
            WorkerZoneCode = zone,
            ForestName = forest,
            DomainName = domain,
            ConnectorType = connector,
            Status = "healthy",
            DiagnosticsJson = JsonSerializer.Serialize(
                new[]
                {
                    "Read-only connector metadata; no Domain Admin credential is stored.",
                    "Source-of-authority transfer and directory writes are disabled."
                },
                JsonOptions),
            LastSuccessfulSyncAt = now.AddMinutes(-8),
            UpdatedAt = now
        });
    }

    private static void AddHybridObject(
        McopDbContext context,
        Guid tenantId,
        string externalId,
        string objectType,
        string displayName,
        string canonicalName,
        string forest,
        DateTimeOffset now)
    {
        var id = DeterministicGuid.Create($"mcop:managed:{tenantId:D}:{McopConstants.HybridAdProviderCode}:{objectType}:{externalId}");
        if (context.ManagedObjects.Local.Any(item => item.Id == id)
            || context.ManagedObjects.Any(item => item.Id == id))
        {
            return;
        }

        context.ManagedObjects.Add(new ManagedObject
        {
            Id = id,
            TenantId = tenantId,
            ProviderCode = McopConstants.HybridAdProviderCode,
            ExternalId = externalId,
            ObjectType = objectType,
            DisplayName = displayName,
            CanonicalName = canonicalName,
            Status = "active",
            SourceOfAuthority = "hybridOnPremises",
            Risk = "low",
            Health = "healthy",
            AccountEnabled = true,
            IsPrivileged = false,
            PropertiesJson = JsonSerializer.Serialize(
                new
                {
                    forest,
                    sourceAnchor = $"mock-anchor:{externalId}",
                    syncEnabled = true,
                    writebackEnabled = false
                },
                JsonOptions),
            ProviderVersion = 1,
            InventoryVersion = 1,
            CollectionMethod = "mock-hybrid-worker",
            CoverageJson = JsonSerializer.Serialize(
                new { directory = "complete", privilegedAttributes = "notCollected" },
                JsonOptions),
            CollectedAt = now.AddMinutes(-8),
            FreshUntil = now.AddMinutes(22)
        });
    }

    private static ProviderConnection MultiTenantConnection(
        Guid tenantId,
        string code,
        string authMode,
        string status,
        ProviderObservedState state,
        IReadOnlyList<string> diagnostics,
        string version,
        DateTimeOffset now) =>
        new()
        {
            Id = DeterministicGuid.Create($"mcop:provider-connection:{tenantId:D}:{code}"),
            TenantId = tenantId,
            ProviderCode = code,
            AuthMode = authMode,
            Status = status,
            ConfigurationJson = JsonSerializer.Serialize(state, JsonOptions),
            HealthJson = JsonSerializer.Serialize(new { diagnostics }, JsonOptions),
            ModuleOrApiVersionsJson = JsonSerializer.Serialize(new { provider = version }, JsonOptions),
            LastHealthAt = now,
            LastSuccessAt = status == "connected" ? now : null,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };

    private static async Task BackfillM3ProviderUsersAsync(
        McopDbContext context,
        CancellationToken cancellationToken)
    {
        var users = await context.MockProviderUsers
            .Where(item => item.TenantId == McopConstants.MockTenantId)
            .ToListAsync(cancellationToken);
        var objectIds = users.Select(item => item.ObjectId).ToArray();
        var managed = await context.ManagedObjects
            .Where(item => item.TenantId == McopConstants.MockTenantId && objectIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        foreach (var user in users)
        {
            if (!managed.TryGetValue(user.ObjectId, out var item))
            {
                continue;
            }

            using var properties = JsonDocument.Parse(item.PropertiesJson);
            var root = properties.RootElement;
            var userType = ReadString(root, "userType");
            user.SourceOfAuthority = string.Equals(userType, "guest", StringComparison.OrdinalIgnoreCase)
                ? "external"
                : item.SourceOfAuthority == "hybrid"
                    ? "hybridOnPremises"
                    : item.SourceOfAuthority;
            user.UsageLocation = ReadString(root, "usageLocation");
            user.Department = ReadString(root, "department");
            user.JobTitle = ReadString(root, "jobTitle");
            user.OfficeLocation = ReadString(root, "officeLocation") ?? "Brussels";
            user.ManagerObjectId = ReadString(root, "manager") is null
                ? null
                : DeterministicGuid.Create("mcop:user:mock-user-010");
            item.SourceOfAuthority = user.SourceOfAuthority;
            item.CollectionMethod = string.IsNullOrWhiteSpace(item.CollectionMethod) ? "inventory" : item.CollectionMethod;
            item.CoverageJson = string.IsNullOrWhiteSpace(item.CoverageJson)
                ? JsonSerializer.Serialize(new
                {
                    manager = user.ManagerObjectId is null ? "unknown" : "complete",
                    directMembership = "complete",
                    transitiveMembership = "complete"
                }, JsonOptions)
                : item.CoverageJson;
        }

        var protectedObjects = await context.ProtectedObjects
            .Where(item => item.TenantId == McopConstants.MockTenantId)
            .ToListAsync(cancellationToken);
        foreach (var item in protectedObjects)
        {
            item.BlockedActionsJson = JsonSerializer.Serialize(new[]
            {
                McopConstants.DisableUserActionCode,
                McopConstants.EnableUserActionCode,
                McopConstants.RevokeSessionsActionCode,
                McopConstants.SetUsageLocationActionCode,
                McopConstants.UpdateUserProfileActionCode,
                McopConstants.AddGroupMemberActionCode,
                McopConstants.RemoveGroupMemberActionCode,
                McopConstants.AssignLicenseActionCode,
                McopConstants.RemoveLicenseActionCode
            }, JsonOptions);
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static string? ReadString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static void SeedGroupsAndRelationships(
        McopDbContext context,
        Guid tenantId,
        DateTimeOffset now,
        int userCount = 120)
    {
        var groupDefinitions = new[]
        {
            new { Name = "Cloud Operations", Kind = "security", Membership = "assigned", Source = "cloud", Mail = false, Security = true, ReadOnly = false },
            new { Name = "Modern Workplace", Kind = "microsoft365", Membership = "assigned", Source = "cloud", Mail = true, Security = false, ReadOnly = false },
            new { Name = "Dynamic Belgium Users", Kind = "security", Membership = "dynamic", Source = "cloud", Mail = false, Security = true, ReadOnly = true },
            new { Name = "Legacy Distribution", Kind = "distribution", Membership = "assigned", Source = "cloud", Mail = true, Security = false, ReadOnly = true },
            new { Name = "Synchronized Finance", Kind = "security", Membership = "assigned", Source = "hybridOnPremises", Mail = false, Security = true, ReadOnly = true },
            new { Name = "Nested Access Portfolio", Kind = "security", Membership = "assigned", Source = "cloud", Mail = false, Security = true, ReadOnly = false }
        };

        var groupIds = new List<Guid>();
        for (var index = 0; index < groupDefinitions.Length; index++)
        {
            var definition = groupDefinitions[index];
            var externalId = $"mock-group-{index + 1:000}";
            var objectId = DeterministicGuid.Create($"mcop:group:{externalId}");
            groupIds.Add(objectId);
            var coverage = new Dictionary<string, string?>
            {
                ["owners"] = index == 1 ? "partial" : "complete",
                ["directMembership"] = "complete",
                ["transitiveMembership"] = "complete",
                ["reason"] = index == 1 ? "servicePrincipalOwnerNotReturnedByV1" : null
            };
            context.ManagedObjects.Add(new ManagedObject
            {
                Id = objectId,
                TenantId = tenantId,
                ProviderCode = McopConstants.GraphProviderCode,
                ExternalId = externalId,
                ObjectType = "identity.group",
                DisplayName = definition.Name,
                CanonicalName = $"{definition.Name.ToLowerInvariant().Replace(' ', '-')}@northwind.example",
                Status = "active",
                SourceOfAuthority = definition.Source,
                Risk = index is 0 or 5 ? "medium" : "low",
                Health = definition.ReadOnly ? "attention" : "healthy",
                AccountEnabled = true,
                IsPrivileged = index == 0,
                PropertiesJson = JsonSerializer.Serialize(new
                {
                    groupKind = definition.Kind,
                    membershipType = definition.Membership,
                    definition.Mail,
                    definition.Security,
                    readOnly = definition.ReadOnly,
                    description = $"Fictieve {definition.Name} groep voor M3 mocktests."
                }, JsonOptions),
                ProviderVersion = 1,
                InventoryVersion = 1,
                CollectionMethod = "mock-seed",
                CoverageJson = JsonSerializer.Serialize(coverage, JsonOptions),
                CollectedAt = now.AddMinutes(-5),
                FreshUntil = now.AddMinutes(25)
            });
            context.MockProviderGroups.Add(new MockProviderGroup
            {
                ObjectId = objectId,
                TenantId = tenantId,
                ExternalId = externalId,
                GroupKind = definition.Kind,
                MembershipType = definition.Membership,
                SourceOfAuthority = definition.Source,
                MailEnabled = definition.Mail,
                SecurityEnabled = definition.Security,
                ReadOnly = definition.ReadOnly,
                Version = 1,
                LastChangedAt = now.AddMinutes(-5)
            });
        }

        for (var groupIndex = 0; groupIndex < groupIds.Count; groupIndex++)
        {
            var groupId = groupIds[groupIndex];
            var ownerId = DeterministicGuid.Create("mcop:user:mock-user-010");
            AddRelationship(context, tenantId, groupId, ownerId, "OWNED_BY", "direct", groupIndex == 1 ? "partial" : "complete", groupIndex == 1 ? "servicePrincipalOwnerNotReturnedByV1" : null, now);

            for (var memberOffset = 0; memberOffset < 3; memberOffset++)
            {
                var userNumber = 10 + (groupIndex * 3) + memberOffset;
                var memberId = DeterministicGuid.Create($"mcop:user:mock-user-{userNumber:000}");
                AddMockMembership(context, tenantId, groupId, memberId, true, now);
                AddRelationship(context, tenantId, groupId, memberId, "HAS_MEMBER", "direct", "complete", null, now);
                AddRelationship(context, tenantId, memberId, groupId, "MEMBER_OF", "direct", "complete", null, now);
            }
        }

        AddMockMembership(context, tenantId, groupIds[5], groupIds[0], true, now);
        AddRelationship(context, tenantId, groupIds[5], groupIds[0], "HAS_MEMBER", "direct", "complete", null, now);
        AddRelationship(context, tenantId, groupIds[0], groupIds[5], "MEMBER_OF", "direct", "complete", null, now);
        for (var memberOffset = 0; memberOffset < 3; memberOffset++)
        {
            var memberId = DeterministicGuid.Create($"mcop:user:mock-user-{10 + memberOffset:000}");
            AddRelationship(context, tenantId, groupIds[5], memberId, "HAS_MEMBER", "transitive", "complete", null, now);
            AddRelationship(context, tenantId, memberId, groupIds[5], "MEMBER_OF", "transitive", "complete", null, now);
        }

        SeedManagerRelationships(context, tenantId, now, 0, userCount);
    }

    private static void SeedManagerRelationships(
        McopDbContext context,
        Guid tenantId,
        DateTimeOffset now,
        int startIndex,
        int userCount)
    {
        for (var index = startIndex; index < userCount; index++)
        {
            if (index % 9 == 0)
            {
                continue;
            }

            var externalId = index switch
            {
                1 => "mock-breakglass-01",
                2 => McopConstants.MockActorDirectoryExternalId,
                _ => $"mock-user-{index + 1:000}"
            };
            var userId = DeterministicGuid.Create($"mcop:user:{externalId}");
            var managerId = DeterministicGuid.Create("mcop:user:mock-user-010");
            AddRelationship(context, tenantId, userId, managerId, "MANAGED_BY", "direct", "complete", null, now);
        }
    }

    private static void AddMockMembership(
        McopDbContext context,
        Guid tenantId,
        Guid groupId,
        Guid memberId,
        bool direct,
        DateTimeOffset now) =>
        context.MockProviderMemberships.Add(new MockProviderMembership
        {
            Id = DeterministicGuid.Create($"mcop:mock-membership:{tenantId:D}:{groupId:D}:{memberId:D}:{direct}"),
            TenantId = tenantId,
            GroupObjectId = groupId,
            MemberObjectId = memberId,
            Direct = direct,
            Version = 1,
            LastChangedAt = now
        });

    private static void AddRelationship(
        McopDbContext context,
        Guid tenantId,
        Guid sourceId,
        Guid targetId,
        string relationshipType,
        string projectionType,
        string coverage,
        string? coverageReason,
        DateTimeOffset now) =>
        context.ManagedRelationships.Add(new ManagedRelationship
        {
            Id = DeterministicGuid.Create($"mcop:relationship:{tenantId:D}:{sourceId:D}:{targetId:D}:{relationshipType}:{projectionType}"),
            TenantId = tenantId,
            ProviderCode = McopConstants.GraphProviderCode,
            SourceObjectId = sourceId,
            TargetObjectId = targetId,
            RelationshipType = relationshipType,
            ProjectionType = projectionType,
            Coverage = coverage,
            CoverageReason = coverageReason,
            PropertiesJson = "{}",
            CollectedAt = now.AddMinutes(-5),
            FreshUntil = now.AddMinutes(25)
        });

    private static async Task EnsureLicensingFoundationAsync(
        McopDbContext context,
        int scale,
        CancellationToken cancellationToken)
    {
        if (await context.MockProviderLicenseSkus.AnyAsync(
                item => item.TenantId == McopConstants.MockTenantId,
                cancellationToken))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var definitions = new[]
        {
            new { Part = "MCOP_M365_E3", Enabled = 90 * scale, Plans = new[] { "EXCHANGE_S_ENTERPRISE", "SHAREPOINTENTERPRISE", "TEAMS1" } },
            new { Part = "MCOP_M365_E5", Enabled = 20 * scale, Plans = new[] { "EXCHANGE_S_ENTERPRISE", "MCOEV", "AAD_PREMIUM_P2" } },
            new { Part = "MCOP_EXCHANGE_P1", Enabled = 35 * scale, Plans = new[] { "EXCHANGE_S_STANDARD" } },
            new { Part = "MCOP_EXCHANGE_P2", Enabled = 15 * scale, Plans = new[] { "EXCHANGE_S_ENTERPRISE" } },
            new { Part = "MCOP_TEAMS", Enabled = 40 * scale, Plans = new[] { "TEAMS1" } },
            new { Part = "MCOP_POWERBI_PRO", Enabled = 25 * scale, Plans = new[] { "BI_AZURE_P2" } },
            new { Part = "MCOP_ENTRA_P1", Enabled = 50 * scale, Plans = new[] { "AAD_PREMIUM" } },
            new { Part = "MCOP_INTUNE", Enabled = 45 * scale, Plans = new[] { "INTUNE_A" } }
        };

        foreach (var definition in definitions)
        {
            var skuId = DeterministicGuid.Create($"mcop:mock-license-sku:{definition.Part}").ToString("D");
            var plans = definition.Plans.Select(plan => new
            {
                servicePlanId = DeterministicGuid.Create($"mcop:mock-service-plan:{plan}").ToString("D"),
                servicePlanName = plan,
                provisioningStatus = "Success",
                appliesTo = "User"
            }).ToArray();
            context.MockProviderLicenseSkus.Add(new MockProviderLicenseSku
            {
                Id = DeterministicGuid.Create($"mcop:mock-license-sku-row:{definition.Part}"),
                TenantId = McopConstants.MockTenantId,
                ExternalSkuId = skuId,
                SkuPartNumber = definition.Part,
                CapabilityStatus = "Enabled",
                AppliesTo = "User",
                EnabledUnits = definition.Enabled,
                WarningUnits = 0,
                SuspendedUnits = 0,
                LockedOutUnits = 0,
                ServicePlansJson = JsonSerializer.Serialize(plans, JsonOptions),
                Version = 1,
                LastChangedAt = now.AddMinutes(-5)
            });
        }

        var primarySkuId = DeterministicGuid.Create("mcop:mock-license-sku:MCOP_M365_E3").ToString("D");
        var groupId = DeterministicGuid.Create("mcop:group:mock-group-002");
        var primaryPlans = new[] { "EXCHANGE_S_ENTERPRISE", "SHAREPOINTENTERPRISE", "TEAMS1" };
        for (var index = 0; index < 72 * scale; index++)
        {
            var externalId = index switch
            {
                1 => "mock-breakglass-01",
                2 => McopConstants.MockActorDirectoryExternalId,
                _ => $"mock-user-{index + 1:000}"
            };
            var userId = DeterministicGuid.Create($"mcop:user:{externalId}");
            var isGroupAssignment = index is >= 9 and <= 11;
            var state = index == 14 ? "Error" : index == 15 ? "ActiveWithError" : "Active";
            var error = index == 14 ? "ProhibitedInUsageLocation" : index == 15 ? "Dependency" : null;
            var statuses = primaryPlans.Select(plan => new
            {
                servicePlanId = DeterministicGuid.Create($"mcop:mock-service-plan:{plan}").ToString("D"),
                servicePlanName = plan,
                provisioningStatus = index == 16 ? "PendingProvisioning" : error is null ? "Success" : "Failure",
                appliesTo = "User"
            }).ToArray();
            context.MockProviderLicenseAssignments.Add(new MockProviderLicenseAssignment
            {
                Id = DeterministicGuid.Create(
                    $"mcop:mock-license-assignment:{userId:D}:{primarySkuId}:{isGroupAssignment}"),
                TenantId = McopConstants.MockTenantId,
                UserObjectId = userId,
                ExternalSkuId = primarySkuId,
                IsDirect = !isGroupAssignment,
                AssignedByGroupObjectId = isGroupAssignment ? groupId : null,
                DisabledPlanIdsJson = index % 10 == 0
                    ? JsonSerializer.Serialize(new[]
                    {
                        DeterministicGuid.Create("mcop:mock-service-plan:TEAMS1").ToString("D")
                    }, JsonOptions)
                    : "[]",
                AssignmentState = state,
                AssignmentError = error,
                ServicePlanStatusesJson = JsonSerializer.Serialize(statuses, JsonOptions),
                Version = 1,
                LastChangedAt = now.AddMinutes(-5)
            });
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static async Task EnsureExchangeFoundationAsync(
        McopDbContext context,
        int scale,
        CancellationToken cancellationToken)
    {
        if (await context.MockProviderMailboxes.AnyAsync(
                item => item.TenantId == McopConstants.MockTenantId,
                cancellationToken))
        {
            await EnsureMailboxOwnershipRelationshipsAsync(context, 75 * scale, cancellationToken);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 75 * scale; index++)
        {
            var number = index + 1;
            var externalId = $"mock-mailbox-{number:000}";
            var mailboxId = DeterministicGuid.Create($"mcop:mailbox:{externalId}");
            var trusteeExternalId = index % 2 == 0
                ? $"mock-user-{10 + (index % 30):000}"
                : $"mock-group-{1 + (index % 6):000}";
            var trusteeType = index % 2 == 0 ? "identity.user" : "identity.group";
            var trusteeId = DeterministicGuid.Create(
                trusteeType == "identity.user"
                    ? $"mcop:user:{trusteeExternalId}"
                    : $"mcop:group:{trusteeExternalId}");
            var mailboxType = index % 8 == 0 ? "SharedMailbox" : "UserMailbox";
            var primary = $"mailbox.{number:000}@northwind.example";
            var aliases = new[]
            {
                primary,
                $"mbx{number:000}@northwind.example",
                index % 9 == 0 ? $"mailbox.{number:000}@northwind-lab.example" : null
            }.Where(item => item is not null).Cast<string>().ToArray();
            var externalForwarding = index % 11 == 0;
            var state = new
            {
                mailboxType,
                primarySmtpAddress = primary,
                aliases,
                acceptedDomains = new[] { "northwind.example", "northwind-lab.example" },
                prohibitSendQuotaBytes = 53_687_091_200L,
                totalItemSizeBytes = 2_000_000_000L + (index * 175_000_000L),
                archiveStatus = index % 5 == 0 ? "Active" : "None",
                archiveTotalItemSizeBytes = index % 5 == 0 ? 750_000_000L + (index * 10_000_000L) : 0L,
                litigationHoldEnabled = index % 23 == 0,
                inPlaceHoldsCount = index % 29 == 0 ? 1 : 0,
                retentionHoldEnabled = index % 31 == 0,
                forwardingAddress = externalForwarding ? null : index % 13 == 0 ? "mock-user-020" : null,
                forwardingSmtpAddress = externalForwarding ? $"external{number:000}@outside.example" : null,
                deliverToMailboxAndForward = externalForwarding,
                externalForwarding,
                automaticReplyState = index % 7 == 0 ? "Scheduled" : index % 4 == 0 ? "Enabled" : "Disabled",
                automaticReplyAudience = index % 7 == 0 ? "All" : "InternalOnly",
                hasInternalReplyMessage = index % 4 == 0,
                hasExternalReplyMessage = index % 7 == 0,
                contentRetrieved = false
            };
            var delegations = new[]
            {
                new
                {
                    permissionType = index % 3 == 0 ? "FullAccess" : index % 3 == 1 ? "SendAs" : "SendOnBehalf",
                    trusteeExternalId,
                    trusteeObjectType = trusteeType,
                    projectionType = index % 10 == 0 ? "group" : "direct",
                    autoMapping = index % 3 == 0
                }
            };
            context.MockProviderMailboxes.Add(new MockProviderMailbox
            {
                ObjectId = mailboxId,
                TenantId = McopConstants.MockTenantId,
                ExternalId = externalId,
                StateJson = JsonSerializer.Serialize(state, JsonOptions),
                DelegationsJson = JsonSerializer.Serialize(delegations, JsonOptions),
                Version = 1,
                LastChangedAt = now.AddMinutes(-5)
            });
            context.ManagedObjects.Add(new ManagedObject
            {
                Id = mailboxId,
                TenantId = McopConstants.MockTenantId,
                ProviderCode = McopConstants.ExchangeProviderCode,
                ExternalId = externalId,
                ObjectType = "exchange.mailbox",
                DisplayName = $"Northwind Mailbox {number:000}",
                CanonicalName = primary,
                Status = "active",
                SourceOfAuthority = "exchangeOnline",
                Risk = externalForwarding ? "medium" : "low",
                Health = externalForwarding ? "attention" : "healthy",
                AccountEnabled = true,
                IsPrivileged = false,
                PropertiesJson = JsonSerializer.Serialize(state, JsonOptions),
                ProviderVersion = 1,
                InventoryVersion = 1,
                CollectionMethod = "mock-seed",
                CoverageJson = JsonSerializer.Serialize(new
                {
                    mailbox = "complete",
                    statistics = "complete",
                    archive = "complete",
                    forwarding = "complete",
                    automaticReply = "complete",
                    delegations = "complete"
                }, JsonOptions),
                CollectedAt = now.AddMinutes(-5),
                FreshUntil = now.AddMinutes(25)
            });
            context.ManagedRelationships.Add(new ManagedRelationship
            {
                Id = DeterministicGuid.Create(
                    $"mcop:exchange-delegation:{mailboxId:D}:{trusteeId:D}:{delegations[0].permissionType}:{delegations[0].projectionType}"),
                TenantId = McopConstants.MockTenantId,
                ProviderCode = McopConstants.ExchangeProviderCode,
                SourceObjectId = mailboxId,
                TargetObjectId = trusteeId,
                RelationshipType = $"MAILBOX_{delegations[0].permissionType.ToUpperInvariant()}",
                ProjectionType = delegations[0].projectionType,
                Coverage = "complete",
                PropertiesJson = JsonSerializer.Serialize(new { delegations[0].autoMapping }, JsonOptions),
                CollectedAt = now.AddMinutes(-5),
                FreshUntil = now.AddMinutes(25)
            });
        }

        await context.SaveChangesAsync(cancellationToken);
        await EnsureMailboxOwnershipRelationshipsAsync(context, 75 * scale, cancellationToken);
    }

    private static async Task EnsureMailboxOwnershipRelationshipsAsync(
        McopDbContext context,
        int mailboxCount,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < mailboxCount; index++)
        {
            var userExternalId = $"mock-user-{index + 1:000}";
            var userId = DeterministicGuid.Create($"mcop:user:{userExternalId}");
            var mailboxId = DeterministicGuid.Create($"mcop:mailbox:mock-mailbox-{index + 1:000}");
            if (!await context.ManagedObjects.AnyAsync(
                    item => item.TenantId == McopConstants.MockTenantId
                        && item.Id == userId
                        && item.ObjectType == "identity.user",
                    cancellationToken)
                || !await context.ManagedObjects.AnyAsync(
                    item => item.TenantId == McopConstants.MockTenantId
                        && item.Id == mailboxId
                        && item.ObjectType == "exchange.mailbox",
                    cancellationToken))
            {
                continue;
            }

            if (!await context.ManagedRelationships.AnyAsync(
                    item => item.TenantId == McopConstants.MockTenantId
                        && item.SourceObjectId == userId
                        && item.TargetObjectId == mailboxId
                        && item.RelationshipType == "HAS_MAILBOX",
                    cancellationToken))
            {
                context.ManagedRelationships.Add(new ManagedRelationship
                {
                    Id = DeterministicGuid.Create(
                        $"mcop:mailbox-owner:{McopConstants.MockTenantId:D}:{userId:D}:{mailboxId:D}:HAS_MAILBOX"),
                    TenantId = McopConstants.MockTenantId,
                    ProviderCode = McopConstants.ExchangeProviderCode,
                    SourceObjectId = userId,
                    TargetObjectId = mailboxId,
                    RelationshipType = "HAS_MAILBOX",
                    ProjectionType = "direct",
                    Coverage = "complete",
                    PropertiesJson = "{}",
                    CollectedAt = now,
                    FreshUntil = now.AddMinutes(30)
                });
            }

            if (!await context.ManagedRelationships.AnyAsync(
                    item => item.TenantId == McopConstants.MockTenantId
                        && item.SourceObjectId == mailboxId
                        && item.TargetObjectId == userId
                        && item.RelationshipType == "MAILBOX_OF",
                    cancellationToken))
            {
                context.ManagedRelationships.Add(new ManagedRelationship
                {
                    Id = DeterministicGuid.Create(
                        $"mcop:mailbox-owner:{McopConstants.MockTenantId:D}:{mailboxId:D}:{userId:D}:MAILBOX_OF"),
                    TenantId = McopConstants.MockTenantId,
                    ProviderCode = McopConstants.ExchangeProviderCode,
                    SourceObjectId = mailboxId,
                    TargetObjectId = userId,
                    RelationshipType = "MAILBOX_OF",
                    ProjectionType = "direct",
                    Coverage = "complete",
                    PropertiesJson = "{}",
                    CollectedAt = now,
                    FreshUntil = now.AddMinutes(30)
                });
            }
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static async Task EnsureAzureFoundationAsync(
        McopDbContext context,
        int scale,
        CancellationToken cancellationToken)
    {
        if (await context.MockProviderAzureResources.AnyAsync(
                item => item.TenantId == McopConstants.MockTenantId,
                cancellationToken))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var subscriptions = new[]
        {
            new
            {
                Id = "11111111-1111-4111-8111-111111111111",
                Name = "Northwind Production",
                Environment = "production"
            },
            new
            {
                Id = "22222222-2222-4222-8222-222222222222",
                Name = "Northwind Sandbox",
                Environment = "nonProduction"
            }
        };
        foreach (var subscription in subscriptions)
        {
            var externalId = $"/subscriptions/{subscription.Id}";
            AddMockAzureResource(
                context,
                externalId,
                new MockAzureResourceState
                {
                    ObjectType = "azure.subscription",
                    DisplayName = subscription.Name,
                    SubscriptionId = subscription.Id,
                    SubscriptionDisplayName = subscription.Name,
                    SubscriptionResourceId = externalId,
                    ResourceGroup = string.Empty,
                    ResourceGroupResourceId = string.Empty,
                    ResourceType = "microsoft.resources/subscriptions",
                    Location = "global",
                    Tags = new Dictionary<string, string>
                    {
                        ["environment"] = subscription.Environment,
                        ["owner"] = "cloud-operations@northwind.example"
                    },
                    ProvisioningState = "Enabled",
                    PowerState = "notApplicable",
                    Environment = subscription.Environment,
                    Criticality = subscription.Environment == "production" ? "critical" : "normal",
                    DependencyResourceIds = []
                },
                now);
        }

        var resourceGroups = new List<(string ExternalId, string Name, int SubscriptionIndex, string Environment)>();
        for (var index = 0; index < 8; index++)
        {
            var subscriptionIndex = index < 4 ? 0 : 1;
            var subscription = subscriptions[subscriptionIndex];
            var environment = subscription.Environment;
            var name = environment == "production"
                ? $"rg-prod-{index + 1:00}"
                : $"rg-lab-{index - 3:00}";
            var externalId = $"/subscriptions/{subscription.Id}/resourceGroups/{name}";
            resourceGroups.Add((externalId, name, subscriptionIndex, environment));
            AddMockAzureResource(
                context,
                externalId,
                new MockAzureResourceState
                {
                    ObjectType = "azure.resourceGroup",
                    DisplayName = name,
                    SubscriptionId = subscription.Id,
                    SubscriptionDisplayName = subscription.Name,
                    SubscriptionResourceId = $"/subscriptions/{subscription.Id}",
                    ResourceGroup = name,
                    ResourceGroupResourceId = externalId,
                    ResourceType = "microsoft.resources/subscriptions/resourcegroups",
                    Location = index % 2 == 0 ? "westeurope" : "northeurope",
                    Tags = new Dictionary<string, string>
                    {
                        ["environment"] = environment,
                        ["owner"] = index == 6 ? string.Empty : "cloud-operations@northwind.example",
                        ["costCenter"] = $"CC-{100 + index}"
                    },
                    ProvisioningState = "Succeeded",
                    PowerState = "notApplicable",
                    Environment = environment,
                    Criticality = environment == "production" ? "high" : "normal",
                    DependencyResourceIds = []
                },
                now);
        }

        var genericExternalIds = new List<string>();
        var resourceTypes = new[]
        {
            "microsoft.storage/storageaccounts",
            "microsoft.network/networkinterfaces",
            "microsoft.network/publicipaddresses",
            "microsoft.compute/disks",
            "microsoft.network/networksecuritygroups",
            "microsoft.keyvault/vaults",
            "microsoft.web/sites",
            "microsoft.insights/components"
        };
        for (var index = 0; index < 68 * scale; index++)
        {
            var group = resourceGroups[index % resourceGroups.Count];
            var subscription = subscriptions[group.SubscriptionIndex];
            var type = resourceTypes[index % resourceTypes.Length];
            var name = $"nw-{type.Split('/')[1].Replace("accounts", string.Empty, StringComparison.Ordinal)}-{index + 1:000}";
            var externalId = $"{group.ExternalId}/providers/{type}/{name}";
            genericExternalIds.Add(externalId);
            AddMockAzureResource(
                context,
                externalId,
                new MockAzureResourceState
                {
                    ObjectType = "azure.resource",
                    DisplayName = name,
                    SubscriptionId = subscription.Id,
                    SubscriptionDisplayName = subscription.Name,
                    SubscriptionResourceId = $"/subscriptions/{subscription.Id}",
                    ResourceGroup = group.Name,
                    ResourceGroupResourceId = group.ExternalId,
                    ResourceType = type,
                    Location = index % 2 == 0 ? "westeurope" : "northeurope",
                    Tags = new Dictionary<string, string>
                    {
                        ["environment"] = group.Environment,
                        ["owner"] = index % 17 == 0 ? string.Empty : "cloud-operations@northwind.example",
                        ["costCenter"] = $"CC-{200 + (index % 8)}"
                    },
                    ProvisioningState = index == 41 ? "Failed" : "Succeeded",
                    PowerState = "notApplicable",
                    Environment = group.Environment,
                    Criticality = group.Environment == "production" ? "high" : "normal",
                    Sku = index % 3 == 0 ? "Standard" : null,
                    Kind = type == "microsoft.storage/storageaccounts" ? "StorageV2" : null,
                    DependencyResourceIds = []
                },
                now);
        }

        for (var index = 0; index < 12 * scale; index++)
        {
            var group = resourceGroups[index % resourceGroups.Count];
            var subscription = subscriptions[group.SubscriptionIndex];
            var name = group.Environment == "production"
                ? $"vm-prod-{index + 1:00}"
                : $"vm-lab-{index + 1:00}";
            var externalId =
                $"{group.ExternalId}/providers/microsoft.compute/virtualmachines/{name}";
            var state = new MockAzureResourceState
            {
                ObjectType = "azure.virtualMachine",
                DisplayName = name,
                SubscriptionId = subscription.Id,
                SubscriptionDisplayName = subscription.Name,
                SubscriptionResourceId = $"/subscriptions/{subscription.Id}",
                ResourceGroup = group.Name,
                ResourceGroupResourceId = group.ExternalId,
                ResourceType = "microsoft.compute/virtualmachines",
                Location = index % 2 == 0 ? "westeurope" : "northeurope",
                Tags = new Dictionary<string, string>
                {
                    ["environment"] = group.Environment,
                    ["owner"] = "cloud-operations@northwind.example",
                    ["criticality"] = group.Environment == "production" ? "critical" : "normal"
                },
                ProvisioningState = "Succeeded",
                PowerState = index % 4 == 1 ? "deallocated" : "running",
                Environment = group.Environment,
                Criticality = group.Environment == "production" ? "critical" : "normal",
                Sku = index % 2 == 0 ? "Standard_D2s_v5" : "Standard_B2s",
                Kind = "virtualMachine",
                DependencyResourceIds =
                [
                    genericExternalIds[index],
                    genericExternalIds[16 + index]
                ]
            };
            AddMockAzureResource(context, externalId, state, now);
            if (index == 3)
            {
                context.ProtectedObjects.Add(new ProtectedObject
                {
                    Id = DeterministicGuid.Create($"mcop:protection:azure:{externalId}"),
                    TenantId = McopConstants.MockTenantId,
                    ObjectId = DeterministicGuid.Create($"mcop:azure-resource:{externalId}"),
                    ProtectionLevel = "BlockWrite",
                    Reason = "Fictieve productie-VM is beschermd voor negatieve M6-tests.",
                    BlockedActionsJson = JsonSerializer.Serialize(new[]
                    {
                        McopConstants.StartAzureVmActionCode,
                        McopConstants.DeallocateAzureVmActionCode,
                        McopConstants.RestartAzureVmActionCode
                    }, JsonOptions),
                    Immutable = false
                });
            }
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static void AddMockAzureResource(
        McopDbContext context,
        string externalId,
        MockAzureResourceState state,
        DateTimeOffset now)
    {
        var id = DeterministicGuid.Create($"mcop:azure-resource:{externalId}");
        context.MockProviderAzureResources.Add(new MockProviderAzureResource
        {
            ObjectId = id,
            TenantId = McopConstants.MockTenantId,
            ExternalId = externalId,
            ObjectType = state.ObjectType,
            StateJson = JsonSerializer.Serialize(state, JsonOptions),
            Version = 1,
            LastChangedAt = now.AddMinutes(-5)
        });
        context.ManagedObjects.Add(new ManagedObject
        {
            Id = id,
            TenantId = McopConstants.MockTenantId,
            ProviderCode = McopConstants.AzureProviderCode,
            ExternalId = externalId,
            ObjectType = state.ObjectType,
            DisplayName = state.DisplayName,
            CanonicalName = externalId,
            Status = state.ObjectType == "azure.virtualMachine" ? state.PowerState : state.ProvisioningState,
            SourceOfAuthority = "azureResourceManager",
            Risk = state.Environment == "production" ? "high" : "low",
            Health = state.ProvisioningState == "Succeeded" || state.ProvisioningState == "Enabled"
                ? "healthy"
                : "attention",
            AccountEnabled = true,
            IsPrivileged = state.Environment == "production",
            PropertiesJson = JsonSerializer.Serialize(new
            {
                state.SubscriptionId,
                state.SubscriptionDisplayName,
                state.ResourceGroup,
                state.ResourceType,
                state.Location,
                state.Tags,
                state.ProvisioningState,
                state.PowerState,
                state.Environment,
                state.Criticality,
                state.Sku,
                state.Kind,
                dependencyResourceIds = state.DependencyResourceIds,
                resourceGraphLagVisible = true
            }, JsonOptions),
            ProviderVersion = 1,
            InventoryVersion = 1,
            CollectionMethod = "mock-seed",
            CoverageJson = JsonSerializer.Serialize(new
            {
                resourceGraph = "complete",
                tags = "complete",
                dependencies = "complete",
                vmPowerState = state.ObjectType == "azure.virtualMachine" ? "cached" : "notApplicable"
            }, JsonOptions),
            CollectedAt = now.AddMinutes(-5),
            FreshUntil = now.AddMinutes(25)
        });
    }

    private static async Task EnsureProviderFoundationAsync(
        McopDbContext context,
        string mockScenario,
        int scale,
        CancellationToken cancellationToken)
    {
        var existingConnections = await context.ProviderConnections
            .Where(item => item.TenantId == McopConstants.MockTenantId)
            .ToListAsync(cancellationToken);
        if (existingConnections.Count > 0)
        {
            var existingScenario = NormalizeScenario(mockScenario);
            var repairNow = DateTimeOffset.UtcNow;
            var graph = existingConnections.Single(item =>
                item.ProviderCode == McopConstants.GraphProviderCode);
            var existingGraphState = CapabilityRefreshService.ParseObservedState(graph.ConfigurationJson);
            var repairGraphStatus = ProviderStatus(existingScenario, null);
            graph.AuthMode = "mock";
            graph.Status = repairGraphStatus;
            if (existingScenario != "missing-permission")
            {
                graph.ConfigurationJson = JsonSerializer.Serialize(
                    existingGraphState with
                    {
                        GrantedPermissions = existingGraphState.GrantedPermissions
                            .Concat(IdentityGovernancePermissions)
                            .Concat(CollaborationPermissions)
                            .Concat(SecurityOperationsPermissions)
                            .Distinct(StringComparer.Ordinal)
                            .ToArray(),
                        DirectoryRoles = existingGraphState.DirectoryRoles
                            .Concat(SecurityOperationsRoles)
                            .Distinct(StringComparer.Ordinal)
                            .ToArray(),
                        Licenses = existingGraphState.Licenses
                            .Concat(
                            [
                                "Microsoft Entra ID P1",
                                "Microsoft Entra ID P2",
                                "Microsoft Entra ID Governance",
                                "Microsoft Defender XDR",
                                "Microsoft Purview eDiscovery",
                                "Microsoft Purview Records Management"
                            ])
                            .Distinct(StringComparer.Ordinal)
                            .ToArray(),
                        LiveWritesEnabled = repairGraphStatus == "connected"
                    },
                    JsonOptions);
            }
            graph.HealthJson = JsonSerializer.Serialize(new
            {
                diagnostics = new[] { "Microsoft Graph wordt tenantgebonden door de demo-adapter gesimuleerd." }
            }, JsonOptions);
            graph.ModuleOrApiVersionsJson = JsonSerializer.Serialize(new { provider = "v1.0-mock" }, JsonOptions);
            graph.LastHealthAt = repairNow;
            graph.LastSuccessAt = repairGraphStatus == "connected" ? repairNow : graph.LastSuccessAt;
            graph.UpdatedAt = repairNow;
            graph.RowVersion++;

            var exchange = existingConnections.Single(item =>
                item.ProviderCode == McopConstants.ExchangeProviderCode);
            if (scale > 1)
            {
                var exchangeStatus = ProviderStatus(existingScenario, "exchange");
                exchange.AuthMode = "mock";
                exchange.Status = exchangeStatus;
                exchange.ConfigurationJson = JsonSerializer.Serialize(
                    MockTenantSeederExchangeState.ForScenario(existingScenario),
                    JsonOptions);
                exchange.ModuleOrApiVersionsJson = JsonSerializer.Serialize(
                    new { provider = "ExchangeOnlineManagement/3.10.0-mock" },
                    JsonOptions);
                exchange.HealthJson = JsonSerializer.Serialize(new
                {
                    diagnostics = new[] { "Exchange Online wordt tenantgebonden door de demo-adapter gesimuleerd." }
                }, JsonOptions);
                exchange.LastHealthAt = repairNow;
                exchange.LastSuccessAt = exchangeStatus == "connected" ? repairNow : exchange.LastSuccessAt;
                exchange.UpdatedAt = repairNow;
                exchange.RowVersion++;
            }

            var azure = existingConnections.Single(item =>
                item.ProviderCode == McopConstants.AzureProviderCode);
            if (scale > 1)
            {
                var azureStatus = ProviderStatus(existingScenario, "azure");
                azure.AuthMode = "mock";
                azure.Status = azureStatus;
                azure.ConfigurationJson = JsonSerializer.Serialize(
                    MockTenantSeederAzureState.ForScenario(existingScenario),
                    JsonOptions);
                azure.ModuleOrApiVersionsJson = JsonSerializer.Serialize(
                    new { provider = "resource-graph/2024-04-01;arm-compute/2025-04-01-mock" },
                    JsonOptions);
                azure.HealthJson = JsonSerializer.Serialize(new
                {
                    diagnostics = new[] { "Azure wordt tenantgebonden door de demo-adapter gesimuleerd." }
                }, JsonOptions);
                azure.LastHealthAt = repairNow;
                azure.LastSuccessAt = azureStatus == "connected" ? repairNow : azure.LastSuccessAt;
                azure.UpdatedAt = repairNow;
                azure.RowVersion++;
            }

            await context.SaveChangesAsync(cancellationToken);
            return;
        }

        var scenario = NormalizeScenario(mockScenario);
        var now = DateTimeOffset.UtcNow;
        var graphStatus = scenario switch
        {
            "expired-token" => "reauthenticationRequired",
            "wrong-tenant" or "provider-unavailable" => "unavailable",
            "throttling" => "degraded",
            _ => "connected"
        };
        var graphPermissions = scenario == "missing-permission"
            ? new[] { "User.Read" }
            : new[]
            {
                "User.Read.All",
                "User.EnableDisableAccount.All",
                "User.ReadUpdate.All",
                "User.ReadWrite.All",
                "User.Create",
                "User.RevokeSessions.All",
                "GroupMember.Read.All",
                "GroupMember.ReadWrite.All",
                "LicenseAssignment.Read.All",
                "LicenseAssignment.ReadWrite.All",
                "Directory.Read.All",
                "Organization.Read.All",
                "RoleManagement.Read.Directory",
                "RoleAssignmentSchedule.Read.Directory",
                "RoleEligibilitySchedule.Read.Directory",
                "AuditLog.Read.All",
                "Policy.Read.All",
                "AccessReview.Read.All",
                "Application.Read.All",
                "Group.Read.All",
                "Team.ReadBasic.All",
                "Channel.ReadBasic.All",
                "ChannelMember.Read.All",
                "Sites.Read.All",
                "Reports.Read.All",
                "DeviceManagementManagedDevices.Read.All",
                "DeviceManagementManagedDevices.PrivilegedOperations.All",
                "Device.Read.All",
                "DeviceManagementServiceConfig.Read.All",
                "DeviceManagementConfiguration.Read.All",
                "DeviceManagementApps.Read.All",
                "ServiceHealth.Read.All",
                "SecurityIncident.Read.All",
                "SecurityAlert.Read.All",
                "eDiscovery.Read.All",
                "RecordsManagement.Read.All"
            };
        var graphState = new ProviderObservedState(
            scenario,
            graphPermissions,
            [
                "User Administrator",
                "Groups Administrator",
                "License Administrator",
                "Intune Administrator",
                "Security Reader",
                "eDiscovery Manager",
                "Records Management"
            ],
            [
                "Microsoft 365",
                "Exchange Online",
                "Microsoft Entra ID P1",
                "Microsoft Entra ID P2",
                "Microsoft Entra ID Governance",
                "Microsoft Intune",
                "Microsoft Defender XDR",
                "Microsoft Purview eDiscovery",
                "Microsoft Purview Records Management"
            ],
            graphStatus == "connected");

        var graphConnection = Connection(
            McopConstants.GraphProviderCode,
            "mock",
            graphStatus,
            graphState,
            graphStatus == "connected"
                ? ["Microsoft Graph wordt deterministisch door mockmode gesimuleerd."]
                : [$"Mockscenario {scenario} is actief."],
            "v1.0",
            now);
        context.ProviderConnections.AddRange(
            Connection(
                McopConstants.MockProviderCode,
                "mock",
                "connected",
                new ProviderObservedState(scenario, [], [], [], false),
                ["Deterministische mockprovider is actief."],
                "m2.mock.v1",
                now),
            graphConnection,
            Connection(
                McopConstants.ExchangeProviderCode,
                scale > 1 ? "mock" : "delegated",
                scale > 1 ? ProviderStatus(scenario, "exchange") : "notConfigured",
                scale > 1
                    ? MockTenantSeederExchangeState.ForScenario(scenario)
                    : new ProviderObservedState(scenario, [], [], ["Exchange Online"], false),
                scale > 1
                    ? ["Exchange Online wordt tenantgebonden door de demo-adapter gesimuleerd."]
                    : ["Start een expliciete delegated mockconnectie voor Exchange Online."],
                "ExchangeOnlineManagement/3.10.0-mock",
                now),
            Connection(
                McopConstants.AzureProviderCode,
                scale > 1 ? "mock" : "delegated",
                scale > 1 ? ProviderStatus(scenario, "azure") : "notConfigured",
                scale > 1
                    ? MockTenantSeederAzureState.ForScenario(scenario)
                    : new ProviderObservedState(scenario, [], [], [], false),
                scale > 1
                    ? ["Azure wordt tenantgebonden door de demo-adapter gesimuleerd."]
                    : ["Start een expliciete delegated mockconnectie voor Azure."],
                "resource-graph/2024-04-01;arm-compute/2025-04-01-mock",
                now));
        context.ProviderSessions.Add(new ProviderSessionRecord
        {
            Id = DeterministicGuid.Create(
                $"mcop:provider-session:{graphConnection.Id:D}:{McopConstants.MockActorId:D}:{McopConstants.GraphAudience}"),
            ProviderConnectionId = graphConnection.Id,
            ActorId = McopConstants.MockActorId,
            AccountSubject = "mock-alex-admin",
            ResourceAudience = McopConstants.GraphAudience,
            GrantedScopesJson = JsonSerializer.Serialize(graphPermissions, JsonOptions),
            ObservedRolesJson = JsonSerializer.Serialize(graphState.DirectoryRoles, JsonOptions),
            Status = graphStatus == "reauthenticationRequired" ? "expired" : "active",
            ExpiresAt = graphStatus == "reauthenticationRequired" ? now.AddMinutes(-5) : now.AddHours(8),
            LastUsedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        });
        await context.SaveChangesAsync(cancellationToken);
    }

    private static string ProviderStatus(string scenario, string? provider) => (provider, scenario) switch
    {
        (null, "expired-token") or ("exchange", "exchange-expired-token") or ("azure", "azure-expired-token") =>
            "reauthenticationRequired",
        (null, "wrong-tenant" or "provider-unavailable")
            or ("exchange", "exchange-wrong-tenant" or "exchange-unavailable")
            or ("azure", "azure-wrong-tenant" or "azure-unavailable") => "unavailable",
        (null, "throttling")
            or ("exchange", "exchange-throttling")
            or ("azure", "azure-throttling") => "degraded",
        _ => "connected"
    };

    private static async Task RefreshExistingDemoFreshnessAsync(
        McopDbContext context,
        CancellationToken cancellationToken)
    {
        var collectedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var freshUntil = collectedAt.AddMinutes(30);
        await context.ManagedObjects
            .Where(item => item.TenantId == McopConstants.MockTenantId && item.DeletedAt == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.CollectedAt, collectedAt)
                .SetProperty(item => item.FreshUntil, freshUntil), cancellationToken);
        await context.ManagedRelationships
            .Where(item => item.TenantId == McopConstants.MockTenantId && item.DeletedAt == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.CollectedAt, collectedAt)
                .SetProperty(item => item.FreshUntil, freshUntil), cancellationToken);
        await context.LicenseSkus
            .Where(item => item.TenantId == McopConstants.MockTenantId && item.DeletedAt == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.CollectedAt, collectedAt)
                .SetProperty(item => item.FreshUntil, freshUntil), cancellationToken);
        await context.UserLicenseAssignments
            .Where(item => item.TenantId == McopConstants.MockTenantId && item.DeletedAt == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.CollectedAt, collectedAt)
                .SetProperty(item => item.FreshUntil, freshUntil), cancellationToken);
    }

    private static ProviderConnection Connection(
        string code,
        string authMode,
        string status,
        ProviderObservedState state,
        IReadOnlyList<string> diagnostics,
        string version,
        DateTimeOffset now) =>
        new()
        {
            Id = DeterministicGuid.Create($"mcop:provider-connection:{McopConstants.MockTenantId:D}:{code}"),
            TenantId = McopConstants.MockTenantId,
            ProviderCode = code,
            AuthMode = authMode,
            Status = status,
            ConfigurationJson = JsonSerializer.Serialize(state, JsonOptions),
            HealthJson = JsonSerializer.Serialize(new { diagnostics }, JsonOptions),
            ModuleOrApiVersionsJson = JsonSerializer.Serialize(new { provider = version }, JsonOptions),
            LastHealthAt = now,
            LastSuccessAt = status == "connected" ? now : null,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };

    private static string NormalizeScenario(string scenario) =>
        scenario.Trim().ToLowerInvariant() switch
        {
            "missing-permission" => "missing-permission",
            "expired-token" => "expired-token",
            "wrong-tenant" => "wrong-tenant",
            "throttling" => "throttling",
            "provider-unavailable" => "provider-unavailable",
            "partial-sync" => "partial-sync",
            "invalid-delta-state" => "invalid-delta-state",
            "slow" => "slow",
            "delta-add-update-delete" => "delta-add-update-delete",
            "replication-delay" => "replication-delay",
            "exchange-missing-permission" => "exchange-missing-permission",
            "exchange-expired-token" => "exchange-expired-token",
            "exchange-wrong-tenant" => "exchange-wrong-tenant",
            "exchange-throttling" => "exchange-throttling",
            "exchange-unavailable" => "exchange-unavailable",
            "exchange-partial-sync" => "exchange-partial-sync",
            "exchange-invalid-delta" => "exchange-invalid-delta",
            "azure-missing-permission" => "azure-missing-permission",
            "azure-expired-token" => "azure-expired-token",
            "azure-wrong-tenant" => "azure-wrong-tenant",
            "azure-throttling" => "azure-throttling",
            "azure-unavailable" => "azure-unavailable",
            "azure-partial-sync" => "azure-partial-sync",
            "azure-invalid-cursor" => "azure-invalid-cursor",
            _ => "healthy"
        };

    private static readonly string[] IdentityGovernancePermissions =
    [
        "RoleManagement.Read.Directory",
        "RoleAssignmentSchedule.Read.Directory",
        "RoleEligibilitySchedule.Read.Directory",
        "AuditLog.Read.All",
        "Policy.Read.All",
        "AccessReview.Read.All",
        "Application.Read.All",
        "Directory.Read.All"
    ];

    private static readonly string[] CollaborationPermissions =
    [
        "Group.Read.All",
        "Team.ReadBasic.All",
        "Channel.ReadBasic.All",
        "ChannelMember.Read.All",
        "Sites.Read.All",
        "Reports.Read.All"
    ];

    private static readonly string[] SecurityOperationsPermissions =
    [
        "ServiceHealth.Read.All",
        "SecurityIncident.Read.All",
        "SecurityAlert.Read.All",
        "eDiscovery.Read.All",
        "RecordsManagement.Read.All"
    ];

    private static readonly string[] SecurityOperationsRoles =
    [
        "Security Reader",
        "eDiscovery Manager",
        "Records Management"
    ];
}
