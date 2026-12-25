"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowRight, CircleAlert, Diamond, Minus, RefreshCw, ScanSearch, Search, X } from "lucide-react";
import Link from "next/link";
import { useSearchParams } from "next/navigation";
import { Suspense, useEffect, useRef, useState } from "react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { InlineLoading } from "@/components/ui/loading-indicators";
import { JobProgress } from "@/components/ui/operational-cards";
import { PageHeader } from "@/components/ui/page-header";
import { EmptyState } from "@/components/ui/system-states";
import {
  ApiError,
  apiFetch,
  type Finding,
  type FindingCollection,
  type HealthScanRequest,
  type ProviderHealth,
  type SessionContext,
  type WorkflowRun,
} from "@/lib/api/client";
import { providerDisplayName, providerStatusLabel, providerStatusTone } from "@/lib/provider-health";

const pageSize = 200;
const terminalStatuses = new Set(["succeeded", "failed", "partiallySucceeded", "cancelled", "blocked", "expired", "stale", "needsManualIntervention"]);
const severities: Record<string, string> = { critical: "Kritiek", high: "Hoog", medium: "Middel", low: "Laag" };
const statuses: Record<string, string> = {
  open: "Open", new: "Nieuw", assigned: "Toegewezen", inProgress: "In behandeling",
  exception: "Uitzondering", unableToVerify: "Niet verifieerbaar", reopened: "Heropend", resolved: "Opgelost",
};
const micro = "text-[11px] font-medium uppercase tracking-[0.14em] text-muted";
const formatter = new Intl.DateTimeFormat("nl-BE", { dateStyle: "medium", timeStyle: "short" });

function healthDimension(finding: Finding): string {
  if (finding.ruleCode.startsWith("FND-IDENTITY-") || finding.ruleCode.startsWith("FND-GROUP-")) return "Identity";
  if (finding.ruleCode.startsWith("FND-LIC-")) return "Licensing";
  if (finding.ruleCode.startsWith("FND-MBX-")) return "Exchange";
  if (finding.ruleCode.startsWith("FND-AZ-")) return "Azure";
  return "Platform";
}

function useFindings(status: string, severity = "", enabled = true) {
  const query = new URLSearchParams({ pageSize: String(pageSize) });
  if (status) query.set("status", status);
  if (severity) query.set("severity", severity);
  return useQuery({
    queryKey: ["findings", severity, status],
    queryFn: ({ signal }) => apiFetch<FindingCollection>(`/api/v1/findings?${query}`, { signal }),
    enabled,
    refetchInterval: 30_000,
  });
}

function FindingInspector({ item, overdue, onClose }: { item: Finding; overdue: boolean; onClose: () => void }) {
  const dates = [
    ["Eerst gezien", item.firstDetected],
    ["Laatst gezien", item.lastDetected],
    [overdue ? "Termijn verstreken" : "Uiterste datum", item.dueAt],
  ];
  return (
    <aside id="finding-inspector" aria-label="Inspectie" className="relative min-w-0 scroll-mt-36 border-t border-l bg-surface-subtle px-4 pb-4 [overflow-wrap:anywhere] before:absolute before:inset-x-0 before:top-0 before:h-px before:bg-linear-to-r before:from-brand before:to-transparent">
      <div className="flex items-center justify-between gap-2">
        <h2 className={micro}><span className="mr-2 text-brand">02 /</span>Inspectie</h2>
        <Button type="button" size="icon" variant="ghost" aria-label="Sluit inspectie" onClick={onClose}><X size={16} aria-hidden="true" /></Button>
      </div>
      <div aria-live="polite">
        <h3 className="mb-2 text-xl leading-snug tracking-tight">{item.title}</h3>
        <p className="text-xs text-muted">{statuses[item.status] ?? item.status} · {item.targetType} · {severities[item.severity] ?? item.severity}</p>
        <p className={`${micro} mt-5 mb-1`}>Aanbevolen actie</p>
        <p className="text-sm leading-6">{item.recommendation || "Bekijk de onderliggende feiten voordat je een actie kiest."}</p>
        <dl className="mt-3 text-xs">
          {dates.map(([label, date]) => (
            <div className="flex flex-wrap justify-between gap-1 border-b py-2" key={label}>
              <dt className={date === item.dueAt && overdue ? "text-danger" : "text-muted"}>{label}</dt>
              <dd><time dateTime={date}>{formatter.format(new Date(date))}</time></dd>
            </div>
          ))}
        </dl>
      </div>
      <details className="mt-2 text-xs text-muted">
        <summary className="cursor-pointer py-2 text-ink">Bron en regel</summary>
        <p className="font-mono">{item.ruleCode} · v{item.ruleVersion}</p>
        <p>{typeof item.evidence.source === "string" ? item.evidence.source : "Bron niet opgegeven"}</p>
      </details>
      <Link href={`/security/findings/${item.id}`} className="mt-3 inline-flex items-center gap-2 text-sm text-brand hover:underline">Bewijs en opvolging <ArrowRight size={15} aria-hidden="true" /></Link>
    </aside>
  );
}

