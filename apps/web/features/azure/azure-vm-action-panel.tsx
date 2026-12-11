"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Play, ShieldCheck } from "lucide-react";
import { FormEvent, useEffect, useState } from "react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { StatusBadge } from "@/components/ui/status-badge";
import {
  ApiError,
  apiFetch,
  type ActionPreview,
  type ActionRun,
  type AzureResourceDetail,
  type SessionContext,
} from "@/lib/api/client";

interface AzureVmActionPanelProps {
  detail: AzureResourceDetail;
}

export function AzureVmActionPanel({ detail }: AzureVmActionPanelProps) {
  const queryClient = useQueryClient();
  const resource = detail.resource;
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const isDemo = session.data?.demo === true;
  const [actionCode, setActionCode] = useState(detail.actions[0]?.code ?? "ACT-AZVM-001");
  const [reason, setReason] = useState("");
  const [preview, setPreview] = useState<ActionPreview | null>(null);
  const [confirmationText, setConfirmationText] = useState("");
  const [runId, setRunId] = useState<string | null>(null);
  const selected = detail.actions.find((action) => action.code === actionCode) ?? detail.actions[0];
  const previewMutation = useMutation({
    mutationFn: () => apiFetch<ActionPreview>("/api/v1/actions/preview", {
      method: "POST",
      body: JSON.stringify({
        actionCode,
        actionVersion: 1,
        targetIds: [resource.id],
        parameters: { subscriptionId: resource.subscriptionId, reason },
      }),
    }),
    onSuccess: (value) => {
      setPreview(value);
      setConfirmationText("");
      setRunId(null);
    },
  });
  const executeMutation = useMutation({
    mutationFn: () => apiFetch<ActionRun>("/api/v1/action-runs", {
      method: "POST",
      headers: { "Idempotency-Key": crypto.randomUUID().replaceAll("-", "") },
      body: JSON.stringify({
        previewId: preview?.id,
        fingerprint: preview?.fingerprint,
        confirmation: {
          confirmed: true,
          confirmationText: isTyped(preview) ? confirmationText : null,
        },
      }),
    }),
    onSuccess: (run) => setRunId(run.id),
  });
  const run = useQuery({
    queryKey: ["azure-action-run", runId],
    queryFn: () => apiFetch<ActionRun>(`/api/v1/action-runs/${runId}`),
    enabled: Boolean(runId),
    refetchInterval: (query) => {
      const status = query.state.data?.status;
      return status && ["succeeded", "pendingExternal", "failed"].includes(status) ? false : 700;
    },
  });

  useEffect(() => {
    if (run.data?.status !== "succeeded") return;
    void Promise.all([
      queryClient.invalidateQueries({ queryKey: ["azure-resource", resource.id] }),
      queryClient.invalidateQueries({ queryKey: ["azure-resources"] }),
    ]);
  }, [queryClient, resource.id, run.data?.status]);

  function submitPreview(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    previewMutation.mutate();
  }

  if (!selected) return null;
  const expectedText = typeof preview?.confirmation.confirmationText === "string"
    ? preview.confirmation.confirmationText
    : "";
  const confirmationMatches = !isTyped(preview) || confirmationText === expectedText;
  const warnings = arrayOfStrings(preview?.guardrails.warnings);

  return (
    <Card aria-label="Azure VM-acties">
      <CardHeader
        icon={<ShieldCheck aria-hidden="true" />}
        title="Veilige VM-acties"
        description="Capability, expliciete subscription, ARM live refresh, afhankelijkheden, bevestiging, uitvoering, validatie en audit worden server-side afgedwongen."
      />
      <CardContent className="space-y-5">
        <label className="block">
          <span className="text-sm font-medium">Actie</span>
          <select
            value={actionCode}
            onChange={(event) => {
              setActionCode(event.target.value);
              setPreview(null);
              setRunId(null);
            }}
            className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm"
          >
            {detail.actions.map((action) => <option key={action.code} value={action.code}>{action.name}</option>)}
          </select>
        </label>

        <div className="rounded-control border bg-surface-raised p-3 text-sm">
          <div className="flex items-center justify-between gap-3">
            <span className="font-medium">Beschikbaarheid</span>
            <StatusBadge tone={selected.availability === "available" ? "success" : selected.availability === "readOnly" ? "attention" : "danger"}>{selected.availability}</StatusBadge>
          </div>
          <p className="mt-2 text-muted">{selected.unavailableReason ?? "De provider- en rolvoorwaarden zijn aanwezig."}</p>
        </div>

        <form className="space-y-4" onSubmit={submitPreview}>
          <div className="rounded-control border bg-surface-raised p-3 text-sm">
            <p className="font-medium">Expliciete subscription</p>
            <p className="mt-1 font-mono text-xs text-muted">{resource.subscriptionId}</p>
          </div>
          <label className="block">
            <span className="text-sm font-medium">Reden</span>
            <textarea required minLength={5} maxLength={500} value={reason} onChange={(event) => setReason(event.target.value)} rows={3} className="mt-1 w-full rounded-control border bg-surface p-3 text-sm" placeholder="Verwijs naar een goedgekeurd verzoek of incident." />
          </label>
          <Button type="submit" variant="secondary" loading={previewMutation.isPending} disabled={selected.availability === "unavailable"}>
            <Play size={16} aria-hidden="true" />Impact previewen
          </Button>
        </form>

        {previewMutation.error instanceof ApiError ? <ProblemPanel problem={previewMutation.error.problem} /> : null}
        {preview ? (
          <section aria-label="Azureactiepreview" className={`rounded-card border p-4 ${preview.status === "blocked" ? "border-danger bg-danger-soft" : "bg-surface-raised"}`}>
            <div className="flex items-center justify-between gap-3"><h3 className="font-semibold">Live preview</h3><StatusBadge tone={preview.status === "ready" ? "success" : "danger"}>{preview.status}</StatusBadge></div>
            <p className="mt-3 text-sm">{String(preview.impact.summary ?? "Impactanalyse voltooid.")}</p>
            <p className="mt-2 break-all font-mono text-xs text-muted">beforeStateHash {preview.beforeStateHash}</p>
            <dl className="mt-3 grid gap-3 text-sm sm:grid-cols-2">
              <div><dt className="text-xs uppercase tracking-wide text-muted">Omgeving</dt><dd className="mt-1">{String(preview.impact.environment ?? "unknown")}</dd></div>
              <div><dt className="text-xs uppercase tracking-wide text-muted">Afhankelijkheden</dt><dd className="mt-1">{String(preview.impact.dependencyCount ?? 0)}</dd></div>
            </dl>
            {warnings.length > 0 ? <ul className="mt-3 list-disc space-y-1 pl-5 text-sm text-warning">{warnings.map((warning) => <li key={warning}>{warning}</li>)}</ul> : null}
            {preview.status === "blocked" ? (
              <div className="mt-3 space-y-1 text-sm text-danger">
                <p>{String(preview.guardrails.blockReason ?? "De server-side guardrail blokkeert deze actie.")}</p>
                <p className="font-mono text-xs">{String(preview.guardrails.blockCode ?? "guardrail.blocked")}</p>
              </div>
            ) : null}
            {preview.status === "ready" && isTyped(preview) ? (
              <label className="mt-4 block">
                <span className="text-sm font-medium">Typ exact: <span className="font-mono">{expectedText}</span></span>
                <input value={confirmationText} onChange={(event) => setConfirmationText(event.target.value)} autoComplete="off" className="mt-1 h-10 w-full rounded-control border bg-surface px-3 font-mono text-sm" />
              </label>
            ) : null}
            {preview.status === "ready" ? <Button type="button" className="mt-4" loading={executeMutation.isPending} disabled={isDemo || !confirmationMatches} onClick={() => executeMutation.mutate()}>{isDemo ? "Uitvoering niet beschikbaar in demo" : "Bevestigen en uitvoeren"}</Button> : null}
          </section>
        ) : null}
        {executeMutation.error instanceof ApiError ? <ProblemPanel problem={executeMutation.error.problem} /> : null}
        {run.data ? (
          <section aria-live="polite" className="rounded-card border bg-surface-raised p-4">
            <div className="flex items-center justify-between gap-3"><h3 className="font-semibold">Uitvoering</h3><StatusBadge tone={run.data.status === "succeeded" ? "success" : run.data.status === "failed" ? "danger" : "attention"}>{run.data.status}</StatusBadge></div>
            <p className="mt-2 text-sm text-muted">{run.data.targetResults[0]?.message ?? "De allowlisted ARM-operation wordt live gevalideerd."}</p>
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}

function isTyped(preview: ActionPreview | null): boolean {
  return preview?.confirmation.level === "typed";
}

function arrayOfStrings(value: unknown): string[] {
  return Array.isArray(value) ? value.filter((item): item is string => typeof item === "string") : [];
}
