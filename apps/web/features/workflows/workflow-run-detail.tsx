"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowLeft, PauseCircle, Play, XCircle } from "lucide-react";
import Link from "next/link";
import { useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { DataTable, DataTableCell, DataTableContainer, DataTableHead, DataTableHeaderCell, DataTableRow } from "@/components/ui/data-table";
import { PageHeader } from "@/components/ui/page-header";
import { ReportSection } from "@/components/ui/report-section";
import { StatusBadge } from "@/components/ui/status-badge";
import { WorkflowProgress } from "@/components/ui/workflow-progress";
import {
  ApiError,
  apiFetch,
  type SessionContext,
  type WorkflowReport,
  type WorkflowRun,
} from "@/lib/api/client";
import { PanelLoading } from "@/components/ui/loading-indicators";

interface WorkflowRunDetailProps {
  runId: string;
}

const terminalStatuses = new Set([
  "succeeded",
  "failed",
  "partiallySucceeded",
  "cancelled",
  "needsManualIntervention",
]);

export function WorkflowRunDetail({ runId }: WorkflowRunDetailProps) {
  const queryClient = useQueryClient();
  const [reason, setReason] = useState("");
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const run = useQuery({
    queryKey: ["workflow-run", runId],
    queryFn: () => apiFetch<WorkflowRun>(`/api/v1/workflow-runs/${runId}`),
    refetchInterval: (query) => terminalStatuses.has(query.state.data?.status ?? "")
      ? false
      : query.state.data?.status === "waiting" ? 5_000 : 2_000,
  });
  const report = useQuery({
    queryKey: ["workflow-report", runId],
    queryFn: () => apiFetch<WorkflowReport>(`/api/v1/workflow-runs/${runId}/report`),
    enabled: Boolean(run.data?.reportUrl),
  });
  const resume = useMutation({
    mutationFn: () => apiFetch<WorkflowRun>(`/api/v1/workflow-runs/${runId}/resume`, {
      method: "POST",
      body: JSON.stringify({ reason, checkpointInput: {} }),
    }),
    onSuccess: (value) => {
      queryClient.setQueryData(["workflow-run", runId], value);
      setReason("");
    },
  });
  const cancel = useMutation({
    mutationFn: () => apiFetch<WorkflowRun>(`/api/v1/workflow-runs/${runId}/cancel`, {
      method: "POST",
      headers: { "X-Reason": reason },
    }),
    onSuccess: (value) => queryClient.setQueryData(["workflow-run", runId], value),
  });
  const error = [session.error, run.error, report.error, resume.error, cancel.error]
    .find((candidate): candidate is ApiError => candidate instanceof ApiError);
  const current = run.data;
  const isDemo = session.data?.demo === true;
  const resumable = current?.status === "waiting";
  const cancellable = current && !terminalStatuses.has(current.status) && current.status !== "cancelRequested";

  return (
    <div className="space-y-6">
      <Link href="/operations/workflows" className="inline-flex items-center gap-2 text-sm font-medium text-brand hover:underline">
        <ArrowLeft size={16} aria-hidden="true" />Terug naar workflows
      </Link>
      <PageHeader eyebrow={current?.workflowCode ?? "Workflow laden"} title="Workflowrun" description={<details><summary>Uitvoerings-ID</summary><code className="select-all break-all">{runId}</code></details>} metadata={<div className="flex flex-wrap gap-2">
          <StatusBadge tone={statusTone(current?.status)}>{current?.status ?? "laden"}</StatusBadge>
          {current?.currentStepId ? <StatusBadge tone="attention">stap {current.currentStepId}</StatusBadge> : null}
        </div>} />

      {error ? <ProblemPanel problem={error.problem} actionLabel="Opnieuw laden" onAction={() => void run.refetch()} /> : null}
      {isDemo ? <DemoReadOnlyNotice description="De gastdemo toont stapstatus en terminal evidence, maar kan een workflowrun niet hervatten of annuleren." /> : null}
      {run.isLoading ? <PanelLoading label="Persistente run laden…" /> : null}
      {current ? (
        <Card>
          <CardHeader icon={<PauseCircle aria-hidden="true" />} title="Stapstatus" description="De voortgang blijft bewaard als je dit scherm sluit." />
          <CardContent className="border-b"><WorkflowProgress steps={current.steps.map((step) => ({ id: step.id, label: step.id, detail: step.actionCode ?? step.type, status: progressStatus(step.status) }))} /></CardContent>
          <DataTableContainer className="rounded-none border-x-0 border-b-0 shadow-none">
            <DataTable caption="Stappen en attempts van deze workflowrun" className="min-w-[820px]">
              <DataTableHead>
                <DataTableRow><DataTableHeaderCell>Stap</DataTableHeaderCell><DataTableHeaderCell>Operation</DataTableHeaderCell><DataTableHeaderCell>Attempt</DataTableHeaderCell><DataTableHeaderCell>Status</DataTableHeaderCell><DataTableHeaderCell>Diagnose</DataTableHeaderCell></DataTableRow>
              </DataTableHead>
              <tbody className="divide-y">
                {current.steps.map((step) => (
                  <DataTableRow key={step.id}>
                    <DataTableCell><p className="font-medium">{step.id}</p><p className="text-xs text-muted">{step.type}</p></DataTableCell>
                    <DataTableCell className="font-mono text-xs">{step.actionCode ?? "—"}</DataTableCell>
                    <DataTableCell>{step.attempt ?? 0}</DataTableCell>
                    <DataTableCell><StatusBadge tone={statusTone(step.status)}>{step.status}</StatusBadge></DataTableCell>
                    <DataTableCell><p>{step.safeMessage ?? "Nog niet gestart"}</p>{step.errorCode ? <p className="mt-1 font-mono text-xs text-danger">{step.errorCode}</p> : null}</DataTableCell>
                  </DataTableRow>
                ))}
              </tbody>
            </DataTable>
          </DataTableContainer>
        </Card>
      ) : null}

      {(resumable || cancellable) && !isDemo ? (
        <Card>
          <CardHeader title="Operatorbesturing" description="Resume en cancellation worden server-side geautoriseerd en geaudit." />
          <CardContent className="space-y-3">
            <label className="block">
              <span className="text-sm font-medium">Reden</span>
              <input minLength={5} maxLength={500} value={reason} onChange={(event) => setReason(event.target.value)} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm" />
            </label>
            <div className="flex flex-wrap gap-2">
              {resumable ? <Button disabled={reason.length < 5} loading={resume.isPending} onClick={() => resume.mutate()}><Play size={16} aria-hidden="true" />Hervatten</Button> : null}
              {cancellable ? <Button variant="danger" disabled={reason.length < 5} loading={cancel.isPending} onClick={() => cancel.mutate()}><XCircle size={16} aria-hidden="true" />Annuleren</Button> : null}
            </div>
          </CardContent>
        </Card>
      ) : null}

      {report.data ? (
        <ReportSection title="Technisch terminal rapport" description="Het rapport bevat uitsluitend veilige operationele evidence en een SHA-256-integriteitshash.">
          <div className="space-y-4">
            <dl className="grid gap-3 text-sm sm:grid-cols-3">
              <Info label="Status" value={report.data.status} />
              <Info label="Onopgelost" value={String(report.data.unresolvedItems.length)} />
              <Info label="Gegenereerd" value={new Date(report.data.generatedAt).toLocaleString("nl-BE")} />
            </dl>
            <p className="break-all rounded-control bg-surface-raised p-3 font-mono text-xs">{report.data.reportHash}</p>
            {report.data.unresolvedItems.length ? (
              <ul className="list-disc space-y-1 pl-5 text-sm text-warning">
                {report.data.unresolvedItems.map((item) => <li key={item}>{item}</li>)}
              </ul>
            ) : <p className="text-sm text-success">Geen onopgeloste items.</p>}
          </div>
        </ReportSection>
      ) : null}
    </div>
  );
}

function statusTone(status?: string): "success" | "attention" | "danger" | "neutral" {
  if (status === "succeeded" || status === "skipped") return "success";
  if (status === "failed" || status === "cancelled" || status === "needsManualIntervention") return "danger";
  if (status === "waiting" || status === "running" || status === "partiallySucceeded" || status === "cancelRequested") return "attention";
  return "neutral";
}

function progressStatus(status: string): "pending" | "waiting" | "running" | "succeeded" | "failed" | "skipped" {
  if (status === "succeeded") return "succeeded";
  if (status === "skipped") return "skipped";
  if (["failed", "cancelled", "needsManualIntervention"].includes(status)) return "failed";
  if (["waiting", "pendingExternal"].includes(status)) return "waiting";
  if (["running", "cancelRequested"].includes(status)) return "running";
  return "pending";
}

function Info({ label, value }: { label: string; value: string }) {
  return <div><dt className="text-xs uppercase tracking-wide text-muted">{label}</dt><dd className="mt-1 font-medium">{value}</dd></div>;
}
