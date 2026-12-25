"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Activity,
  Database,
  Download,
  History,
  PackageCheck,
  RefreshCw,
  Search,
  ShieldCheck,
  Workflow,
} from "lucide-react";
import Link from "next/link";
import { useSearchParams } from "next/navigation";
import { FormEvent, Suspense, useRef, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import {
  ApiError,
  apiDownload,
  apiFetch,
  type CorrelationTrace,
  type ExportDownloadToken,
  type ExportRecord,
  type OperationalJobCollection,
  type OperationsOverview,
} from "@/lib/api/client";
import { useSessionAccess } from "@/lib/session/use-session-access";
import { InlineLoading, PanelLoading } from "@/components/ui/loading-indicators";

const terminalExportStates = new Set(["ready", "failed", "expired", "deleted"]);
const sources = ["action", "inventory", "workflow", "export"];
const statuses = ["queued", "running", "waiting", "succeeded", "partiallySucceeded", "failed", "cancelled", "ready"];
const pageSize = 100;

function statusTone(status: string): "success" | "danger" | "neutral" {
  if (["succeeded", "completed", "healthy", "ready", "connected"].includes(status)) return "success";
  if (["failed", "critical", "offline", "expired", "partiallySucceeded", "degraded", "partial"].includes(status)) return "danger";
  return "neutral";
}

export function OperationsConsole() {
  return <Suspense fallback={<PanelLoading label="Operationele console laden…" />}><OperationsWorkspace /></Suspense>;
}

function OperationsWorkspace() {
  const queryClient = useQueryClient();
  const { isDemo } = useSessionAccess();
  const search = useSearchParams();
  const status = search.get("status") ?? "";
  const sourceType = search.get("sourceType") ?? "";
  const inspector = useRef<HTMLDivElement>(null);
  const trigger = useRef<HTMLButtonElement | null>(null);
  const [correlationDraft, setCorrelationDraft] = useState("");
  const [correlationId, setCorrelationId] = useState("");
  const [dataset, setDataset] = useState("audit");
  const [format, setFormat] = useState("json");
  const [purpose, setPurpose] = useState("");
  const [activeExportId, setActiveExportId] = useState<string | null>(null);
  const [downloadMessage, setDownloadMessage] = useState("");

  const overview = useQuery({
    queryKey: ["operations", "overview"],
    queryFn: ({ signal }) => apiFetch<OperationsOverview>("/api/v1/operations/overview", { signal }),
    refetchInterval: 5_000,
  });
  const operations = useQuery({
    queryKey: ["operations", "jobs", status, sourceType],
    queryFn: ({ signal }) => {
      const parameters = new URLSearchParams({ pageSize: String(pageSize) });
      if (status) parameters.set("status", status);
      if (sourceType) parameters.set("sourceType", sourceType);
      return apiFetch<OperationalJobCollection>(`/api/v1/operations/jobs?${parameters}`, { signal });
    },
    refetchInterval: 5_000,
  });
  const correlation = useQuery({
    queryKey: ["operations", "correlation", correlationId],
    queryFn: ({ signal }) => apiFetch<CorrelationTrace>(
      `/api/v1/operations/correlations/${encodeURIComponent(correlationId)}`,
      { signal },
    ),
    enabled: correlationId.length > 0,
    refetchInterval: ({ state }) => state.error ? false : 5_000,
  });
  const exportStatus = useQuery({
    queryKey: ["exports", activeExportId],
    queryFn: ({ signal }) => apiFetch<ExportRecord>(`/api/v1/exports/${activeExportId}`, { signal }),
    enabled: activeExportId !== null,
    refetchInterval: (query) => {
      const current = query.state.data as ExportRecord | undefined;
      return query.state.error || (current && terminalExportStates.has(current.status)) ? false : 500;
    },
  });

  const createExport = useMutation({
    mutationFn: () => apiFetch<ExportRecord>("/api/v1/exports", {
      method: "POST",
      headers: { "Idempotency-Key": crypto.randomUUID() },
      body: JSON.stringify({
        format,
        purpose,
        selection: { dataset },
      }),
    }),
    onSuccess: (record) => {
      setActiveExportId(record.id);
      setDownloadMessage("");
      void queryClient.invalidateQueries({ queryKey: ["operations"] });
    },
  });
  const createSupportBundle = useMutation({
    mutationFn: () => apiFetch<ExportRecord>("/api/v1/operations/support-bundles", {
      method: "POST",
      headers: { "Idempotency-Key": crypto.randomUUID() },
      body: JSON.stringify({ purpose }),
    }),
    onSuccess: (record) => {
      setActiveExportId(record.id);
      setDownloadMessage("");
      void queryClient.invalidateQueries({ queryKey: ["operations"] });
    },
  });
  const download = useMutation({
    mutationFn: async (record: ExportRecord) => {
      const grant = await apiFetch<ExportDownloadToken>(
        `/api/v1/exports/${record.id}/download-token`,
        { method: "POST" },
      );
      const file = await apiDownload(grant.downloadUrl, grant.downloadGrant);
      const objectUrl = URL.createObjectURL(file.blob);
      const anchor = document.createElement("a");
      anchor.href = objectUrl;
      anchor.download = file.fileName;
      anchor.click();
      URL.revokeObjectURL(objectUrl);
      return record;
    },
    onSuccess: (record) => {
      setDownloadMessage(`Export ${record.id.slice(0, 8)} is eenmalig gedownload.`);
    },
  });

  const errors = [
    overview.error,
    operations.error,
    correlation.error,
    createExport.error,
    createSupportBundle.error,
    exportStatus.error,
    download.error,
  ].filter((error): error is ApiError => error instanceof ApiError);

  function submitCorrelation(event: FormEvent) {
    event.preventDefault();
    const requested = correlationDraft.trim();
    trigger.current = null;
    if (requested === correlationId) void correlation.refetch();
    else setCorrelationId(requested);
  }

  function closeInspector() {
    setCorrelationId("");
    setCorrelationDraft("");
    trigger.current?.focus();
    trigger.current = null;
  }

  function updateFilters(nextStatus: string, nextSource: string) {
    const url = new URL(window.location.href);
    if (nextStatus) url.searchParams.set("status", nextStatus);
    else url.searchParams.delete("status");
    if (nextSource) url.searchParams.set("sourceType", nextSource);
    else url.searchParams.delete("sourceType");
    window.history.replaceState(null, "", url);
    setCorrelationId("");
    setCorrelationDraft("");
    trigger.current = null;
  }

  function submitExport(event: FormEvent) {
    event.preventDefault();
    if (isDemo) return;
    createExport.mutate();
  }

  return (
    <div className="space-y-7">
      <PageHeader eyebrow="Automation & Operations" title="Operationele console" description="Selecteer een uitvoering voor de bijbehorende audit en wijzigingen." actions={<Button
          variant="secondary"
          loading={overview.isLoading || operations.isLoading}
          onClick={() => {
            void queryClient.invalidateQueries({ queryKey: ["operations"] });
          }}
        >
          <RefreshCw size={16} aria-hidden="true" />Vernieuwen
        </Button>} />

      {isDemo ? <DemoReadOnlyNotice description="Jobs, workers en correlatietijdlijnen blijven zichtbaar; exports, supportbundels en downloads zijn uitgeschakeld." /> : null}

      {errors.map((error) => (
        <ProblemPanel key={`${error.problem.code}-${error.problem.detail}`} problem={error.problem} />
      ))}

      {overview.isLoading ? (
        <PanelLoading label="Operationele status laden…" />
      ) : null}

      {overview.data ? (
        <SummaryStrip label="Platformstatus" items={[
          { label: "Auditintegriteit", value: overview.data.auditIntegrity.status === "healthy" ? "Gezond" : overview.data.auditIntegrity.status, detail: overview.data.auditIntegrity.checkedCount ? `${overview.data.auditIntegrity.validCount}/${overview.data.auditIntegrity.checkedCount} events geldig` : "Geen events gecontroleerd", icon: Activity, tone: statusTone(overview.data.auditIntegrity.status), heading: true },
          { label: "Workers", value: overview.data.workers.length, detail: `${overview.data.workers.filter((worker) => worker.status === "healthy").length} gezond`, icon: PackageCheck, tone: !overview.data.workers.length ? "neutral" : overview.data.workers.every((worker) => worker.status === "healthy") ? "success" : "warning", heading: true },
          { label: "Syncstatus", value: overview.data.latestSyncRuns.length, detail: `${overview.data.latestSyncRuns.filter((run) => run.status === "succeeded").length} recente runs geslaagd`, icon: Database, tone: "brand", heading: true },
          { label: "Workflowhistory", value: overview.data.latestWorkflowRuns.length, detail: `${overview.data.latestWorkflowRuns.filter((run) => run.status === "waiting").length} recente runs wachtend`, icon: Workflow, tone: "neutral", heading: true },
        ]} />
      ) : null}

      <section className="grid items-start gap-5 lg:grid-cols-[minmax(0,1.6fr)_minmax(290px,0.9fr)]"
        onKeyDown={(event) => {
          if (event.key === "Escape" && correlationId) {
            event.preventDefault();
            closeInspector();
          }
        }}>
        <Card>
          <CardHeader icon={<History aria-hidden="true" />} title="Jobs en runs" description="Acties, synchronisaties, workflows en exports." />
          <CardContent className="space-y-4">
            <div className="flex flex-wrap gap-3">
              <label className="text-sm">
                <span className="mb-1 block font-medium">Status</span>
                <select value={status} onChange={(event) => updateFilters(event.target.value, sourceType)} className="h-10 max-w-full rounded-control border bg-surface px-3">
                  <option value="">Alle statussen</option>
                  {Array.from(new Set([...statuses, ...Object.keys(overview.data?.jobCounts ?? {}), status])).filter(Boolean).map((value) =>
                    <option key={value} value={value}>{value}</option>
                  )}
                </select>
              </label>
              <label className="text-sm">
                <span className="mb-1 block font-medium">Bron</span>
                <select value={sourceType} onChange={(event) => updateFilters(status, event.target.value)} className="h-10 max-w-full rounded-control border bg-surface px-3">
                  <option value="">Alle bronnen</option>
                  {Array.from(new Set([...sources, sourceType])).filter(Boolean).map((value) =>
                    <option key={value} value={value}>{value}</option>
                  )}
                </select>
              </label>
              {status || sourceType ? <Button variant="ghost" className="self-end" type="button" onClick={() => updateFilters("", "")}>Wis filters</Button> : null}
            </div>
            {operations.isLoading ? <InlineLoading label="Operations laden…" /> : null}
            {operations.data ? (
              <p className="text-xs tabular-nums text-muted" role="status">
                {operations.data.items.length} getoond · maximaal {pageSize} resultaten uit de laatste {pageSize} per bron
              </p>
            ) : null}
            {operations.data?.items.length === 0 ? (
              <p className="rounded-control bg-surface-raised p-4 text-sm text-muted">
                {status || sourceType ? "Geen recente uitvoeringen voor deze filters." : "Er zijn nog geen uitvoeringen."}
              </p>
            ) : null}
            <ul className="max-h-[55vh] divide-y overflow-y-auto">
              {operations.data?.items.map((operation) => (
                <li key={`${operation.sourceType}-${operation.id}`}>
                  <button type="button" aria-controls="job-inspector"
                    aria-pressed={operation.correlationId === correlationId}
                    className="flex w-full flex-wrap items-center justify-between gap-2 border-l-2 border-transparent px-3 py-3 text-left hover:bg-surface-raised focus-visible:-outline-offset-2 aria-pressed:border-brand aria-pressed:bg-brand/5"
                    onClick={(event) => {
                      trigger.current = event.currentTarget;
                      setCorrelationDraft(operation.correlationId);
                      setCorrelationId(operation.correlationId);
                      inspector.current?.focus();
                    }}>
                    <span className="min-w-0 text-sm [overflow-wrap:anywhere]">
                      {operation.operationCode}
                      <span className="mt-1 block text-xs tabular-nums text-muted">
                        {new Date(operation.createdAt).toLocaleString("nl-BE")} · {operation.attempts} {operation.attempts === 1 ? "poging" : "pogingen"}
                      </span>
                    </span>
                    <span className="flex flex-wrap gap-2">
                      <StatusBadge tone="neutral">{operation.sourceType}</StatusBadge>
                      <StatusBadge tone={statusTone(operation.status)}>{operation.status}</StatusBadge>
                    </span>
                  </button>
                  {operation.sourceType === "workflow" ? (
                    <Link className="mb-2 ml-3 inline-block text-sm text-brand hover:underline" href={`/operations/workflows/${operation.id}`}>
                      Open workflowrun
                    </Link>
                  ) : null}
                </li>
              ))}
            </ul>
          </CardContent>
        </Card>

        <div id="job-inspector" role="region" aria-label="Uitvoering inspecteren" className="min-w-0 scroll-mt-32" ref={inspector} tabIndex={-1}>
          <Card>
            <CardHeader icon={<Search aria-hidden="true" />} title="Correlatie zoeken" />
            <CardContent className="space-y-4">
              <form onSubmit={submitCorrelation} className="space-y-3">
                <label htmlFor="correlation-id" className="block text-sm font-medium">Correlatie-ID</label>
                <input
                  id="correlation-id"
                  value={correlationDraft}
                  onChange={(event) => setCorrelationDraft(event.target.value)}
                  className="h-10 w-full rounded-control border bg-surface px-3 font-mono text-sm"
                  maxLength={200}
                  placeholder="Bijv. workflow- of jobcorrelatie"
                />
                <Button type="submit" disabled={correlationDraft.trim().length === 0} loading={correlation.isLoading}>
                  <Search size={16} aria-hidden="true" />Zoeken
                </Button>
                {correlationId ? <Button type="button" variant="ghost" onClick={closeInspector}>Sluiten</Button> : null}
              </form>
              {correlation.data ? (
                <div className="border-t pt-4 text-sm [overflow-wrap:anywhere]">
                  <p className="font-mono text-xs">{correlation.data.correlationId}</p>
                  <p className="mt-2 text-muted">
                    {correlation.data.auditEvents.length} auditgebeurtenissen · {correlation.data.changeRecords.length} wijzigingen · {correlation.data.operations.length} gekoppelde uitvoeringen
                  </p>
                  <ul className="mt-2 max-h-60 divide-y overflow-y-auto">
                    {correlation.data.operations.map((entry) => (
                      <li key={`${entry.sourceType}-${entry.id}`} className="space-y-1 py-2">
                        <div className="flex flex-wrap justify-between gap-2">
                          {entry.operationCode}<StatusBadge tone={statusTone(entry.status)}>{entry.status}</StatusBadge>
                        </div>
                        <p className="text-xs text-muted">Start {new Date(entry.createdAt).toLocaleString("nl-BE")}</p>
                        {entry.completedAt ? <p className="text-xs text-muted">Einde {new Date(entry.completedAt).toLocaleString("nl-BE")}</p> : null}
                        {entry.workerId ? <p className="font-mono text-xs text-muted">{entry.workerId}</p> : null}
                      </li>
                    ))}
                  </ul>
                  <Link className="mt-3 inline-block font-medium text-brand hover:underline" href={`/audit?correlationId=${encodeURIComponent(correlation.data.correlationId)}`}>
                    Open volledige audittijdlijn
                  </Link>
                </div>
              ) : null}
            </CardContent>
          </Card>
        </div>
      </section>

      <section className="grid gap-6 lg:grid-cols-2">
        <Card>
          <CardHeader icon={<Download aria-hidden="true" />} title="Gecontroleerde export" description="Kies een gegevensbron en vermeld het doel." />
          <CardContent>
            <form onSubmit={submitExport} className="grid gap-4 sm:grid-cols-2">
              <fieldset disabled={isDemo} className="contents">
              <label className="text-sm">
                <span className="mb-1 block font-medium">Dataset</span>
                <select value={dataset} onChange={(event) => setDataset(event.target.value)} className="h-10 w-full rounded-control border bg-surface px-3">
                  <option value="audit">Audit</option>
                  <option value="changes">Changes</option>
                  <option value="jobs">Jobs</option>
                  <option value="findings">Findings</option>
                  <option value="workflows">Workflows</option>
                </select>
              </label>
              <label className="text-sm">
                <span className="mb-1 block font-medium">Formaat</span>
                <select value={format} onChange={(event) => setFormat(event.target.value)} className="h-10 w-full rounded-control border bg-surface px-3">
                  <option value="json">JSON</option>
                  <option value="csv">CSV</option>
                </select>
              </label>
              <label className="text-sm sm:col-span-2">
                <span className="mb-1 block font-medium">Doel of ticket</span>
                <input
                  value={purpose}
                  onChange={(event) => setPurpose(event.target.value)}
                  minLength={5}
                  maxLength={300}
                  required
                  className="h-10 w-full rounded-control border bg-surface px-3"
                  placeholder="Waarom is deze export nodig?"
                />
              </label>
              <div className="flex flex-wrap gap-2 sm:col-span-2">
                <Button type="submit" loading={createExport.isPending}>
                  Export maken
                </Button>
                <Button
                  type="button"
                  variant="secondary"
                  disabled={purpose.trim().length < 5}
                  loading={createSupportBundle.isPending}
                  onClick={() => createSupportBundle.mutate()}
                >
                  Supportbundel maken
                </Button>
              </div>
              </fieldset>
            </form>
          </CardContent>
        </Card>

        <Card>
          <CardHeader icon={<ShieldCheck aria-hidden="true" />} title="Exportstatus" description="De vervaltijd staat bij de export." />
          <CardContent className="space-y-4">
            {!activeExportId ? <p className="text-sm text-muted">Nog geen export in deze sessie aangemaakt.</p> : null}
            {exportStatus.data ? (
              <>
                <div className="flex flex-wrap items-center gap-2">
                  <StatusBadge tone={statusTone(exportStatus.data.status)}>{exportStatus.data.status}</StatusBadge>
                  <StatusBadge tone="neutral">{exportStatus.data.classification}</StatusBadge>
                  <StatusBadge tone="neutral">{exportStatus.data.redactionProfile}</StatusBadge>
                </div>
                <p className="font-mono text-xs text-muted">{exportStatus.data.id}</p>
                {exportStatus.data.sha256 ? (
                  <p className="break-all text-xs text-muted">SHA-256 {exportStatus.data.sha256}</p>
                ) : null}
                <p className="text-sm text-muted">
                  Vervalt {new Date(exportStatus.data.expiresAt).toLocaleString("nl-BE")}
                </p>
                {exportStatus.data.status === "ready" ? (
                  <Button disabled={isDemo} loading={download.isPending} onClick={() => download.mutate(exportStatus.data!)}>
                    <Download size={16} aria-hidden="true" />Eenmalig downloaden
                  </Button>
                ) : null}
              </>
            ) : null}
            {downloadMessage ? <p role="status" className="text-sm text-success">{downloadMessage}</p> : null}
          </CardContent>
        </Card>
      </section>
    </div>
  );
}
