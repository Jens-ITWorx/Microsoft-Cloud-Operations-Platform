"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowRight, Clock3, EyeOff, ListChecks, RefreshCw, ScanSearch, ShieldAlert, TriangleAlert } from "lucide-react";
import Link from "next/link";
import { useEffect, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { DataTable, DataTableCell, DataTableContainer, DataTableHead, DataTableHeaderCell, DataTableRow } from "@/components/ui/data-table";
import { JobProgress } from "@/components/ui/operational-cards";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import { EmptyState } from "@/components/ui/system-states";
import { DistributionBar, ProgressRing, SparkBars } from "@/components/ui/visual-metrics";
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
import { InlineLoading } from "@/components/ui/loading-indicators";

const terminalStatuses = new Set(["succeeded", "failed", "partiallySucceeded", "cancelled"]);

function findingTone(finding: Finding): "danger" | "attention" | "success" | "neutral" {
  if (finding.status === "resolved") return "success";
  if (finding.severity === "critical" || finding.severity === "high") return "danger";
  if (finding.status === "unableToVerify" || finding.severity === "medium") return "attention";
  return "neutral";
}

function providerTone(status: string): "success" | "attention" | "danger" | "neutral" {
  if (status === "connected") return "success";
  if (status === "degraded" || status === "connecting" || status === "reauthenticationRequired") return "attention";
  if (status === "unavailable" || status === "incompatible") return "danger";
  return "neutral";
}

function formatDate(value: string): string {
  return new Intl.DateTimeFormat("nl-BE", { dateStyle: "medium", timeStyle: "short" }).format(new Date(value));
}

function healthDimension(finding: Finding): string {
  if (finding.ruleCode.startsWith("FND-IDENTITY-") || finding.ruleCode.startsWith("FND-GROUP-")) return "Identity";
  if (finding.ruleCode.startsWith("FND-LIC-")) return "Licensing";
  if (finding.ruleCode.startsWith("FND-MBX-")) return "Exchange";
  if (finding.ruleCode.startsWith("FND-AZ-")) return "Azure";
  return "Platform";
}

export function FindingList() {
  const queryClient = useQueryClient();
  const [severity, setSeverity] = useState("");
  const [status, setStatus] = useState("");
  const [runId, setRunId] = useState<string | null>(null);
  const [currentTime, setCurrentTime] = useState<number | null>(null);
  const query = new URLSearchParams({ pageSize: "200" });
  if (severity) query.set("severity", severity);
  if (status) query.set("status", status);

  const findings = useQuery({
    queryKey: ["findings", severity, status],
    queryFn: () => apiFetch<FindingCollection>(`/api/v1/findings?${query.toString()}`),
  });
  const session = useQuery({
    queryKey: ["session"],
    queryFn: () => apiFetch<SessionContext>("/api/v1/session"),
  });
  const providers = useQuery({
    queryKey: ["providers", "governance"],
    queryFn: () => apiFetch<ProviderHealth[]>("/api/v1/providers"),
    refetchInterval: 30_000,
  });
  const run = useQuery({
    queryKey: ["health-scan", runId],
    queryFn: () => apiFetch<WorkflowRun>(`/api/v1/workflow-runs/${runId}`),
    enabled: runId !== null,
    refetchInterval: (current) => terminalStatuses.has(current.state.data?.status ?? "") ? false : 350,
  });
  const startScan = useMutation({
    mutationFn: (request: HealthScanRequest) => apiFetch<WorkflowRun>("/api/v1/health-scans", {
      method: "POST",
      headers: { "Idempotency-Key": `health-ui-${crypto.randomUUID()}` },
      body: JSON.stringify(request),
    }),
    onSuccess: (created) => setRunId(created.id),
  });

  const currentRunStatus = run.data?.status;
  const runFinished = currentRunStatus ? terminalStatuses.has(currentRunStatus) : false;
  const isDemo = session.data?.demo === true;
  useEffect(() => {
    if (runFinished) {
      void queryClient.invalidateQueries({ queryKey: ["findings"] });
    }
  }, [queryClient, runFinished]);
  useEffect(() => {
    const refreshClock = () => setCurrentTime(Date.now());
    refreshClock();
    const interval = window.setInterval(refreshClock, 60_000);
    return () => window.clearInterval(interval);
  }, []);

  const items = findings.data?.items ?? [];
  const active = items.filter((item) => item.status !== "resolved");
  const critical = active.filter((item) => item.severity === "critical").length;
  const high = active.filter((item) => item.severity === "high").length;
  const unable = active.filter((item) => item.status === "unableToVerify").length;
  const overdue = currentTime === null
    ? 0
    : active.filter((item) => new Date(item.dueAt).getTime() < currentTime).length;
  const dimensions = ["Identity", "Licensing", "Exchange", "Azure", "Platform"].map((name) => {
    const scoped = active.filter((item) => healthDimension(item) === name);
    return {
      name,
      active: scoped.length,
      unable: scoped.filter((item) => item.status === "unableToVerify").length,
      critical: scoped.filter((item) => item.severity === "critical").length,
    };
  });
  const error = [findings.error, providers.error, session.error, run.error, startScan.error]
    .find((value): value is ApiError => value instanceof ApiError);

  return (
    <div className="space-y-8">
      <PageHeader
        eyebrow="Health, findings & governance"
        title="Verklaarbare tenanthealth"
        description={<>Versioned regels combineren feiten, bron, dekking en freshness. Ontbrekende permissions of oude data worden <span className="font-medium text-foreground">UnableToVerify</span>, nooit stilzwijgend gezond. De scan voert geen remediation of Microsoft-write uit.</>}
        actions={<Button
          onClick={() => startScan.mutate({
            scope: ["identity", "groups", "licensing", "exchange", "azure", "platform"],
            forceRefresh: false,
          })}
          loading={startScan.isPending || Boolean(runId && !runFinished)}
          disabled={!session.data || isDemo}
        >
          <ScanSearch size={17} aria-hidden="true" /> Start healthscan
        </Button>}
      />

      {isDemo ? <DemoReadOnlyNotice description="De demo bevat vooraf opgebouwde findings. Nieuwe scans en herstelacties zijn alleen in een eigen tenant beschikbaar." /> : null}

      {error ? <ProblemPanel problem={error.problem} actionLabel="Opnieuw laden" onAction={() => void findings.refetch()} /> : null}
      {runId ? (
        <JobProgress label="Healthworkflow v2" status={currentRunStatus ?? "queued"} current={run.data?.steps.filter((step) => ["succeeded", "skipped"].includes(step.status)).length ?? 0} total={run.data?.steps.length ?? 0} detail={<Link className="font-medium text-brand hover:underline" href={`/operations/workflows/${runId}`}>Technisch rapport</Link>} />
      ) : null}

      <SummaryStrip label="Healthsamenvatting" className="xl:grid-cols-5" items={[
        { label: "Kritiek", value: critical, detail: "Zonder scoreverdunning", icon: ShieldAlert, tone: critical ? "danger" : "success" },
        { label: "Hoog", value: high, detail: "Actieve high-severity findings", icon: TriangleAlert, tone: high ? "danger" : "success" },
        { label: "Niet verifieerbaar", value: unable, detail: "Permission, freshness of coverage", icon: EyeOff, tone: unable ? "warning" : "success" },
        { label: "SLA verlopen", value: overdue, detail: "Voorbij severity-SLA", icon: Clock3, tone: overdue ? "danger" : "success" },
        { label: "Actief totaal", value: active.length, detail: "Open governancewerkvoorraad", icon: ListChecks, tone: "brand" },
      ]} />

      <Card>
        <CardHeader title="Healthdimensies" description="Losse, uitlegbare domeintellingen; er is bewust geen totaalscore die critical findings kan verdunnen." />
        <CardContent className="grid gap-6 xl:grid-cols-[minmax(220px,0.35fr)_minmax(0,1fr)]">
          <ProgressRing label="Verifieerbare actieve findings" value={active.length > 0 ? ((active.length - unable) / active.length) * 100 : 100} tone={unable ? "warning" : "success"} size="lg" detail={`${unable} van ${active.length} actieve findings zijn UnableToVerify.`} />
          <div className="space-y-5">
            <DistributionBar
              label="Severityverdeling"
              segments={[
                { label: "critical", value: critical, tone: "danger" },
                { label: "high", value: high, tone: "danger" },
                { label: "medium/low", value: active.filter((item) => item.severity === "medium" || item.severity === "low").length, tone: "warning" },
                { label: "unable", value: unable, tone: "neutral" },
              ]}
            />
            <SparkBars label="Actieve findings per domein" values={dimensions.map((dimension) => dimension.active)} tone={high || critical ? "warning" : "brand"} />
            <div className="grid gap-3 sm:grid-cols-2 xl:grid-cols-5">
              {dimensions.map((dimension) => (
                <div key={dimension.name} className="rounded-control border bg-surface-raised p-4">
                  <p className="font-medium">{dimension.name}</p>
                  <p className="mt-2 font-mono text-2xl font-semibold">{dimension.active}</p>
                  <p className="mt-1 text-xs text-muted">{dimension.critical} critical · {dimension.unable} niet verifieerbaar</p>
                </div>
              ))}
            </div>
          </div>
        </CardContent>
      </Card>

      <Card>
        <CardHeader title="Providerdekking" description="Eén defecte provider schakelt de overige healthdomeinen niet uit." />
        <CardContent className="flex flex-wrap gap-2">
          {providers.isPending ? <InlineLoading label="Providerhealth laden…" /> : null}
          {providers.data?.map((provider) => (
            <StatusBadge key={provider.provider} tone={providerTone(provider.status)}>
              {provider.provider} · {provider.status}
            </StatusBadge>
          ))}
        </CardContent>
      </Card>

      <Card>
        <div className="flex flex-wrap items-end justify-between gap-3 border-b p-5">
          <div>
            <h2 className="font-semibold">Findingwerkvoorraad</h2>
            <p className="mt-1 text-sm text-muted">Server-side gefilterd en tenantgescopet.</p>
          </div>
          <div className="flex flex-wrap items-end gap-2">
            <label className="text-xs font-medium text-muted">Severity
              <select value={severity} onChange={(event) => setSeverity(event.target.value)} className="mt-1 block h-9 rounded-control border bg-surface px-3 text-sm text-foreground">
                <option value="">Alle</option><option value="critical">critical</option><option value="high">high</option><option value="medium">medium</option><option value="low">low</option>
              </select>
            </label>
            <label className="text-xs font-medium text-muted">Status
              <select value={status} onChange={(event) => setStatus(event.target.value)} className="mt-1 block h-9 rounded-control border bg-surface px-3 text-sm text-foreground">
                <option value="">Alle</option><option value="new">new</option><option value="assigned">assigned</option><option value="inProgress">inProgress</option><option value="exception">exception</option><option value="unableToVerify">unableToVerify</option><option value="reopened">reopened</option><option value="resolved">resolved</option>
              </select>
            </label>
            <Button variant="secondary" size="sm" loading={findings.isFetching} onClick={() => void findings.refetch()}>
              <RefreshCw size={16} aria-hidden="true" /> Vernieuwen
            </Button>
          </div>
        </div>
        <CardContent className="p-0">
          {findings.isPending ? <InlineLoading className="p-5" label="Findings laden…" /> : null}
          {!findings.isPending && items.length === 0 ? (
            <EmptyState className="m-5" title="Geen findings in dit filter" description="Start een scan of verruim de filters. Geen resultaat is alleen gezond wanneer de scan volledig verifieerbaar was." />
          ) : null}
          {items.length > 0 ? (
            <DataTableContainer className="rounded-none border-x-0 border-b-0 shadow-none">
            <DataTable className="min-w-[1040px]">
              <DataTableHead>
                <DataTableRow><DataTableHeaderCell scope="col">Regel</DataTableHeaderCell><DataTableHeaderCell scope="col">Finding</DataTableHeaderCell><DataTableHeaderCell scope="col">Severity</DataTableHeaderCell><DataTableHeaderCell scope="col">Status</DataTableHeaderCell><DataTableHeaderCell scope="col">SLA</DataTableHeaderCell><DataTableHeaderCell scope="col">Laatst gezien</DataTableHeaderCell><DataTableHeaderCell scope="col"><span className="sr-only">Open</span></DataTableHeaderCell></DataTableRow>
              </DataTableHead>
              <tbody className="divide-y">
                {items.map((finding) => (
                  <DataTableRow key={finding.id}>
                    <DataTableCell className="font-mono text-xs">{finding.ruleCode} · v{finding.ruleVersion}</DataTableCell>
                    <DataTableHeaderCell className="font-medium normal-case tracking-normal" scope="row">{finding.title}<p className="mt-1 font-normal text-muted">{finding.targetType}</p></DataTableHeaderCell>
                    <DataTableCell><StatusBadge tone={findingTone(finding)}>{finding.severity}</StatusBadge></DataTableCell>
                    <DataTableCell><StatusBadge tone={finding.status === "resolved" ? "success" : finding.status === "unableToVerify" ? "attention" : "neutral"}>{finding.status}</StatusBadge></DataTableCell>
                    <DataTableCell className="text-muted">{formatDate(finding.dueAt)}</DataTableCell>
                    <DataTableCell className="text-muted">{formatDate(finding.lastDetected)}</DataTableCell>
                    <DataTableCell><Link className="inline-flex items-center gap-1 font-medium text-brand hover:underline" href={`/security/findings/${finding.id}`}>Open <ArrowRight size={15} aria-hidden="true" /></Link></DataTableCell>
                  </DataTableRow>
                ))}
              </tbody>
            </DataTable>
            </DataTableContainer>
          ) : null}
        </CardContent>
      </Card>
    </div>
  );
}
