using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcop.Application;
using Mcop.Contracts;
using Mcop.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Mcop.Infrastructure;

public sealed class IntelligenceService(
    McopDbContext database,
    IActorContextAccessor actorAccessor,
    IMcopStore coreStore,
    IClock clock,
    IConfiguration configuration)
{
    private const string RunSchema = "mcop.intelligenceRun.v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, DiagnosticDefinition> Diagnostics =
        new Dictionary<string, DiagnosticDefinition>(StringComparer.Ordinal)
        {
            ["sign-in"] = new(
                "Aanmeldproblemen",
                "Beoordeel accountstatus, Graph-providerhealth en inventoryfreshness.",
                "identity.user",
                ["target-present", "account-enabled", "graph-health", "inventory-freshness"]),
            ["mail"] = new(
                "Mailproblemen",
                "Beoordeel mailboxobject, Exchange-providerhealth en inventoryfreshness.",
                "exchange.mailbox",
                ["target-present", "mailbox-health", "exchange-health", "inventory-freshness"]),
            ["license"] = new(
                "Licentieproblemen",
                "Beoordeel gebruiker, licentie-inventory en beschikbare voorraad.",
                "identity.user",
                ["target-present", "license-inventory", "license-capability", "inventory-freshness"]),
            ["device-compliance"] = new(
                "Device compliance",
                "Beoordeel devicehealth, complianceprojectie en Graph-providerhealth.",
                "device.managed",
                ["target-present", "device-health", "compliance-state", "graph-health"]),
            ["teams-calling"] = new(
                "Teams calling",
                "Beoordeel Teams-userprojectie, Collaboration-inventory en Graph-providerhealth.",
                "collaboration.teamsUser",
                ["target-present", "teams-health", "collaboration-inventory", "graph-health"]),
            ["azure-unreachable"] = new(
                "Azure-resource onbereikbaar",
                "Beoordeel resourcehealth, Azure-providerhealth en inventoryfreshness.",
                "azure.resource",
                ["target-present", "resource-health", "azure-health", "inventory-freshness"]),
            ["graph-token"] = new(
                "Graph-sessie",
                "Beoordeel uitsluitend veilige providerstatus- en capabilitymetadata.",
                "provider.graph",
                ["graph-connection", "graph-health", "capability-state", "cached-read"])
        };

    private static readonly IReadOnlyDictionary<string, ReportTemplate> ReportTemplates =
        new Dictionary<string, ReportTemplate>(StringComparer.Ordinal)
        {
            ["tenant-operations-brief"] = new(
                "Tenant operations brief",
                ["operations", "management", "audit"],
                "confidential",
                ["inventory", "jobs", "findings", "providers"]),
            ["security-risk-brief"] = new(
                "Security risk brief",
                ["security", "management", "audit"],
                "restricted",
                ["findings", "incidents", "evidence-metadata"]),
            ["configuration-recovery-brief"] = new(
                "Configuration & recovery brief",
                ["operations", "management", "audit"],
                "confidential",
                ["configuration-snapshots", "drifts", "recovery-runs"])
        };

    private bool IsLocalMockEngine =>
        string.Equals(configuration["MCOP_PROFILE"], "mock", StringComparison.OrdinalIgnoreCase);

    public async Task<IntelligenceOverviewDto> GetOverviewAsync(CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        var capabilities = await LoadCapabilitiesAsync(scope, cancellationToken);
        var recentCandidates = (await PortableQuery.LatestAsync(
                database.Database,
                database.IntelligenceRuns.AsNoTracking()
                    .Where(item => item.TenantId == scope.TenantId),
                item => item.CreatedAt,
                50,
                cancellationToken))
            .ToArray();
        var recent = new List<IntelligenceRunDto>(recentCandidates.Length);
        foreach (var run in recentCandidates)
        {
            if (await CanReadGroundingAsync(scope, run, cancellationToken))
            {
                recent.Add(MapRun(run));
            }
        }
        return new IntelligenceOverviewDto(
            IsLocalMockEngine ? "localDeterministic" : "disabled",
            IsLocalMockEngine ? "available" : "externalProviderDisabled",
            false,
            IsLocalMockEngine
                ? "Mockmode verwerkt allowlisted tenantdata uitsluitend lokaal en deterministisch; er wordt niets naar een extern model verzonden."
                : "Een extern model is standaard uitgeschakeld totdat privacy-, regio-, retentie- en providerconfiguratie expliciet zijn goedgekeurd.",
            capabilities,
            Diagnostics.Select(entry => new IntelligenceDiagnosticDefinitionDto(
                entry.Key,
                McopConstants.IntelligenceVersion,
                entry.Value.DisplayName,
                entry.Value.Purpose,
                entry.Value.TargetType,
                entry.Value.CheckCodes)).ToArray(),
            ReportTemplates.Select(entry => new IntelligenceReportTemplateDto(
                entry.Key,
                McopConstants.IntelligenceVersion,
                entry.Value.DisplayName,
                entry.Value.Audiences,
                entry.Value.Classification,
                entry.Value.SourceTypes)).ToArray(),
            recent,
            clock.UtcNow);
    }

    public async Task<IntelligenceSearchPlanDto> PlanSearchAsync(
        IntelligenceSearchPlanRequestDto request,
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        await RequireCapabilityAsync(scope, McopConstants.IntelligenceSearchCapability, cancellationToken);
        RequireLocalEngine();
        return MapPlan(RequireSearchPlan(request.Query));
    }

    public async Task<IntelligenceRunDto> ExecuteSearchAsync(
        IntelligenceSearchExecuteRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        TenantGrantAuthorization.Require(scope.Session, "intelligence", "execute");
        await RequireCapabilityAsync(scope, McopConstants.IntelligenceSearchCapability, cancellationToken);
        RequireLocalEngine();
        var plan = RequireSearchPlan(request.Query);
        RequireSearchPlanScopes(scope, plan);
        if (!request.ReviewAccepted || !FixedEquals(plan.Fingerprint, request.PlanFingerprint))
        {
            throw Problem(
                409,
                "intelligence.planReviewRequired",
                "Zoekplan niet bevestigd",
                "Controleer het allowlisted zoekplan en bevestig exact dezelfde fingerprint.");
        }

        var result = plan.IntentCode == "findings"
            ? await ExecuteFindingSearchAsync(scope, plan, cancellationToken)
            : await ExecuteObjectSearchAsync(scope, plan, cancellationToken);
        return await PersistRunAsync(
            scope,
            "search",
            Hash(IntelligenceQueryPolicy.Normalize(request.Query)),
            MapPlan(plan),
            result.Sections,
            result.Sources,
            result.EvidenceGaps,
            result.Proposals,
            result.Classification,
            result.Uncertainty,
            correlationId,
            cancellationToken);
    }

    public async Task<IntelligenceRunDto> CreateSummaryAsync(
        IntelligenceSummaryRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        TenantGrantAuthorization.Require(scope.Session, "intelligence", "execute");
        await RequireCapabilityAsync(scope, McopConstants.IntelligenceSummaryCapability, cancellationToken);
        RequireLocalEngine();
        var sourceType = NormalizeEnum(
            request.SourceType,
            ["findings", "changes", "operations"],
            "sourceType");
        TenantGrantAuthorization.Require(
            scope.Session,
            sourceType is "findings" or "changes" ? "security" : "configuration",
            "read");
        var windowDays = RequireWindow(request.WindowDays);
        var since = clock.UtcNow.AddDays(-windowDays);
        var result = sourceType switch
        {
            "findings" => await SummarizeFindingsAsync(scope, since, cancellationToken),
            "changes" => await SummarizeChangesAsync(scope, since, cancellationToken),
            _ => await SummarizeOperationsAsync(scope, since, cancellationToken)
        };
        return await PersistRunAsync(
            scope,
            "summary",
            Hash($"{sourceType}\n{windowDays}"),
            new { sourceType, windowDays },
            result.Sections,
            result.Sources,
            result.EvidenceGaps,
            result.Proposals,
            result.Classification,
            result.Uncertainty,
            correlationId,
            cancellationToken);
    }

    public async Task<IntelligenceRunDto> RunDiagnosticAsync(
        IntelligenceDiagnosticRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        TenantGrantAuthorization.Require(scope.Session, "intelligence", "execute");
        await RequireCapabilityAsync(scope, McopConstants.IntelligenceDiagnosticsCapability, cancellationToken);
        RequireLocalEngine();
        var scenarioCode = request.ScenarioCode.Trim().ToLowerInvariant();
        if (!Diagnostics.TryGetValue(scenarioCode, out var definition))
        {
            throw Problem(
                400,
                "intelligence.diagnosticUnknown",
                "Diagnostiek onbekend",
                "Kies een expliciet versioned diagnostiekscenario.");
        }

        ManagedObject? target = null;
        if (request.TargetObjectId.HasValue)
        {
            target = await database.ManagedObjects.AsNoTracking()
                .SingleOrDefaultAsync(
                    item => item.Id == request.TargetObjectId.Value
                        && item.TenantId == scope.TenantId
                        && item.DeletedAt == null,
                    cancellationToken)
                ?? throw Problem(
                    404,
                    "intelligence.targetNotFound",
                    "Doelobject niet gevonden",
                    "Het diagnostiekdoel bestaat niet binnen de actieve tenant.");
            if (scenarioCode != "graph-token"
                && !MatchesDiagnosticTarget(definition.TargetType, target.ObjectType))
            {
                throw Problem(
                    422,
                    "intelligence.targetTypeMismatch",
                    "Doeltype ongeldig",
                    $"Dit scenario vereist een doel van type {definition.TargetType}.");
            }
            TenantGrantAuthorization.RequireObject(scope.Session, target.ObjectType, "read");
        }
        else if (scenarioCode != "graph-token")
        {
            throw Problem(
                400,
                "intelligence.targetRequired",
                "Doelobject vereist",
                "Kies een tenantgebonden object voor dit diagnostiekscenario.");
        }

        var result = await BuildDiagnosticAsync(
            scope,
            scenarioCode,
            definition,
            target,
            cancellationToken);
        return await PersistRunAsync(
            scope,
            "diagnostic",
            Hash($"{scenarioCode}\n{request.TargetObjectId?.ToString("D") ?? string.Empty}"),
            new
            {
                scenarioCode,
                version = McopConstants.IntelligenceVersion,
                targetObjectId = request.TargetObjectId
            },
            result.Sections,
            result.Sources,
            result.EvidenceGaps,
            result.Proposals,
            result.Classification,
            result.Uncertainty,
            correlationId,
            cancellationToken);
    }

    public async Task<IntelligenceRunDto> CreateReportAsync(
        IntelligenceReportRequestDto request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        TenantGrantAuthorization.Require(scope.Session, "intelligence", "execute");
        await RequireCapabilityAsync(scope, McopConstants.IntelligenceReportCapability, cancellationToken);
        RequireLocalEngine();
        var templateCode = request.TemplateCode.Trim().ToLowerInvariant();
        if (!ReportTemplates.TryGetValue(templateCode, out var template))
        {
            throw Problem(
                400,
                "intelligence.reportTemplateUnknown",
                "Rapporttemplate onbekend",
                "Kies een expliciet versioned rapporttemplate.");
        }
        TenantGrantAuthorization.Require(
            scope.Session,
            templateCode == "security-risk-brief" ? "security" : "configuration",
            "read");
        var audience = request.Audience.Trim().ToLowerInvariant();
        if (!template.Audiences.Contains(audience, StringComparer.Ordinal))
        {
            throw Problem(
                422,
                "intelligence.reportAudienceInvalid",
                "Rapportdoelgroep ongeldig",
                "De gekozen doelgroep is niet allowlisted voor dit template.");
        }
        var windowDays = RequireWindow(request.WindowDays);
        var result = await BuildReportAsync(
            scope,
            templateCode,
            template,
            audience,
            windowDays,
            cancellationToken);
        return await PersistRunAsync(
            scope,
            "report",
            Hash($"{templateCode}\n{audience}\n{windowDays}"),
            new
            {
                templateCode,
                version = McopConstants.IntelligenceVersion,
                audience,
                windowDays
            },
            result.Sections,
            result.Sources,
            result.EvidenceGaps,
            result.Proposals,
            template.Classification,
            result.Uncertainty,
            correlationId,
            cancellationToken);
    }

    public async Task<IntelligenceRunDto> GetRunAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var scope = await RequireReadScopeAsync(cancellationToken);
        var run = await database.IntelligenceRuns.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == id && item.TenantId == scope.TenantId,
                cancellationToken)
            ?? throw Problem(
                404,
                "intelligence.runNotFound",
                "Intelligence-run niet gevonden",
                "De run bestaat niet binnen de actieve tenant.");
        await RequireCapabilityAsync(
            scope,
            CapabilityForKind(run.Kind),
            cancellationToken);
        if (!await CanReadGroundingAsync(scope, run, cancellationToken))
        {
            throw Problem(
                403,
                "tenancy.domainScopeRequired",
                "Tenantdomein niet toegestaan",
                "De actieve tenantgrant dekt niet alle brondomeinen van deze Intelligence-run.");
        }
        return MapRun(run);
    }

    private async Task<IntelligenceResult> ExecuteObjectSearchAsync(
        RequestScope scope,
        IntelligenceSearchPlan plan,
        CancellationToken cancellationToken)
    {
        var candidates = (await PortableQuery.LatestAsync(
                database.Database,
                database.ManagedObjects.AsNoTracking()
                    .Where(item => item.TenantId == scope.TenantId && item.DeletedAt == null),
                item => item.CollectedAt,
                1000,
                cancellationToken))
            .ToArray();
        var filtered = candidates
            .Where(item => TenantGrantAuthorization.AllowsObject(
                scope.Session,
                item.ObjectType))
            .Where(item => plan.ObjectTypes.Count == 0
                || plan.ObjectTypes.Any(type => MatchesSearchType(type, item.ObjectType)))
            .Where(item => plan.Statuses.Count == 0
                || plan.Statuses.Contains(item.Status, StringComparer.OrdinalIgnoreCase)
                || (plan.Statuses.Contains("disabled", StringComparer.Ordinal)
                    && !item.AccountEnabled))
            .Where(item => string.IsNullOrWhiteSpace(plan.SearchText)
                || Contains(item.DisplayName, plan.SearchText)
                || Contains(item.CanonicalName, plan.SearchText)
                || Contains(item.SearchDocument, plan.SearchText))
            .Take(plan.MaxResults)
            .ToArray();
        var sources = filtered.Select(item => ObjectSource(item, clock.UtcNow)).ToArray();
        var facts = filtered.Select(item => new IntelligenceFactDto(
            item.DisplayName,
            $"{item.ObjectType} · {item.Status} · {Freshness(item.FreshUntil, clock.UtcNow)}",
            $"object:{item.Id:D}",
            RouteForObject(item),
            item.Risk)).ToArray();
        return new IntelligenceResult(
            [
                new(
                    "search-results",
                    "Tenantgebonden zoekresultaten",
                    filtered.Length == 0
                        ? "Geen objecten voldeden aan het beoordeelde allowlisted zoekplan."
                        : $"{filtered.Length} object(en) voldeden aan het beoordeelde allowlisted zoekplan.",
                    facts)
            ],
            sources,
            filtered.Length == 0 ? ["Geen passende gecachete inventory gevonden."] : [],
            filtered.Take(5).Select(item => new IntelligenceProposalDto(
                $"open-{item.Id:N}",
                $"Open {item.DisplayName}",
                "Bekijk de bronprojectie en freshness voordat een bestaande actie of workflow wordt gestart.",
                RouteForObject(item),
                null,
                null,
                false)).ToArray(),
            "confidential",
            DetermineUncertainty(sources));
    }

    private async Task<IntelligenceResult> ExecuteFindingSearchAsync(
        RequestScope scope,
        IntelligenceSearchPlan plan,
        CancellationToken cancellationToken)
    {
        var candidates = (await PortableQuery.LatestAsync(
                database.Database,
                database.Findings.AsNoTracking()
                    .Where(item => item.TenantId == scope.TenantId),
                item => item.LastDetectedAt,
                1000,
                cancellationToken))
            .ToArray();
        var filtered = candidates
            .Where(item => plan.Statuses.Count == 0
                || plan.Statuses.Contains(item.Status, StringComparer.OrdinalIgnoreCase))
            .Where(item => plan.Severities.Count == 0
                || plan.Severities.Contains(item.Severity, StringComparer.OrdinalIgnoreCase))
            .Where(item => string.IsNullOrWhiteSpace(plan.SearchText)
                || Contains(item.Title, plan.SearchText)
                || Contains(item.RuleCode, plan.SearchText))
            .Take(plan.MaxResults)
            .ToArray();
        var sources = filtered.Select(item => new IntelligenceGroundingSourceDto(
            $"finding-{item.Id:N}",
            "finding",
            $"finding:{item.Id:D}",
            item.Title,
            Freshness(item.UpdatedAt.AddHours(24), clock.UtcNow),
            "confidential",
            item.LastDetectedAt)).ToArray();
        return new IntelligenceResult(
            [
                new(
                    "search-results",
                    "Tenantgebonden findings",
                    filtered.Length == 0
                        ? "Geen findings voldeden aan het beoordeelde allowlisted zoekplan."
                        : $"{filtered.Length} finding(s) voldeden aan het beoordeelde allowlisted zoekplan.",
                    filtered.Select(item => new IntelligenceFactDto(
                        item.Title,
                        $"{item.Severity} · {item.Status} · regel {item.RuleCode} v{item.RuleVersion}",
                        $"finding:{item.Id:D}",
                        $"/security/findings/{item.Id:D}",
                        item.Severity)).ToArray())
            ],
            sources,
            filtered.Length == 0 ? ["Geen passende findings gevonden."] : [],
            filtered.Take(5).Select(item => new IntelligenceProposalDto(
                $"review-{item.Id:N}",
                $"Beoordeel {item.Title}",
                "Open de bestaande findingdetailroute voor evidence, ownership en allowlisted vervolgstappen.",
                $"/security/findings/{item.Id:D}",
                null,
                null,
                false)).ToArray(),
            "confidential",
            DetermineUncertainty(sources));
    }

    private async Task<IntelligenceResult> SummarizeFindingsAsync(
        RequestScope scope,
        DateTimeOffset since,
        CancellationToken cancellationToken)
    {
        var items = (await PortableQuery.SinceAsync(
                database.Database,
                database.Findings.AsNoTracking()
                    .Where(item => item.TenantId == scope.TenantId),
                item => item.UpdatedAt,
                since,
                cancellationToken))
            .ToArray();
        var sources = items.OrderByDescending(item => item.UpdatedAt).Take(50)
            .Select(item => new IntelligenceGroundingSourceDto(
                $"finding-{item.Id:N}",
                "finding",
                $"finding:{item.Id:D}",
                item.Title,
                Freshness(item.UpdatedAt.AddHours(24), clock.UtcNow),
                "confidential",
                item.UpdatedAt)).ToArray();
        var facts = items.GroupBy(item => $"{item.Severity}:{item.Status}")
            .OrderByDescending(group => group.Count())
            .Select(group => new IntelligenceFactDto(
                group.Key,
                group.Count().ToString(),
                null,
                "/security/findings",
                group.Key.Split(':')[0])).ToArray();
        return Result(
            "finding-summary",
            "Findingsoverzicht",
            items.Length == 0
                ? "In het gekozen venster zijn geen bijgewerkte findings vastgelegd."
                : $"{items.Length} finding(s) zijn in het gekozen venster bijgewerkt.",
            facts,
            sources,
            items.Length == 0 ? ["Geen findingsevidence in het gekozen venster."] : [],
            [
                Proposal(
                    "review-findings",
                    "Beoordeel open findings",
                    "Open de bestaande findingsconsole met evidence en ownership.",
                    "/security/findings")
            ]);
    }

    private async Task<IntelligenceResult> SummarizeChangesAsync(
        RequestScope scope,
        DateTimeOffset since,
        CancellationToken cancellationToken)
    {
        var items = (await PortableQuery.SinceAsync(
                database.Database,
                database.ChangeRecords.AsNoTracking()
                    .Where(item => item.TenantId == scope.TenantId),
                item => item.CreatedAt,
                since,
                cancellationToken))
            .ToArray();
        var sources = items.OrderByDescending(item => item.CreatedAt).Take(50)
            .Select(item => new IntelligenceGroundingSourceDto(
                $"change-{item.Id:N}",
                "changeRecord",
                $"change:{item.Id:D}",
                item.ActionCode,
                "recorded",
                "confidential",
                item.CreatedAt)).ToArray();
        var facts = items.GroupBy(item => $"{item.ActionCode}:{item.ExecutionResult}")
            .OrderByDescending(group => group.Count())
            .Take(20)
            .Select(group => new IntelligenceFactDto(
                group.Key,
                group.Count().ToString(),
                null,
                "/audit",
                null)).ToArray();
        return Result(
            "change-summary",
            "Wijzigingsoverzicht",
            items.Length == 0
                ? "In het gekozen venster zijn geen append-only changerecords vastgelegd."
                : $"{items.Length} append-only changerecord(s) zijn samengevat zonder payloadinhoud.",
            facts,
            sources,
            items.Length == 0 ? ["Geen changerecords in het gekozen venster."] : [],
            [Proposal("review-audit", "Beoordeel audittrail", "Open de bestaande auditconsole.", "/audit")]);
    }

    private async Task<IntelligenceResult> SummarizeOperationsAsync(
        RequestScope scope,
        DateTimeOffset since,
        CancellationToken cancellationToken)
    {
        var syncRuns = (await database.InventorySyncRuns.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId)
                .ToListAsync(cancellationToken))
            .Where(item => item.StartedAt >= since)
            .ToArray();
        var jobs = (await PortableQuery.SinceAsync(
                database.Database,
                database.Jobs.AsNoTracking()
                    .Where(item => item.TenantId == scope.TenantId),
                item => item.CreatedAt,
                since,
                cancellationToken))
            .ToArray();
        var sources = syncRuns.OrderByDescending(item => item.StartedAt).Take(30)
            .Select(item => new IntelligenceGroundingSourceDto(
                $"sync-{item.Id:N}",
                "inventoryRun",
                $"inventoryRun:{item.Id:D}",
                $"{item.ProviderCode} {item.Scope}",
                item.Status,
                "internal",
                item.CompletedAt ?? item.StartedAt))
            .Concat(jobs.OrderByDescending(item => item.CreatedAt).Take(30)
                .Select(item => new IntelligenceGroundingSourceDto(
                    $"job-{item.Id:N}",
                    "job",
                    $"job:{item.Id:D}",
                    item.OperationCode,
                    item.Status,
                    "confidential",
                    item.CompletedAt ?? item.CreatedAt)))
            .ToArray();
        var facts = syncRuns.GroupBy(item => $"sync:{item.Status}")
            .Select(group => new IntelligenceFactDto(
                group.Key,
                group.Count().ToString(),
                null,
                "/operations",
                group.Key.Contains("failed", StringComparison.OrdinalIgnoreCase) ? "high" : null))
            .Concat(jobs.GroupBy(item => $"job:{item.Status}")
                .Select(group => new IntelligenceFactDto(
                    group.Key,
                    group.Count().ToString(),
                    null,
                    "/operations/jobs",
                    group.Key.Contains("failed", StringComparison.OrdinalIgnoreCase) ? "high" : null)))
            .ToArray();
        return Result(
            "operations-summary",
            "Operationeel overzicht",
            $"{syncRuns.Length} inventoryrun(s) en {jobs.Length} job(s) vallen binnen het gekozen venster.",
            facts,
            sources,
            sources.Length == 0 ? ["Geen operationele runs in het gekozen venster."] : [],
            [Proposal("review-operations", "Beoordeel operations", "Open de bestaande operationele consoles.", "/operations")]);
    }

    private async Task<IntelligenceResult> BuildDiagnosticAsync(
        RequestScope scope,
        string scenarioCode,
        DiagnosticDefinition definition,
        ManagedObject? target,
        CancellationToken cancellationToken)
    {
        var providerCode = scenarioCode switch
        {
            "mail" => McopConstants.ExchangeProviderCode,
            "azure-unreachable" => McopConstants.AzureProviderCode,
            _ => McopConstants.GraphProviderCode
        };
        TenantGrantAuthorization.RequireProvider(scope.Session, providerCode, "read");
        var connection = (await database.ProviderConnections.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId
                    && item.ProviderCode == providerCode)
                .ToListAsync(cancellationToken))
            .OrderByDescending(item => item.UpdatedAt)
            .FirstOrDefault();
        var capabilityCodes = ScenarioCapabilities(scenarioCode);
        var capabilities = await database.Capabilities.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ActorId == scope.Actor.PlatformUserId
                && capabilityCodes.Contains(item.Code))
            .ToListAsync(cancellationToken);
        var sources = new List<IntelligenceGroundingSourceDto>();
        if (target is not null)
        {
            sources.Add(ObjectSource(target, clock.UtcNow));
        }
        if (connection is not null)
        {
            sources.Add(new(
                $"provider-{connection.Id:N}",
                "providerHealth",
                $"provider:{connection.Id:D}",
                connection.ProviderCode,
                connection.Status,
                "internal",
                connection.LastHealthAt ?? connection.UpdatedAt));
        }
        sources.AddRange(capabilities.Select(item => new IntelligenceGroundingSourceDto(
            $"capability-{item.Id:N}",
            "capability",
            $"capability:{item.Code}",
            item.Code,
            item.Availability,
            "internal",
            item.CheckedAt)));

        var facts = new List<IntelligenceFactDto>
        {
            new(
                "Scenario",
                $"{scenarioCode} v{McopConstants.IntelligenceVersion}",
                null,
                null,
                null),
            new(
                "Doel",
                target is null ? "Providerdiagnostiek zonder objectdoel" : $"{target.DisplayName} · {target.ObjectType}",
                target is null ? null : $"object:{target.Id:D}",
                target is null ? null : RouteForObject(target),
                null),
            new(
                $"{providerCode} provider",
                connection?.Status ?? "notConfigured",
                connection is null ? null : $"provider:{connection.Id:D}",
                "/settings/providers",
                ProviderSeverity(connection?.Status))
        };
        if (target is not null)
        {
            facts.Add(new(
                "Objectstatus",
                $"{target.Status}; accountEnabled={target.AccountEnabled}; health={target.Health ?? "unknown"}",
                $"object:{target.Id:D}",
                RouteForObject(target),
                TargetSeverity(target)));
            facts.Add(new(
                "Freshness",
                Freshness(target.FreshUntil, clock.UtcNow),
                $"object:{target.Id:D}",
                RouteForObject(target),
                target.FreshUntil < clock.UtcNow ? "medium" : null));
        }
        facts.AddRange(capabilities.OrderBy(item => item.Code).Select(item =>
            new IntelligenceFactDto(
                item.Code,
                $"{item.Availability}: {item.Explanation ?? item.ReasonCode ?? "geen toelichting"}",
                $"capability:{item.Code}",
                "/settings/providers",
                item.Availability == "unavailable" ? "high" : item.Availability == "readOnly" ? "medium" : null)));

        var gaps = new List<string>();
        if (target is null && scenarioCode != "graph-token")
        {
            gaps.Add("Geen tenantgebonden doelobject aangeleverd.");
        }
        if (connection is null)
        {
            gaps.Add($"{providerCode} provider is niet geconfigureerd.");
        }
        if (capabilities.Count != capabilityCodes.Count)
        {
            gaps.Add("Niet alle vereiste capabilities zijn voor de actieve actor geëvalueerd.");
        }
        if (target?.FreshUntil < clock.UtcNow)
        {
            gaps.Add("De objectprojectie is stale; vernieuw inventory voordat conclusies worden gebruikt.");
        }
        var proposals = new List<IntelligenceProposalDto>
        {
            Proposal(
                "provider-diagnostics",
                "Open providerdiagnostics",
                "Controleer connectie, permissions, health en capabilityredenen.",
                "/settings/providers")
        };
        if (target is not null)
        {
            proposals.Add(Proposal(
                "review-target",
                $"Open {target.DisplayName}",
                "Controleer de bronprojectie en beschikbare bestaande acties.",
                RouteForObject(target)));
        }
        return Result(
            $"diagnostic-{scenarioCode}",
            definition.DisplayName,
            gaps.Count == 0
                ? "Alle versioned controles hebben voldoende tenantgebonden evidence; dit is een diagnosevoorstel, geen autonome conclusie."
                : $"{gaps.Count} evidence gap(s) begrenzen de diagnose.",
            facts,
            sources,
            gaps,
            proposals);
    }

    private async Task<IntelligenceResult> BuildReportAsync(
        RequestScope scope,
        string templateCode,
        ReportTemplate template,
        string audience,
        int windowDays,
        CancellationToken cancellationToken)
    {
        var since = clock.UtcNow.AddDays(-windowDays);
        var canReadSecurity = TenantGrantAuthorization.Allows(
            scope.Session,
            "security",
            "read");
        var canReadConfiguration = TenantGrantAuthorization.Allows(
            scope.Session,
            "configuration",
            "read");
        var findings = (await database.Findings.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId)
                .ToListAsync(cancellationToken))
            .Where(_ => canReadSecurity)
            .Where(item => item.UpdatedAt >= since)
            .ToArray();
        var incidents = (await database.SecurityIncidents.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId)
                .ToListAsync(cancellationToken))
            .Where(_ => canReadSecurity)
            .Where(item => item.UpdatedAt >= since)
            .ToArray();
        var syncRuns = (await database.InventorySyncRuns.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId)
                .ToListAsync(cancellationToken))
            .Where(_ => canReadConfiguration)
            .Where(item => item.StartedAt >= since)
            .ToArray();
        var recoveryRuns = (await database.ConfigurationRecoveryRuns.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId)
                .ToListAsync(cancellationToken))
            .Where(_ => canReadConfiguration)
            .Where(item => item.CreatedAt >= since)
            .ToArray();
        var drifts = (await database.ConfigurationDrifts.AsNoTracking()
                .Where(item => item.TenantId == scope.TenantId)
                .ToListAsync(cancellationToken))
            .Where(_ => canReadConfiguration)
            .Where(item => item.EvaluatedAt >= since)
            .ToArray();
        var providers = (await database.ProviderConnections.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId)
            .ToListAsync(cancellationToken))
            .Where(_ => canReadConfiguration)
            .ToArray();

        var sources = new List<IntelligenceGroundingSourceDto>();
        sources.AddRange(findings.OrderByDescending(item => item.UpdatedAt).Take(25).Select(item =>
            new IntelligenceGroundingSourceDto(
                $"finding-{item.Id:N}",
                "finding",
                $"finding:{item.Id:D}",
                item.Title,
                item.Status,
                "confidential",
                item.UpdatedAt)));
        sources.AddRange(incidents.OrderByDescending(item => item.UpdatedAt).Take(25).Select(item =>
            new IntelligenceGroundingSourceDto(
                $"incident-{item.Id:N}",
                "securityIncident",
                $"incident:{item.Id:D}",
                item.Title,
                item.Status,
                "restricted",
                item.UpdatedAt)));
        sources.AddRange(syncRuns.OrderByDescending(item => item.StartedAt).Take(25).Select(item =>
            new IntelligenceGroundingSourceDto(
                $"sync-{item.Id:N}",
                "inventoryRun",
                $"inventoryRun:{item.Id:D}",
                $"{item.ProviderCode} {item.Scope}",
                item.Status,
                "internal",
                item.CompletedAt ?? item.StartedAt)));
        sources.AddRange(recoveryRuns.OrderByDescending(item => item.CreatedAt).Take(25).Select(item =>
            new IntelligenceGroundingSourceDto(
                $"recovery-{item.Id:N}",
                "configurationRecoveryRun",
                $"configurationRecoveryRun:{item.Id:D}",
                item.Status,
                item.Stage,
                "confidential",
                item.CompletedAt ?? item.UpdatedAt)));

        var sections = new List<IntelligenceSectionDto>
        {
            new(
                "report-context",
                template.DisplayName,
                $"Deterministisch rapport voor doelgroep {audience}, venster {windowDays} dag(en), template {templateCode} v{McopConstants.IntelligenceVersion}.",
                [
                    new("Findings", findings.Length.ToString(), null, "/security/findings", null),
                    new("Security incidents", incidents.Length.ToString(), null, "/security/operations", null),
                    new("Inventory runs", syncRuns.Length.ToString(), null, "/operations", null),
                    new("Configuration drifts", drifts.Length.ToString(), null, "/configuration/recovery", null),
                    new("Recovery runs", recoveryRuns.Length.ToString(), null, "/configuration/recovery", null)
                ]),
            new(
                "provider-state",
                "Providerstatus",
                providers.Length == 0
                    ? "Geen providerconnections zijn voor de tenant geregistreerd."
                    : $"{providers.Length} providerconnection(s) zijn veilig op statusmetadata samengevat.",
                providers.OrderBy(item => item.ProviderCode).Select(item => new IntelligenceFactDto(
                    item.ProviderCode,
                    item.Status,
                    $"provider:{item.Id:D}",
                    "/settings/providers",
                    ProviderSeverity(item.Status))).ToArray())
        };
        var gaps = new List<string>();
        if (sources.Count == 0)
        {
            gaps.Add("Geen bronruns of bevindingen in het gekozen venster.");
        }
        if (providers.Any(item => item.Status is not ("connected" or "degraded")))
        {
            gaps.Add("Eén of meer providers zijn niet connected; delen van het rapport kunnen op cache berusten.");
        }
        return new IntelligenceResult(
            sections,
            sources,
            gaps,
            [
                Proposal("review-operations", "Open operations", "Beoordeel bronruns en jobs.", "/operations"),
                Proposal("review-findings", "Open findings", "Beoordeel findingsevidence en ownership.", "/security/findings"),
                Proposal("review-configuration", "Open configuration & recovery", "Beoordeel drift- en recovery-evidence.", "/configuration/recovery")
            ],
            template.Classification,
            DetermineUncertainty(sources));
    }

    private async Task<IntelligenceRunDto> PersistRunAsync(
        RequestScope scope,
        string kind,
        string inputHash,
        object intent,
        IReadOnlyList<IntelligenceSectionDto> sections,
        IReadOnlyList<IntelligenceGroundingSourceDto> sources,
        IReadOnlyList<string> evidenceGaps,
        IReadOnlyList<IntelligenceProposalDto> proposals,
        string classification,
        string uncertainty,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var output = new StoredOutput(
            intent is IntelligenceSearchPlanDto plan ? plan : null,
            sections,
            evidenceGaps,
            proposals);
        var intentJson = Serialize(intent);
        var outputJson = Serialize(output);
        var groundingJson = Serialize(sources);
        var run = new IntelligenceRun
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            ActorId = scope.Actor.PlatformUserId,
            Kind = kind,
            SchemaVersion = RunSchema,
            EngineMode = "localDeterministic",
            Status = "succeeded",
            InputHash = inputHash,
            IntentJson = intentJson,
            OutputJson = outputJson,
            GroundingJson = groundingJson,
            Classification = classification,
            Uncertainty = uncertainty,
            ContentHash = Hash($"{RunSchema}\n{intentJson}\n{outputJson}\n{groundingJson}"),
            SourceCount = sources.Count,
            CorrelationId = correlationId,
            RowVersion = 1,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = now,
            RetainUntil = now.AddDays(90)
        };
        database.IntelligenceRuns.Add(run);
        AddAudit(
            scope,
            "IntelligenceRunCompleted",
            run,
            new
            {
                run.Id,
                run.Kind,
                version = McopConstants.IntelligenceVersion,
                run.EngineMode,
                run.Status,
                run.InputHash,
                run.ContentHash,
                run.SourceCount,
                run.Uncertainty,
                run.Classification
            });
        await database.SaveChangesAsync(cancellationToken);
        return MapRun(run);
    }

    private async Task<IReadOnlyList<IntelligenceCapabilityDto>> LoadCapabilitiesAsync(
        RequestScope scope,
        CancellationToken cancellationToken)
    {
        var codes = IntelligenceCapabilityCodes();
        var evidence = await database.Capabilities.AsNoTracking()
            .Where(item => item.TenantId == scope.TenantId
                && item.ActorId == scope.Actor.PlatformUserId
                && codes.Contains(item.Code))
            .ToDictionaryAsync(item => item.Code, StringComparer.Ordinal, cancellationToken);
        return codes.Select(code =>
        {
            evidence.TryGetValue(code, out var item);
            if (!IsLocalMockEngine)
            {
                return new IntelligenceCapabilityDto(
                    code,
                    "unavailable",
                    "intelligence.externalProviderDisabled",
                    "De lokale engine is alleen in mockmode actief; een extern model is niet geconfigureerd.");
            }
            return new IntelligenceCapabilityDto(
                code,
                item?.Availability ?? "unavailable",
                item?.ReasonCode ?? "capability.notEvaluated",
                item?.Explanation ?? "De capability is niet voor de actieve actor en tenant geëvalueerd.");
        }).ToArray();
    }

    private async Task<RequestScope> RequireReadScopeAsync(CancellationToken cancellationToken)
    {
        var actor = actorAccessor.Current;
        if (!actor.Roles.Any(role => role is
                McopConstants.CloudAdministratorRole
                or McopConstants.PlatformAdministratorRole
                or McopConstants.SecurityAdministratorRole
                or McopConstants.AuditorRole))
        {
            throw Problem(
                403,
                "authorization.roleMissing",
                "Onvoldoende platformrol",
                "Intelligence vereist een expliciete tenantgebonden platformrol.");
        }
        var session = await coreStore.GetSessionAsync(actor.PlatformUserId, cancellationToken);
        TenantGrantAuthorization.Require(session, "intelligence", "read");
        return new RequestScope(actor, session);
    }

    private async Task RequireCapabilityAsync(
        RequestScope scope,
        string code,
        CancellationToken cancellationToken)
    {
        var capability = await database.Capabilities.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == scope.TenantId
                    && item.ActorId == scope.Actor.PlatformUserId
                    && item.Code == code,
                cancellationToken);
        if (capability?.Availability is not ("available" or "readOnly"))
        {
            throw Problem(
                403,
                capability?.ReasonCode ?? "capability.unavailable",
                "Capability niet beschikbaar",
                capability?.Explanation
                    ?? $"Capability {code} is niet voor de actieve actor en tenant geëvalueerd.");
        }
    }

    private void RequireLocalEngine()
    {
        if (!IsLocalMockEngine)
        {
            throw Problem(
                503,
                "intelligence.externalProviderDisabled",
                "Intelligence-engine uitgeschakeld",
                "Een extern model is niet geconfigureerd; er is geen stille fallback of providercall.");
        }
    }

    private static IntelligenceSearchPlan RequireSearchPlan(string? query)
    {
        var result = IntelligenceQueryPolicy.Plan(query);
        if (result.Plan is null)
        {
            throw Problem(
                400,
                result.ErrorCode ?? "intelligence.queryInvalid",
                "Zoekvraag ongeldig",
                result.ErrorMessage ?? "De zoekvraag kon niet veilig naar een read-only plan worden vertaald.");
        }
        return result.Plan;
    }

    private static void RequireSearchPlanScopes(
        RequestScope scope,
        IntelligenceSearchPlan plan)
    {
        if (plan.IntentCode == "findings")
        {
            TenantGrantAuthorization.Require(scope.Session, "security", "read");
            return;
        }

        foreach (var objectType in plan.ObjectTypes)
        {
            TenantGrantAuthorization.RequireObject(scope.Session, objectType, "read");
        }
    }

    private async Task<bool> CanReadGroundingAsync(
        RequestScope scope,
        IntelligenceRun run,
        CancellationToken cancellationToken)
    {
        var sources = Deserialize<IReadOnlyList<IntelligenceGroundingSourceDto>>(run.GroundingJson)
            ?? [];
        foreach (var source in sources)
        {
            switch (source.SourceType)
            {
                case "managedObject":
                {
                    if (!TryReferenceId(source.Reference, "object:", out var objectId))
                    {
                        return false;
                    }
                    var objectType = await database.ManagedObjects.AsNoTracking()
                        .Where(item => item.Id == objectId && item.TenantId == scope.TenantId)
                        .Select(item => item.ObjectType)
                        .SingleOrDefaultAsync(cancellationToken);
                    if (objectType is null
                        || !TenantGrantAuthorization.AllowsObject(scope.Session, objectType))
                    {
                        return false;
                    }
                    break;
                }
                case "finding":
                case "changeRecord":
                case "securityIncident":
                    if (!TenantGrantAuthorization.Allows(scope.Session, "security", "read"))
                    {
                        return false;
                    }
                    break;
                case "inventoryRun":
                case "job":
                case "configurationRecoveryRun":
                    if (!TenantGrantAuthorization.Allows(scope.Session, "configuration", "read"))
                    {
                        return false;
                    }
                    break;
                case "providerHealth":
                {
                    if (!TryReferenceId(source.Reference, "provider:", out var providerId))
                    {
                        return false;
                    }
                    var providerCode = await database.ProviderConnections.AsNoTracking()
                        .Where(item => item.Id == providerId && item.TenantId == scope.TenantId)
                        .Select(item => item.ProviderCode)
                        .SingleOrDefaultAsync(cancellationToken);
                    if (providerCode is null
                        || !TenantGrantAuthorization.AllowsProvider(scope.Session, providerCode))
                    {
                        return false;
                    }
                    break;
                }
                case "capability":
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool TryReferenceId(
        string reference,
        string prefix,
        out Guid id)
    {
        id = default;
        return reference.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParse(reference[prefix.Length..], out id);
    }

    private void AddAudit(
        RequestScope scope,
        string eventType,
        IntelligenceRun run,
        object payloadValue)
    {
        var payload = Serialize(payloadValue);
        database.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = scope.TenantId,
            ActorId = scope.Actor.PlatformUserId,
            OccurredAt = clock.UtcNow,
            EventType = eventType,
            TargetType = "intelligence.run",
            TargetId = run.Id.ToString("D"),
            CorrelationId = run.CorrelationId,
            Classification = "internal",
            Summary = "Een lokale, deterministische en grounded Intelligence-run is voltooid.",
            PayloadJson = payload,
            PayloadHash = Hash(payload)
        });
    }

    private static IntelligenceRunDto MapRun(IntelligenceRun item)
    {
        var output = Deserialize<StoredOutput>(item.OutputJson)
            ?? new(null, [], ["Persistente uitvoer kon niet worden gelezen."], []);
        return new(
            item.Id,
            item.Kind,
            McopConstants.IntelligenceVersion,
            item.Status,
            item.EngineMode,
            item.InputHash,
            output.SearchPlan,
            output.Sections,
            Deserialize<IReadOnlyList<IntelligenceGroundingSourceDto>>(item.GroundingJson) ?? [],
            output.EvidenceGaps,
            output.Proposals,
            item.Uncertainty,
            item.Classification,
            item.ContentHash,
            item.SourceCount,
            item.ActorId,
            item.CreatedAt,
            item.UpdatedAt,
            item.CompletedAt,
            item.RetainUntil,
            item.CorrelationId);
    }

    private static IntelligenceSearchPlanDto MapPlan(IntelligenceSearchPlan plan) =>
        new(
            plan.IntentCode,
            plan.SearchText,
            plan.ObjectTypes,
            plan.Statuses,
            plan.Severities,
            plan.MaxResults,
            plan.Fingerprint,
            true);

    private static IntelligenceResult Result(
        string code,
        string title,
        string summary,
        IReadOnlyList<IntelligenceFactDto> facts,
        IReadOnlyList<IntelligenceGroundingSourceDto> sources,
        IReadOnlyList<string> gaps,
        IReadOnlyList<IntelligenceProposalDto> proposals) =>
        new(
            [new(code, title, summary, facts)],
            sources,
            gaps,
            proposals,
            "confidential",
            DetermineUncertainty(sources));

    private static IntelligenceProposalDto Proposal(
        string code,
        string title,
        string rationale,
        string route) =>
        new(code, title, rationale, route, null, null, false);

    private static IntelligenceGroundingSourceDto ObjectSource(
        ManagedObject item,
        DateTimeOffset now) =>
        new(
            $"object-{item.Id:N}",
            "managedObject",
            $"object:{item.Id:D}",
            item.DisplayName,
            Freshness(item.FreshUntil, now),
            "confidential",
            item.CollectedAt);

    private static string RouteForObject(ManagedObject item)
    {
        if (item.ObjectType == "identity.user")
        {
            return $"/people/users/{item.Id:D}";
        }
        if (item.ObjectType == "identity.group")
        {
            return $"/people/groups/{item.Id:D}";
        }
        if (item.ObjectType == "exchange.mailbox")
        {
            return $"/mailboxes/{item.Id:D}";
        }
        if (item.ObjectType.StartsWith("azure.", StringComparison.Ordinal))
        {
            return $"/azure/{item.Id:D}";
        }
        if (item.ObjectType.StartsWith("device.", StringComparison.Ordinal))
        {
            return "/devices";
        }
        if (item.ObjectType.StartsWith("collaboration.", StringComparison.Ordinal))
        {
            return "/collaboration";
        }
        return "/search";
    }

    private static bool MatchesSearchType(string requested, string actual) =>
        requested == actual
        || (requested == "azure.resource" && actual.StartsWith("azure.", StringComparison.Ordinal))
        || (requested == "device.managed" && actual.StartsWith("device.", StringComparison.Ordinal));

    private static bool MatchesDiagnosticTarget(string requested, string actual) =>
        MatchesSearchType(requested, actual)
        || (requested == "collaboration.teamsUser"
            && actual.StartsWith("collaboration.", StringComparison.Ordinal));

    private static IReadOnlyList<string> ScenarioCapabilities(string scenarioCode) =>
        scenarioCode switch
        {
            "mail" => [McopConstants.MailboxReadCapability],
            "license" => [McopConstants.LicenseReadCapability],
            "device-compliance" => [McopConstants.DeviceComplianceReadCapability],
            "teams-calling" => [McopConstants.TeamsReadCapability],
            "azure-unreachable" => [McopConstants.AzureResourceReadCapability],
            _ => ["user.read"]
        };

    private static IReadOnlyList<string> IntelligenceCapabilityCodes() =>
    [
        McopConstants.IntelligenceSearchCapability,
        McopConstants.IntelligenceSummaryCapability,
        McopConstants.IntelligenceDiagnosticsCapability,
        McopConstants.IntelligenceReportCapability
    ];

    private static string CapabilityForKind(string kind) =>
        kind switch
        {
            "search" => McopConstants.IntelligenceSearchCapability,
            "summary" => McopConstants.IntelligenceSummaryCapability,
            "diagnostic" => McopConstants.IntelligenceDiagnosticsCapability,
            "report" => McopConstants.IntelligenceReportCapability,
            _ => McopConstants.IntelligenceSearchCapability
        };

    private static int RequireWindow(int value)
    {
        if (value is < 1 or > 90)
        {
            throw Problem(
                400,
                "intelligence.windowInvalid",
                "Rapportvenster ongeldig",
                "Kies een venster van 1 tot en met 90 dagen.");
        }
        return value;
    }

    private static string NormalizeEnum(
        string? value,
        IReadOnlyCollection<string> allowed,
        string field)
    {
        var normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!allowed.Contains(normalized))
        {
            throw Problem(
                400,
                $"intelligence.{field}Invalid",
                "Waarde niet toegestaan",
                $"{field} moet een expliciet allowlisted waarde bevatten.");
        }
        return normalized;
    }

    private static string DetermineUncertainty(
        IReadOnlyCollection<IntelligenceGroundingSourceDto> sources)
    {
        if (sources.Count == 0)
        {
            return "high";
        }
        return sources.Any(item => item.Freshness is "stale" or "notConfigured" or "unavailable")
            ? "medium"
            : "low";
    }

    private static string Freshness(DateTimeOffset freshUntil, DateTimeOffset now) =>
        freshUntil >= now ? "fresh" : "stale";

    private static string ProviderSeverity(string? status) =>
        status switch
        {
            "connected" => "low",
            "degraded" => "medium",
            _ => "high"
        };

    private static string? TargetSeverity(ManagedObject item)
    {
        if (!item.AccountEnabled || item.Health is "critical" or "unhealthy")
        {
            return "high";
        }
        if (item.FreshUntil < DateTimeOffset.UtcNow || item.Health is "warning" or "degraded")
        {
            return "medium";
        }
        return item.Risk;
    }

    private static bool Contains(string? value, string searchText) =>
        value?.Contains(searchText, StringComparison.OrdinalIgnoreCase) == true;

    private static bool FixedEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length
            && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, JsonOptions);

    private static T? Deserialize<T>(string value)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(value, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static McopProblemException Problem(
        int status,
        string code,
        string title,
        string detail) =>
        new(status, code, title, detail);

    private sealed record DiagnosticDefinition(
        string DisplayName,
        string Purpose,
        string TargetType,
        IReadOnlyList<string> CheckCodes);

    private sealed record ReportTemplate(
        string DisplayName,
        IReadOnlyList<string> Audiences,
        string Classification,
        IReadOnlyList<string> SourceTypes);

    private sealed record IntelligenceResult(
        IReadOnlyList<IntelligenceSectionDto> Sections,
        IReadOnlyList<IntelligenceGroundingSourceDto> Sources,
        IReadOnlyList<string> EvidenceGaps,
        IReadOnlyList<IntelligenceProposalDto> Proposals,
        string Classification,
        string Uncertainty);

    private sealed record StoredOutput(
        IntelligenceSearchPlanDto? SearchPlan,
        IReadOnlyList<IntelligenceSectionDto> Sections,
        IReadOnlyList<string> EvidenceGaps,
        IReadOnlyList<IntelligenceProposalDto> Proposals);

    private sealed record RequestScope(ActorContext Actor, SessionData Session)
    {
        public Tenant Tenant => Session.Tenant;
        public Guid TenantId => Session.Tenant.Id;
    }
}
