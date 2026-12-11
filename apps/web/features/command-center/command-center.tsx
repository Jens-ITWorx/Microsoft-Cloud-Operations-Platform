"use client";

import { useQuery } from "@tanstack/react-query";
import { Activity, ArrowRight, Bell, Clock3, CloudCog, ListChecks, ShieldAlert, ShieldCheck } from "lucide-react";
import Link from "next/link";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { MetricCard } from "@/components/ui/metric-card";
import { FindingCard } from "@/components/ui/operational-cards";
import { PageHeader } from "@/components/ui/page-header";
import { StatePanel } from "@/components/ui/state-panel";
import { StatusBadge } from "@/components/ui/status-badge";
import { DistributionBar } from "@/components/ui/visual-metrics";
import { ApiError, apiFetch, type FindingCollection, type OperationsOverview, type OperationsPlatformSnapshot, type ProviderHealth, type SessionContext, type TenancyOverview } from "@/lib/api/client";
import { providerDisplayName, providerStatusLabel, providerStatusTone, summarizeProviders } from "@/lib/provider-health";
import { InlineLoading } from "@/components/ui/loading-indicators";

export function CommandCenter() {
  const session = useQuery({ queryKey: ["session"], queryFn: ({ signal }) => apiFetch<SessionContext>("/api/v1/session", { signal }) });
  const tenancy = useQuery({ queryKey: ["tenancy", "shell"], queryFn: ({ signal }) => apiFetch<TenancyOverview>("/api/v1/tenancy", { signal }) });
  const providers = useQuery({ queryKey: ["providers", "command-center"], queryFn: ({ signal }) => apiFetch<ProviderHealth[]>("/api/v1/providers", { signal }), refetchInterval: 30_000 });
  const operations = useQuery({ queryKey: ["operations", "overview"], queryFn: ({ signal }) => apiFetch<OperationsOverview>("/api/v1/operations/overview", { signal }), refetchInterval: 15_000 });
  const activeTenant = tenancy.data?.tenants.find((tenant) => tenant.active);
  const hasOperationsPlatformRole = session.data?.roles.some((role) => role === "Cloud Administrator" || role === "Platform Administrator");
  const operationsPlatformAllowed = activeTenant && hasOperationsPlatformRole !== undefined
    ? hasOperationsPlatformRole && activeTenant.domainScopes.includes("configuration") && activeTenant.actionScopes.includes("read")
    : undefined;
  const platform = useQuery({ queryKey: ["operations-platform"], queryFn: ({ signal }) => apiFetch<OperationsPlatformSnapshot>("/api/v1/operations/platform", { signal }), enabled: operationsPlatformAllowed === true, refetchInterval: 30_000 });
  const findings = useQuery({ queryKey: ["findings", "command-center"], queryFn: ({ signal }) => apiFetch<FindingCollection>("/api/v1/findings?pageSize=20", { signal }) });
  const firstError = [session.error, tenancy.error, providers.error, operations.error, platform.error, findings.error].find((error): error is ApiError => error instanceof ApiError);
  const visibleProviders = session.data?.demo ? providers.data?.filter((provider) => provider.provider === "mock") : providers.data;
  const providerSummary = summarizeProviders(visibleProviders);
  const providerIssues = providerSummary.issues;
  const openTasks = platform.data?.tasks.filter((task) => task.status === "open" || task.status === "inProgress") ?? [];
  const approvals = platform.data?.approvals.filter((approval) => approval.status === "pending") ?? [];
  const activeFindings = findings.data?.items.filter((finding) => finding.status !== "resolved") ?? [];
  const highFindings = activeFindings.filter((finding) => finding.severity === "critical" || finding.severity === "high");
  const workersHealthy = operations.data?.workers.filter((worker) => worker.status === "healthy").length ?? 0;
  const workerTotal = operations.data?.workers.length ?? 0;
  const failedJobs = Object.entries(operations.data?.jobCounts ?? {}).reduce((total, [status, count]) =>
    /fail|dead|manual|unknown/i.test(status) ? total + count : total, 0);
  const activeJobs = Object.entries(operations.data?.jobCounts ?? {}).reduce((total, [status, count]) =>
    /queue|running|leased|pending/i.test(status) ? total + count : total, 0);

  return (
    <div className="space-y-6">
      <PageHeader
        eyebrow="Command Center"
        title="Zie wat aandacht vraagt en handel gecontroleerd"
        description={activeTenant?.displayName}
        metadata={<><span>{session.data ? session.data.demo ? "Demogegevens" : "Actieve tenant" : "Tenantcontext laden…"}</span>{operations.data ? <span className="inline-flex items-center gap-1.5 tabular-nums"><Clock3 size={13} aria-hidden="true" />Bijgewerkt {new Date(operations.data.generatedAt).toLocaleTimeString("nl-BE")}</span> : <span>Actualiteit wordt gecontroleerd…</span>}</>}
        actions={<Link className="inline-flex h-10 items-center gap-2 rounded-control border bg-surface px-4 text-sm font-semibold hover:border-brand/40 hover:bg-surface-raised" href="/audit"><ShieldCheck size={16} aria-hidden="true" />Audit openen</Link>}
      />

      {firstError ? <ProblemPanel problem={firstError.problem} actionLabel="Overzicht opnieuw laden" onAction={() => void Promise.all([session.refetch(), tenancy.refetch(), providers.refetch(), operations.refetch(), operationsPlatformAllowed ? platform.refetch() : Promise.resolve(), findings.refetch()])} /> : null}
      {providers.data && providerIssues.length > 0 ? (
        <StatePanel
          action={<Link className="inline-flex h-9 items-center rounded-control border bg-surface px-3 text-xs font-semibold hover:bg-surface-raised" href="/settings/providers">Diagnose openen</Link>}
          compact
          description={`${providerIssues.map((provider) => providerDisplayName(provider.provider, session.data?.demo)).join(", ")} ${providerIssues.length === 1 ? "is" : "zijn"} niet volledig gezond. Cached reads en onafhankelijke providers blijven beschikbaar.`}
          kind="partial"
          title="Providercontext vraagt aandacht"
        />
      ) : null}

      <section aria-label="Operationele kerncijfers" className="grid grid-cols-2 gap-2.5 sm:gap-3 xl:grid-cols-4">
        <MetricCard detail={providers.data ? `${providerSummary.connected.length}/${providerSummary.active.length} actieve verbindingen gezond · ${providerSummary.inactive.length} bewust niet gekoppeld` : "Providercontext wordt gecontroleerd"} icon={CloudCog} label={session.data?.demo ? "Demoprovider" : "Providerverbindingen"} tone={!providers.data || !providerSummary.active.length ? "neutral" : providerIssues.length ? "warning" : "success"} value={providers.data ? `${providerSummary.connected.length}/${providerSummary.active.length}` : "—"} />
        <MetricCard detail={platform.data ? "Persoonlijke en operationele opvolging" : operationsPlatformAllowed === false ? "Buiten de actieve tenantgrant of platformrol" : "Taken worden geladen"} icon={ListChecks} label="Open taken" tone={!platform.data ? "neutral" : openTasks.length ? "brand" : "success"} value={platform.data ? openTasks.length : operationsPlatformAllowed === false ? "n.v.t." : "—"} />
        <MetricCard detail={platform.data ? "Expliciete separation-of-duties-beslissingen" : operationsPlatformAllowed === false ? "Buiten de actieve tenantgrant of platformrol" : "Approvals worden geladen"} icon={Bell} label="Wacht op approval" tone={!platform.data ? "neutral" : approvals.length ? "warning" : "success"} value={platform.data ? approvals.length : operationsPlatformAllowed === false ? "n.v.t." : "—"} />
        <MetricCard detail={operations.data ? `${workersHealthy}/${workerTotal} uitvoeringsprocessen gezond` : "Integriteitsbewijs wordt gecontroleerd"} icon={Activity} label="Auditintegriteit" tone={!operations.data ? "neutral" : operations.data.auditIntegrity.status === "healthy" ? "success" : operations.data.auditIntegrity.status === "critical" ? "danger" : "neutral"} value={operations.data ? operations.data.auditIntegrity.status === "healthy" ? "Gezond" : operations.data.auditIntegrity.status : "—"} />
      </section>

      <div className="grid items-start gap-4 xl:grid-cols-[minmax(0,1.4fr)_minmax(0,1fr)]">
        <div className="grid gap-4">
          <Card>
            <CardHeader icon={<Activity aria-hidden="true" />} title="Uitvoeringswachtrij" />
            <CardContent>
              <dl className="grid grid-cols-2 divide-x rounded-control border bg-surface-raised py-4">
                <div className="px-4"><dt className="text-xs font-medium text-muted">Opvolging nodig</dt><dd className={`mt-1 text-2xl font-semibold tabular-nums ${failedJobs ? "text-danger" : ""}`}>{operations.data ? failedJobs : "—"}</dd></div>
                <div className="px-4"><dt className="text-xs font-medium text-muted">Actieve jobs</dt><dd className="mt-1 text-2xl font-semibold tabular-nums">{operations.data ? activeJobs : "—"}</dd></div>
              </dl>
              <Link className="mt-3 inline-flex items-center gap-1.5 text-sm font-semibold text-brand hover:underline" href="/operations/jobs">Jobs bekijken <ArrowRight size={15} aria-hidden="true" /></Link>
            </CardContent>
          </Card>
          <Card>
            <CardHeader icon={<ShieldAlert aria-hidden="true" />} title="Aandacht vereist" description="Hoog of kritiek risico in de geladen bevindingen." />
            <div className="divide-y">
              {highFindings.slice(0, 4).map((finding) => (
                <FindingCard key={finding.id} title={finding.title} severity={finding.severity} code={finding.ruleCode} detail={<>Laatst gezien {new Date(finding.lastDetected).toLocaleString("nl-BE")}</>} action={<Link aria-label={`Open finding ${finding.title}`} className="inline-flex items-center gap-1 text-xs font-bold text-brand hover:underline" href={`/security/findings/${finding.id}`}>Onderzoeken <ArrowRight size={14} aria-hidden="true" /></Link>} />
              ))}
              {findings.data && highFindings.length === 0 ? <CardContent><div className="flex items-center gap-3 text-sm text-muted">De geladen bevindingen bevatten geen actief hoog of kritiek risico.</div></CardContent> : null}
              {!findings.data && !findings.error ? <CardContent><p className="text-sm text-muted" role="status">Bevindingen controleren…</p></CardContent> : null}
            </div>
            <div className="border-t px-5 py-3"><Link className="text-xs font-bold text-brand hover:underline" href="/security/findings">Alle bevindingen bekijken</Link></div>
          </Card>
        </div>
        <Card>
          <CardHeader icon={<CloudCog aria-hidden="true" />} title="Providerstatus" description="Verbindingen voor deze tenant." />
          <CardContent className="space-y-3">
            {visibleProviders ? <DistributionBar
              label="Providerhealthmix"
              segments={[
                { label: "Verbonden", value: visibleProviders.filter((provider) => provider.status === "connected").length, tone: "success" },
                { label: "Aandacht", value: visibleProviders.filter((provider) => ["degraded", "connecting", "reauthenticationRequired"].includes(provider.status)).length, tone: "warning" },
                { label: "Onbeschikbaar", value: visibleProviders.filter((provider) => ["unavailable", "incompatible"].includes(provider.status)).length, tone: "danger" },
                { label: "Niet gekoppeld", value: visibleProviders.filter((provider) => !["connected", "degraded", "connecting", "reauthenticationRequired", "unavailable", "incompatible"].includes(provider.status)).length, tone: "neutral" },
              ]}
            /> : null}
            {visibleProviders?.map((provider) => <div className="flex items-center justify-between gap-3" key={provider.provider}><span className="text-sm font-medium">{providerDisplayName(provider.provider, session.data?.demo)}</span><StatusBadge system="health" tone={providerStatusTone(provider.status)}>{providerStatusLabel(provider.status)}</StatusBadge></div>)}
            {!visibleProviders && !providers.error ? <InlineLoading label="Providers laden…" /> : null}
            <Link className="mt-4 inline-flex items-center gap-1 text-xs font-bold text-brand hover:underline" href="/settings/providers">Verbindingsdetails <ArrowRight size={14} aria-hidden="true" /></Link>
          </CardContent>
        </Card>
      </div>
    </div>
  );
}
