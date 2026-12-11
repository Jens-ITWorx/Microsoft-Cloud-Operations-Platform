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
import { FormEvent, useState } from "react";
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

function statusTone(status: string): "success" | "attention" | "danger" | "neutral" {
  if (["succeeded", "completed", "healthy", "ready", "connected"].includes(status)) return "success";
  if (["failed", "critical", "offline", "expired"].includes(status)) return "danger";
  if (["running", "queued", "waiting", "degraded", "partial"].includes(status)) return "attention";
  return "neutral";
}

export function OperationsConsole() {
  const queryClient = useQueryClient();
  const { isDemo } = useSessionAccess();
  const [status, setStatus] = useState("");
  const [sourceType, setSourceType] = useState("");
  const [correlationDraft, setCorrelationDraft] = useState("");
  const [correlationId, setCorrelationId] = useState("");
  const [dataset, setDataset] = useState("audit");
  const [format, setFormat] = useState("json");
  const [purpose, setPurpose] = useState("");
  const [activeExportId, setActiveExportId] = useState<string | null>(null);
  const [downloadMessage, setDownloadMessage] = useState("");

  const overview = useQuery({
    queryKey: ["operations", "overview"],
    queryFn: () => apiFetch<OperationsOverview>("/api/v1/operations/overview"),
    refetchInterval: 10_000,
  });
  const operations = useQuery({
    queryKey: ["operations", "jobs", status, sourceType],
    queryFn: () => {
      const parameters = new URLSearchParams({ pageSize: "100" });
      if (status) parameters.set("status", status);
      if (sourceType) parameters.set("sourceType", sourceType);
      return apiFetch<OperationalJobCollection>(`/api/v1/operations/jobs?${parameters}`);
    },
    refetchInterval: 5_000,
  });
  const correlation = useQuery({
    queryKey: ["operations", "correlation", correlationId],
    queryFn: () => apiFetch<CorrelationTrace>(
      `/api/v1/operations/correlations/${encodeURIComponent(correlationId)}`,
    ),
    enabled: correlationId.length > 0,
  });
  const exportStatus = useQuery({
    queryKey: ["exports", activeExportId],
    queryFn: () => apiFetch<ExportRecord>(`/api/v1/exports/${activeExportId}`),
    enabled: activeExportId !== null,
    refetchInterval: (query) => {
      const current = query.state.data as ExportRecord | undefined;
      return current && terminalExportStates.has(current.status) ? false : 500;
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
    setCorrelationId(correlationDraft.trim());
  }

  function submitExport(event: FormEvent) {
    event.preventDefault();
    if (isDemo) return;
    createExport.mutate();
  }

  return (
    <div className="space-y-7">
      <PageHeader eyebrow="Automation & Operations" title="Operationele console" description="Volg jobs, workers, inventoryruns en workflows onder één correlatie-ID. Supportdata is geredacteerd; parameters, providerpayloads en secrets worden niet getoond." actions={<Button
          variant="secondary"
          loading={overview.isFetching || operations.isFetching}
          onClick={() => {
            void overview.refetch();
            void operations.refetch();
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
          { label: "Auditintegriteit", value: overview.data.auditIntegrity.status, detail: `${overview.data.auditIntegrity.validCount}/${overview.data.auditIntegrity.checkedCount} events geldig`, icon: Activity, tone: overview.data.auditIntegrity.status === "healthy" ? "success" : "danger", heading: true },
          { label: "Workers", value: overview.data.workers.length, detail: `${overview.data.workers.filter((worker) => worker.status === "healthy").length} gezond`, icon: PackageCheck, tone: overview.data.workers.every((worker) => worker.status === "healthy") ? "success" : "warning", heading: true },
          { label: "Syncstatus", value: overview.data.latestSyncRuns.length, detail: `${overview.data.latestSyncRuns.filter((run) => run.status === "succeeded").length} geslaagd`, icon: Database, tone: "brand", heading: true },
          { label: "Workflowhistory", value: overview.data.latestWorkflowRuns.length, detail: `${overview.data.latestWorkflowRuns.filter((run) => run.status === "waiting").length} wachtend`, icon: Workflow, tone: "neutral", heading: true },
        ]} />
      ) : null}

      <section className="grid gap-6 xl:grid-cols-[minmax(0,1.6fr)_minmax(320px,0.8fr)]">
        <Card>
          <CardHeader icon={<History aria-hidden="true" />} title="Jobs en runs" description="Action, inventory, workflow en export" />
          <CardContent className="space-y-4">
            <div className="flex flex-wrap gap-3">
              <label className="text-sm">
                <span className="mb-1 block font-medium">Status</span>
                <select value={status} onChange={(event) => setStatus(event.target.value)} className="h-10 rounded-control border bg-surface px-3">
                  <option value="">Alle statussen</option>
                  <option value="queued">queued</option>
                  <option value="running">running</option>
                  <option value="waiting">waiting</option>
                  <option value="succeeded">succeeded</option>
                  <option value="failed">failed</option>
                  <option value="ready">ready</option>
                </select>
              </label>
              <label className="text-sm">
                <span className="mb-1 block font-medium">Bron</span>
                <select value={sourceType} onChange={(event) => setSourceType(event.target.value)} className="h-10 rounded-control border bg-surface px-3">
                  <option value="">Alle bronnen</option>
                  <option value="action">action</option>
                  <option value="inventory">inventory</option>
                  <option value="workflow">workflow</option>
                  <option value="export">export</option>
                </select>
              </label>
            </div>
            {operations.isLoading ? <InlineLoading label="Operations laden…" /> : null}
            {operations.data?.items.length === 0 ? (
              <p className="rounded-control bg-surface-raised p-4 text-sm text-muted">
                Geen operations voor deze filters.
              </p>
            ) : null}
            <ul className="divide-y">
              {operations.data?.items.map((operation) => (
                <li key={`${operation.sourceType}-${operation.id}`} className="py-4">
                  <div className="flex flex-wrap items-start justify-between gap-3">
                    <div>
                      <p className="font-medium">{operation.operationCode}</p>
                      <p className="mt-1 font-mono text-xs text-muted">{operation.correlationId}</p>
                    </div>
                    <div className="flex gap-2">
                      <StatusBadge tone="neutral">{operation.sourceType}</StatusBadge>
                      <StatusBadge tone={statusTone(operation.status)}>{operation.status}</StatusBadge>
                    </div>
                  </div>
                  <p className="mt-2 text-xs text-muted">
                    {new Date(operation.createdAt).toLocaleString("nl-BE")} · poging {operation.attempts}
                    {operation.workerId ? ` · ${operation.workerId}` : ""}
                  </p>
                  {operation.sourceType === "workflow" ? (
                    <Link className="mt-2 inline-block text-sm font-medium text-brand hover:underline" href={`/operations/workflows/${operation.id}`}>
                      Open workflowrun
                    </Link>
                  ) : null}
                </li>
              ))}
            </ul>
          </CardContent>
        </Card>

        <Card>
          <CardHeader icon={<Search aria-hidden="true" />} title="Correlatie zoeken" description="Audit, changes en operations" />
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
              <Button type="submit" disabled={correlationDraft.trim().length === 0} loading={correlation.isFetching}>
                <Search size={16} aria-hidden="true" />Zoeken
              </Button>
            </form>
            {correlation.data ? (
              <div className="rounded-control bg-surface-raised p-4 text-sm">
                <p className="font-medium">{correlation.data.correlationId}</p>
                <p className="mt-2 text-muted">
                  {correlation.data.auditEvents.length} audit · {correlation.data.changeRecords.length} changes · {correlation.data.operations.length} operations
                </p>
                <Link className="mt-3 inline-block font-medium text-brand hover:underline" href={`/audit?correlationId=${encodeURIComponent(correlation.data.correlationId)}`}>
                  Open volledige audittijdlijn
                </Link>
              </div>
            ) : null}
          </CardContent>
        </Card>
      </section>

      <section className="grid gap-6 lg:grid-cols-2">
        <Card>
          <CardHeader icon={<Download aria-hidden="true" />} title="Gecontroleerde export" description="Allowlisted velden, redaction en expiry" />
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
          <CardHeader icon={<ShieldCheck aria-hidden="true" />} title="Exportstatus" description="15 minuten beschikbaar, éénmalige grant" />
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
