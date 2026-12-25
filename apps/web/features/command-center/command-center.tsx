"use client";
import { useQuery } from "@tanstack/react-query";
import { ArrowRight, Clock3, ShieldCheck } from "lucide-react";
import Link from "next/link";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { DistributionBar } from "@/components/ui/visual-metrics";
import { ApiError, apiFetch, type FindingCollection, type OperationsOverview, type OperationsPlatformSnapshot, type ProviderHealth, type SessionContext, type TenancyOverview } from "@/lib/api/client";
import { providerDisplayName, providerStatusLabel, providerStatusTone, summarizeProviders } from "@/lib/provider-health";
import { InlineLoading } from "@/components/ui/loading-indicators";

export function CommandCenter() {
  const session = useQuery({ queryKey: ["session"], queryFn: ({ signal }) => apiFetch<SessionContext>("/api/v1/session", { signal }) });
  const tenancy = useQuery({ queryKey: ["tenancy", "shell"], queryFn: ({ signal }) => apiFetch<TenancyOverview>("/api/v1/tenancy", { signal }) });
  const providers = useQuery({ queryKey: ["providers"], queryFn: ({ signal }) => apiFetch<ProviderHealth[]>("/api/v1/providers", { signal }), refetchInterval: 30_000 });
  const canReadJobs = session.data?.roles.some(role => ["Cloud Administrator", "Auditor", "Platform Administrator"].includes(role));
  const operations = useQuery({ enabled: canReadJobs === true, queryKey: ["operations", "overview"], queryFn: ({ signal }) => apiFetch<OperationsOverview>("/api/v1/operations/overview", { signal }), refetchInterval: 5_000 });
  const activeTenant = tenancy.data?.tenants.find((tenant) => tenant.active);
  const hasOperationsPlatformRole = session.data?.roles.some((role) => role === "Cloud Administrator" || role === "Platform Administrator");
  const operationsPlatformAllowed = activeTenant && hasOperationsPlatformRole !== undefined
    ? hasOperationsPlatformRole && activeTenant.domainScopes.includes("configuration") && activeTenant.actionScopes.includes("read")
    : undefined;
  const platform = useQuery({ queryKey: ["operations-platform"], queryFn: ({ signal }) => apiFetch<OperationsPlatformSnapshot>("/api/v1/operations/platform", { signal }), enabled: operationsPlatformAllowed === true, refetchInterval: 30_000 });
  const findings = useQuery({ queryKey: ["findings", "", ""], queryFn: ({ signal }) => apiFetch<FindingCollection>("/api/v1/findings?pageSize=200", { signal }), refetchInterval: 30_000 });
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

  const counts = operations.data?.jobCounts;
  const running = counts && (counts.running ?? 0) > 0;
  const recentRuns = operations.data?.latestWorkflowRuns.slice(0, 3) ?? [];
  const segments = [
    { label: "Verbonden", value: providerSummary.connected.length, tone: "success" },
    { label: "Aandacht", value: providerIssues.length, tone: "warning" },
    { label: "Niet gekoppeld", value: providerSummary.inactive.length, tone: "neutral" },
    { label: "Onbekend", value: providerSummary.active.length - providerSummary.connected.length - providerIssues.length, tone: "neutral" },
  ] as const;

  return (
    <div className="space-y-6" data-running={running}>
      <PageHeader
        eyebrow={activeTenant?.displayName}
        title="Command Center"
        actions={<Link className={action} href="/audit"><ShieldCheck size={16} aria-hidden="true" />Audit openen</Link>}
      />
      {firstError ? <ProblemPanel problem={firstError.problem} actionLabel="Overzicht opnieuw laden" onAction={() =>
        void Promise.all([session.refetch(), tenancy.refetch(), providers.refetch(), canReadJobs && operations.refetch(), operationsPlatformAllowed && platform.refetch(), findings.refetch()])} /> : null}
      <div className="grid items-start gap-5 lg:grid-cols-[minmax(0,1.55fr)_minmax(315px,1fr)]">
        <div className="grid gap-5">
          <Card>
            <CardHeader title="Aandacht vereist" />
            {findings.data ? (
              <>
                {highFindings.slice(0, 4).map(finding => (
                  <Link key={finding.id} className={row} href={`/security/findings/${finding.id}`}>
                    <StatusBadge system="risk" tone="danger">{finding.severity}</StatusBadge>
                    <span className="flex-1">{finding.title}</span>
                    <ArrowRight className="shrink-0 text-brand" size={15} aria-hidden="true" />
                  </Link>
                ))}
                {!highFindings.length ? <CardContent className="text-sm text-muted">Geen actieve bevinding met hoog of kritiek risico in deze selectie.</CardContent> : null}
                <div className="flex flex-wrap items-center justify-between gap-2 px-4 py-3 text-xs text-muted">
                  <span>{Math.min(4, highFindings.length)} van {highFindings.length} hoog of kritiek · {findings.data.items.length} geladen{findings.data.items.length === 200 ? " (limiet)" : ""}</span>
                  <Link className={action} href="/security/findings">Alle bevindingen <ArrowRight size={14} /></Link>
                </div>
              </>
            ) : <CardContent>{findings.error ? "Bevindingen niet beschikbaar" : "Bevindingen laden…"}</CardContent>}
          </Card>
          {canReadJobs ? <Card>
            <CardHeader title="Uitvoeringswachtrij" />
            {counts ? <>
              <div className="grid grid-cols-2 divide-x border-b sm:grid-cols-4">
                {queue.map(([status, name]) => (
                  <Link className="px-4 py-3 hover:bg-surface-raised" href={`/operations/jobs?status=${status}`} key={status}>
                    <span className="block text-xs text-muted">{name}</span>
                    <span className={`mt-1 flex items-center gap-2 text-xl font-[350] ${status === "failed" && counts[status] ? "text-danger" : ""}`}>
                      {counts[status] ?? 0}
                      {status === "running" && running ? <span className="operations-map__signal" aria-hidden="true" /> : null}
                    </span>
                  </Link>
                ))}
              </div>
              <div className="flex flex-wrap items-center justify-between gap-2 px-4 py-3 text-xs text-muted">
                <span>Acties, synchronisaties, workflows en exports</span>
                <Link className={action} href="/operations/jobs">Jobs bekijken <ArrowRight size={14} /></Link>
              </div>
              {recentRuns.length ? <div className="border-t">
                <h3 className="px-4 pt-3 text-xs uppercase tracking-widest text-muted">Recente workflows</h3>
                {recentRuns.map(run => <Link className={row} key={run.id} href={`/operations/workflows/${run.id}`}>
                  <span className="flex-1">{run.code}</span><StatusBadge tone={run.status === "failed" ? "danger" : "neutral"}>{run.status}</StatusBadge>
                  <span className="text-xs text-muted">{new Date(run.updatedAt).toLocaleString("nl-BE")}</span>
                </Link>)}
              </div> : null}
            </> : <CardContent>{operations.error ? "Uitvoering niet beschikbaar" : "Uitvoering laden…"}</CardContent>}
          </Card> : null}
          {operationsPlatformAllowed ? <Link className={row} href="/operations">
            <span className="flex-1">Taken en goedkeuringen</span>
            <span className="text-xs text-muted">{platform.data ? `${openTasks.length} open taken · ${approvals.length} in afwachting` : platform.error ? "Onbeschikbaar" : "Laden…"}</span>
            <ArrowRight className="text-brand" size={15} />
          </Link> : null}
        </div>
        <section aria-label="Operationele kerncijfers" className="grid gap-5">
          <Card>
            <CardHeader title="Providerstatus" />
            <CardContent className="provider-list grid gap-3">
              {visibleProviders?.length ? <>
                <DistributionBar label="Verbindingen" segments={segments.filter(segment => segment.value > 0)} />
                {visibleProviders.map(provider => <div key={provider.provider} className="provider-row flex flex-wrap items-center justify-between gap-2 border-t pt-2 text-sm">
                  {providerDisplayName(provider.provider, session.data?.demo)}
                  <StatusBadge system="health" tone={providerStatusTone(provider.status)}>{providerStatusLabel(provider.status)}</StatusBadge>
                </div>)}
                {providerIssues.length > 0 ? <p className="text-xs text-warning">Controleer de verbinding. Eerder opgehaalde gegevens kunnen verouderd zijn.</p> : null}
              </> : providers.error ? <p className="text-sm text-muted">Providerstatus onbekend</p> : visibleProviders ? <p>Geen zichtbare providers</p> : <InlineLoading label="Providers laden…" />}
              {session.data?.roles.includes("Platform Administrator") ? <Link className={action} href="/settings/providers">Verbindingsdetails <ArrowRight size={14} /></Link> : null}
            </CardContent>
          </Card>
          {operations.data ? <Card>
            <CardHeader title="Auditintegriteit" />
            <CardContent className="space-y-3 text-sm">
              <Link href="/audit" className="flex items-center justify-between gap-2">
                Controle van de auditketen
                <StatusBadge tone={operations.data.auditIntegrity.status === "healthy" ? "success" : operations.data.auditIntegrity.status === "critical" ? "danger" : "neutral"}>{operations.data.auditIntegrity.status}</StatusBadge>
              </Link>
              <p className="text-xs text-muted">{workerTotal ? `${workersHealthy}/${workerTotal} uitvoeringsprocessen gezond` : "Geen uitvoeringsprocessen geregistreerd"}</p>
              <p className="flex items-center gap-2 border-t pt-2 text-xs text-muted"><Clock3 size={13} aria-hidden="true" />Uitvoering bijgewerkt om {new Date(operations.data.generatedAt).toLocaleTimeString("nl-BE")}</p>
            </CardContent>
          </Card> : null}
        </section>
      </div>
    </div>
  );
}

const queue = [["queued", "In de rij"], ["running", "Bezig"], ["waiting", "Wachtend"], ["failed", "Mislukt"]] as const;
const action = "inline-flex min-h-8 items-center gap-2 text-sm text-brand hover:underline";
const row = "flex items-center gap-3 border-b px-4 py-3 text-sm hover:bg-surface-raised focus-visible:bg-surface-raised";
