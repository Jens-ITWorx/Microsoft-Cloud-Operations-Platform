"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ShieldAlert } from "lucide-react";
import { FormEvent, useEffect, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { ActionPreview as ActionPreviewPanel, BeforeAfterDiff, ImpactSummary } from "@/components/ui/action-preview";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { StatusBadge } from "@/components/ui/status-badge";
import { AuditTimeline } from "@/features/audit/audit-timeline";
import { ApiError, apiFetch, type ActionPreview, type ActionRun, type ManagedObjectDetail, type SessionContext } from "@/lib/api/client";

const finishedStatuses = new Set(["succeeded", "partiallySucceeded", "failed", "validationUnknown", "cancelled"]);

function recordValue(record: Record<string, unknown> | undefined, key: string): unknown {
  return record?.[key];
}

export function DisableUserAction({ user }: { user: ManagedObjectDetail }) {
  const queryClient = useQueryClient();
  const [reason, setReason] = useState("");
  const [preview, setPreview] = useState<ActionPreview | null>(null);
  const [previewReceivedAt, setPreviewReceivedAt] = useState(0);
  const [runId, setRunId] = useState<string | null>(null);
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const previewMutation = useMutation({
    mutationFn: () => apiFetch<ActionPreview>("/api/v1/actions/preview", { method: "POST", body: JSON.stringify({ actionCode: "ACT-USER-001", actionVersion: 1, targetIds: [user.id], parameters: { reason } }) }),
    onSuccess: (data) => { setPreview(data); setPreviewReceivedAt(Date.now()); setRunId(null); },
  });
  const runMutation = useMutation({
    mutationFn: () => apiFetch<ActionRun>("/api/v1/action-runs", { method: "POST", headers: { "Idempotency-Key": `${crypto.randomUUID()}-${crypto.randomUUID()}` }, body: JSON.stringify({ previewId: preview?.id, fingerprint: preview?.fingerprint, confirmation: { confirmed: true } }) }),
    onSuccess: (data) => setRunId(data.id),
  });
  const run = useQuery({
    queryKey: ["action-run", runId],
    queryFn: () => apiFetch<ActionRun>(`/api/v1/action-runs/${runId}`),
    enabled: runId !== null,
    refetchInterval: (query) => {
      const value = query.state.data;
      return value && finishedStatuses.has(value.status) ? false : 750;
    },
  });
  useEffect(() => {
    if (run.data?.status === "succeeded") void queryClient.invalidateQueries({ queryKey: ["object", user.id] });
  }, [queryClient, run.data?.status, user.id]);

  function createPreview(event: FormEvent) {
    event.preventDefault();
    if (session.data?.demo) return;
    setPreview(null);
    previewMutation.mutate();
  }

  const mode = session.data?.context.mode ?? "read-only";
  const isDemo = session.data?.demo === true;
  const previewBlocked = preview?.status === "blocked";
  return (
    <Card>
      <CardHeader icon={<ShieldAlert aria-hidden="true" />} title="Aanmelding blokkeren" description="ACT-USER-001 · risico medium · volledig omkeerbaar via een afzonderlijke compensatieactie." />
      <CardContent className="space-y-5">
        {isDemo ? <DemoReadOnlyNotice description="Deze actie is uitsluitend ter illustratie; previews en uitvoeringen zijn in de gastdemo geblokkeerd." /> : null}
        <div className="flex items-center justify-between gap-3 rounded-control border bg-surface-raised p-3 text-sm"><span>Actieve werkmodus</span><StatusBadge tone={mode === "change" ? "warning" : mode === "planning" ? "attention" : "neutral"}>{mode}</StatusBadge></div>
        {mode === "read-only" ? <p className="rounded-control bg-warning-soft p-3 text-sm text-warning">Schakel bovenaan naar planning voor een preview, of change voor preview én uitvoering.</p> : null}
        <form onSubmit={createPreview} className="space-y-3">
          <div><label htmlFor="action-reason" className="block text-sm font-medium">Reden</label><textarea id="action-reason" required minLength={5} maxLength={500} value={reason} onChange={(event) => setReason(event.target.value)} className="mt-1 min-h-24 w-full rounded-control border bg-surface p-3 text-sm" placeholder="Verwijs naar een goedgekeurde servicedeskaanvraag." /></div>
          <Button type="submit" variant="secondary" disabled={isDemo || mode === "read-only"} loading={previewMutation.isPending}>Live preview maken</Button>
        </form>
        {previewMutation.error instanceof ApiError ? <ProblemPanel problem={previewMutation.error.problem} /> : null}
        {preview ? (
          <ActionPreviewPanel
            title="Actiepreview"
            status={preview.status}
            summary={<><p>{String(recordValue(preview.impact, "summary"))}</p><p className="mt-1">Geldig tot {new Date(preview.expiresAt).toLocaleTimeString("nl-BE")} · <span className="font-mono">beforeStateHash {preview.beforeStateHash}</span></p></>}
            beforeAfter={<BeforeAfterDiff before={`accountEnabled = ${String(recordValue(preview.currentState, "accountEnabled"))}`} after={`accountEnabled = ${String(recordValue(preview.proposedState, "accountEnabled"))}`} />}
            impact={<ImpactSummary items={[{ label: "Doelobject", value: user.displayName }, { label: "Actieve sessies", value: String(recordValue(preview.impact, "activeSessions")) }, { label: "Werkmodus", value: mode }, { label: "Risico", value: "medium" }]} />}
            checks={[
              { label: "Previewbinding", value: "Fingerprint en before-state bevroren", passed: Boolean(preview.fingerprint && preview.beforeStateHash) },
              { label: "Werkmodus", value: mode, passed: mode !== "read-only" },
              { label: "Guardrails", value: previewBlocked ? String(recordValue(preview.guardrails, "blockCode")) : "geslaagd", passed: !previewBlocked },
              { label: "Vervaldatum", value: new Date(preview.expiresAt).toLocaleTimeString("nl-BE"), passed: new Date(preview.expiresAt).getTime() > previewReceivedAt },
            ]}
          >
            {previewBlocked ? <div role="alert" className="rounded-control bg-danger-soft p-3 text-sm text-danger"><p className="font-semibold">Guardrail blokkeert uitvoering</p><p className="mt-1">{String(recordValue(preview.guardrails, "blockReason"))}</p><p className="mt-1 font-mono text-xs">{String(recordValue(preview.guardrails, "blockCode"))}</p></div> : null}
            {!previewBlocked && mode !== "change" ? <p className="rounded-control bg-warning-soft p-3 text-sm text-warning">De preview is gereed. Schakel naar change om expliciet te bevestigen en uit te voeren.</p> : null}
            <div className="flex flex-wrap gap-2">
              {!previewBlocked && mode === "change" ? <Button type="button" variant="danger" disabled={isDemo} onClick={() => runMutation.mutate()} loading={runMutation.isPending}>Aanmelding blokkeren</Button> : null}
              <Button type="button" variant="secondary" onClick={() => { setPreview(null); setRunId(null); }}>Preview annuleren</Button>
            </div>
          </ActionPreviewPanel>
        ) : null}
        {runMutation.error instanceof ApiError ? <ProblemPanel problem={runMutation.error.problem} actionLabel="Nieuwe preview maken" onAction={() => { setPreview(null); setRunId(null); }} /> : null}
        {run.data ? <section aria-live="polite" className="rounded-card border p-4"><div className="flex items-center justify-between"><h3 className="font-semibold">Uitvoering en validatie</h3><StatusBadge tone={run.data.status === "succeeded" ? "success" : run.data.status === "failed" ? "danger" : "attention"}>{run.data.status}</StatusBadge></div><p className="mt-2 text-sm text-muted">{run.data.targetResults?.[0]?.message}</p><p className="mt-2 font-mono text-xs text-muted">Correlatie: {run.data.correlationId}</p></section> : null}
        {run.error instanceof ApiError ? <ProblemPanel problem={run.error.problem} /> : null}
        {run.data && finishedStatuses.has(run.data.status) ? <AuditTimeline correlationId={run.data.correlationId} /> : null}
      </CardContent>
    </Card>
  );
}