function FindingWorkspace({ items, now }: { items: Finding[]; now: number | null }) {
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [closed, setClosed] = useState(false);
  const workspace = useRef<HTMLDivElement>(null);
  const selected = closed ? undefined : items.find((item) => item.id === selectedId) ?? items[0];
  const overdue = (item: Finding) => item.status !== "resolved" && now !== null && Date.parse(item.dueAt) < now;

  function closeInspector() {
    workspace.current?.querySelector<HTMLButtonElement>('button[aria-expanded="true"]')?.focus();
    setClosed(true);
  }

  function inspect(item: Finding) {
    setSelectedId(item.id);
    setClosed(false);
    if (window.matchMedia("(max-width: 1023px)").matches) {
      requestAnimationFrame(() => {
        const panel = workspace.current?.querySelector("#finding-inspector");
        panel?.querySelector("button")?.focus({ preventScroll: true });
        panel?.scrollIntoView({ block: "start" });
      });
    }
  }

  return (
    <div
      ref={workspace}
      className={`grid min-w-0 items-start gap-5 ${selected ? "lg:grid-cols-[minmax(0,1.8fr)_minmax(295px,1fr)]" : ""}`}
      onKeyDown={(event) => {
        if (event.key === "Escape" && selected) {
          event.stopPropagation();
          closeInspector();
        }
      }}
    >
      <div className="min-w-0">
        <div className="max-h-[max(21rem,56vh)] overflow-auto overscroll-contain">
          <table className="w-full table-fixed border-collapse text-left text-sm">
            <caption className="sr-only">Bevindingen in de huidige selectie</caption>
            <thead className={`sticky top-0 z-[1] bg-canvas ${micro}`}>
              <tr className="border-b">
                <th scope="col" className="py-3 text-left font-medium"><span className="mr-2 text-brand">01 /</span>Werkvoorraad</th>
                <th scope="col" className="w-16 text-right font-medium">Ernst</th>
                <th scope="col" className="w-11"><span className="sr-only">Details</span></th>
              </tr>
            </thead>
            <tbody className="divide-y border-b">
              {items.map((item) => {
                const chosen = selected?.id === item.id;
                const urgent = item.severity === "high" || item.severity === "critical";
                const Mark = urgent ? CircleAlert : item.severity === "medium" ? Diamond : Minus;
                const color = urgent && item.status !== "resolved" ? "text-danger" : "text-muted";
                return (
                  <tr key={item.id} className={`group relative hover:bg-surface-raised ${chosen ? "bg-linear-to-r from-brand/10 to-brand/[0.02] shadow-[inset_2px_0_var(--brand)]" : ""}`}>
                    <th scope="row" className="text-left font-normal">
                      <button
                        type="button"
                        aria-expanded={chosen}
                        aria-controls={chosen ? "finding-inspector" : undefined}
                        onClick={() => inspect(item)}
                        className="flex w-full items-center gap-2 py-2.5 pr-1 pl-2 text-left text-sm! font-normal! tracking-normal normal-case [overflow-wrap:anywhere] after:absolute after:inset-0 sm:gap-3 sm:pl-3"
                      >
                        <Mark className={`shrink-0 ${color}`} size={14} aria-hidden="true" />
                        <span>
                          <span className="block leading-5">{item.title}</span>
                          <span className="text-xs text-muted">
                            {statuses[item.status] ?? item.status}
                            {item.status === "unableToVerify" ? <span className="sr-only"> (unableToVerify)</span> : null}
                            {overdue(item) ? <span className="text-danger"> · Te laat</span> : null}
                            <span className="ml-2 hidden font-mono text-[11px] sm:inline">{item.ruleCode}</span>
                          </span>
                        </span>
                      </button>
                    </th>
                    <td className={`text-right text-xs ${color}`}>{severities[item.severity] ?? item.severity}</td>
                    <td>
                      <Link className="relative flex size-11 items-center justify-center text-brand hover:bg-brand/10" aria-label={`Open ${item.title}`} href={`/security/findings/${item.id}`}>
                        <ArrowRight size={16} aria-hidden="true" />
                      </Link>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      </div>
      {selected ? <FindingInspector key={selected.id} item={selected} overdue={overdue(selected)} onClose={closeInspector} /> : null}
    </div>
  );
}

export function FindingList() {
  return <Suspense fallback={<InlineLoading label="Bevindingen laden…" />}><FindingView /></Suspense>;
}

function FindingView() {
  const queryClient = useQueryClient();
  const searchParams = useSearchParams();
  const severity = searchParams.get("severity") ?? "";
  const status = searchParams.get("status") ?? "";
  const [text, setText] = useState("");
  const [runId, setRunId] = useState<string | null>(null);
  const [currentTime, setCurrentTime] = useState<number | null>(null);

  function filter(nextSeverity: string, nextStatus: string) {
    const params = new URLSearchParams(searchParams.toString());
    if (nextStatus) params.set("status", nextStatus);
    else params.delete("status");
    if (nextSeverity) params.set("severity", nextSeverity);
    else params.delete("severity");
    window.history.replaceState(null, "", params.size ? `?${params}` : window.location.pathname);
  }

  const all = useFindings(status);
  // ListAsync caps the response without a next cursor or unfiltered total.
  // Ask the server for a narrower set when a lens could be missing entries.
  const capped = all.data?.items.length === pageSize;
  const serverLens = Boolean(capped && severity);
  const filtered = useFindings(status, severity, serverLens);
  const findings = serverLens ? filtered : all;
  const session = useQuery({
    queryKey: ["session"],
    queryFn: ({ signal }) => apiFetch<SessionContext>("/api/v1/session", { signal }),
  });
  const providers = useQuery({
    queryKey: ["providers"],
    queryFn: ({ signal }) => apiFetch<ProviderHealth[]>("/api/v1/providers", { signal }),
    refetchInterval: 30_000,
  });
  const run = useQuery({
    queryKey: ["health-scan", runId],
    queryFn: ({ signal }) => apiFetch<WorkflowRun>(`/api/v1/workflow-runs/${runId}`, { signal }),
    enabled: runId !== null,
    refetchInterval: (query) => query.state.error || terminalStatuses.has(query.state.data?.status ?? "") ? false : 1_000,
  });
  const startScan = useMutation({
    mutationFn: (request: HealthScanRequest) => apiFetch<WorkflowRun>("/api/v1/health-scans", {
      method: "POST",
      headers: { "Idempotency-Key": `health-ui-${crypto.randomUUID()}` },
      body: JSON.stringify(request),
    }),
    onSuccess: (created) => {
      queryClient.setQueryData(["health-scan", created.id], created);
      setRunId(created.id);
    },
  });
  const runFinished = terminalStatuses.has(run.data?.status ?? "");
  const isDemo = session.data?.demo === true;
  useEffect(() => {
    if (runFinished) {
      for (const key of ["findings", "finding", "operations", "workflow-runs", "audit"]) {
        void queryClient.invalidateQueries({ queryKey: [key] });
      }
    }
  }, [queryClient, runFinished, runId]);
  useEffect(() => {
    const refreshClock = () => setCurrentTime(Date.now());
    refreshClock();
    const interval = window.setInterval(refreshClock, 60_000);
    return () => window.clearInterval(interval);
  }, []);

  const term = text.trim().toLocaleLowerCase("nl-BE");
  const matches = (findings.data?.items ?? []).filter((item) =>
    !term || [item.title, item.ruleCode].some((value) => value.toLocaleLowerCase("nl-BE").includes(term))
  );
  const items = matches.filter((item) => !severity || item.severity === severity);
  const active = items.filter((item) => item.status !== "resolved");
  const unable = active.filter((item) => item.status === "unableToVerify").length;
  const overdue = currentTime === null ? null : active.filter((item) => Date.parse(item.dueAt) < currentTime).length;
  const visibleProviders = providers.data?.filter((item) => !isDemo || item.provider === "mock");
  const hasFilters = Boolean(term || status || severity);
  const error = [findings.error, providers.error, session.error, run.error, startScan.error]
    .find((value): value is ApiError => value instanceof ApiError);

  return (
    <div className="space-y-4">
      <PageHeader
        eyebrow="Security & Governance"
        title="Bevindingen"
        description={isDemo
          ? "Demogegevens in alleen-lezen. Nieuwe scans zijn beschikbaar in je eigen tenant."
          : "De scan voert geen remediation of Microsoft-write uit."}
        actions={<>
          <Button type="button" variant="ghost" size="icon" aria-label="Bevindingen vernieuwen" loading={findings.isFetching} onClick={() => void queryClient.invalidateQueries({ queryKey: ["findings"] })}>
            <RefreshCw size={16} aria-hidden="true" />
          </Button>
          <Button
            onClick={() => startScan.mutate({
              scope: ["identity", "groups", "licensing", "exchange", "azure", "platform"],
              forceRefresh: false,
            })}
            loading={startScan.isPending || Boolean(runId && !runFinished && !run.isError)}
            disabled={!session.data || isDemo || run.isError}
          >
            <ScanSearch size={17} aria-hidden="true" /> Start healthscan
          </Button>
        </>}
      />
      {error ? <ProblemPanel problem={error.problem} actionLabel="Opnieuw laden" onAction={() => {
        if (startScan.isError) startScan.reset();
        if (session.isError) void session.refetch();
        if (providers.isError) void providers.refetch();
        if (run.isError) void run.refetch();
        void findings.refetch();
      }} /> : null}
      {run.data ? (
        <JobProgress
          label="Healthscan"
          status={run.data.status}
          current={run.data.steps.filter((step) => ["succeeded", "skipped"].includes(step.status)).length}
          total={run.data.steps.length}
          detail={<Link className="text-brand hover:underline" href={`/operations/workflows/${run.data.id}`}>Technisch rapport</Link>}
        />
      ) : null}

      <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 border-b pb-2 lg:pb-0">
        <div className="flex flex-wrap gap-x-4" role="group" aria-label="Ernst">
          {Object.entries({ "": "Alle", ...severities }).map(([key, label]) => (
            <button
              type="button"
              className="flex min-h-11 items-center gap-1.5 border-b-2 border-transparent text-sm text-muted hover:text-ink aria-pressed:border-brand aria-pressed:text-brand"
              key={key}
              aria-pressed={severity === key}
              onClick={() => filter(key, status)}
            >
              {label}
              {!capped && findings.data ? <span className="text-xs tabular-nums">{matches.filter((item) => !key || item.severity === key).length}</span> : null}
            </button>
          ))}
        </div>
        <div className="flex min-w-0 flex-wrap items-center gap-2">
          <label className="flex min-w-0 flex-1 items-center gap-2 text-muted">
            <Search size={15} className="shrink-0" aria-hidden="true" />
            <input
              type="search"
              className="h-10 w-48 min-w-0 bg-transparent text-sm text-ink"
              aria-label="Doorzoek geladen titels en regelcodes"
              placeholder="Zoek op titel of regelcode"
              value={text}
              onChange={(event) => setText(event.target.value)}
            />
          </label>
          <select aria-label="Status" value={status} onChange={(event) => filter(severity, event.target.value)} className="h-9 max-w-full rounded-control border bg-surface px-2 text-sm text-ink">
            <option value="">Alle statussen</option>
            {Object.entries(statuses).map(([key, label]) => <option key={key} value={key}>{label}</option>)}
          </select>
        </div>
      </div>
      {findings.isPending ? <InlineLoading label="Bevindingen laden…" /> : null}
      {findings.data ? (
        <>
          <div className="flex flex-wrap items-center justify-between gap-2 text-xs text-muted">
            <span role="status">{items.length} van {findings.data.items.length} geladen bevindingen · {active.length} actief{capped ? " · Maximaal 200 per serverfilter" : ""}</span>
            {hasFilters ? <button type="button" className="text-brand hover:underline" onClick={() => { setText(""); filter("", ""); }}>Wis filters</button> : null}
          </div>
          {items.length > 0 ? <FindingWorkspace items={items} now={currentTime} /> : (
            <EmptyState
              compact
              title={hasFilters ? "Geen bevindingen voor deze selectie" : "Geen bevindingen beschikbaar"}
              description={hasFilters ? "Wis de filters of zoek op een andere titel of regelcode." : "Controleer de providerdekking en de laatste scan. Een lege lijst garandeert geen volledige controle."}
            />
          )}

          <section aria-label="Healthsamenvatting" className="border-t pt-4 text-sm">
            <div className="flex flex-wrap items-baseline gap-x-6 gap-y-1">
              <h2 className={micro}><span className="mr-2 text-brand">03 /</span>Healthdimensies</h2>
              <p className="text-xs text-muted">Actieve selectie</p>
              <p className={overdue ? "text-danger" : "text-muted"}>SLA verlopen <span className="ml-1 tabular-nums">{overdue ?? "—"}</span></p>
              <p className={unable ? "text-warning" : "text-muted"}><span>UnableToVerify</span> <span className="ml-1 tabular-nums">{unable}</span></p>
            </div>
            <div className="mt-3 flex flex-wrap gap-x-5 gap-y-2 text-xs">
              {["Identity", "Licensing", "Exchange", "Azure", "Platform"].map((name) => {
                const scoped = active.filter((item) => healthDimension(item) === name);
                const critical = scoped.filter((item) => item.severity === "critical").length;
                const unknown = scoped.filter((item) => item.status === "unableToVerify").length;
                return (
                  <div key={name}>
                    <span className="text-muted">{name}</span> {scoped.length}
                    {critical > 0 ? <span className="text-danger"> · {critical} kritiek</span> : null}
                    {unknown > 0 ? <span className="text-warning"> · {unknown} niet verifieerbaar</span> : null}
                  </div>
                );
              })}
            </div>
          </section>
        </>
      ) : null}
      <section aria-label="Providerdekking" className="flex flex-wrap items-baseline gap-x-5 gap-y-2 border-t pt-4 text-xs text-muted">
        <h2 className={micro}>Providerdekking</h2>
        {providers.isPending ? <InlineLoading label="Providerstatus laden…" /> : null}
        {visibleProviders?.length === 0 ? <span>Geen zichtbare providers</span> : null}
        {visibleProviders?.map((provider) => {
          const tone = providerStatusTone(provider.status);
          return (
            <span key={provider.provider}>
              {providerDisplayName(provider.provider, isDemo)} · <span className={tone === "danger" || tone === "attention" ? "text-danger" : "text-ink"}>{providerStatusLabel(provider.status)}</span>
            </span>
          );
        })}
      </section>
    </div>
  );
}
