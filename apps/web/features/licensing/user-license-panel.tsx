"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { CircleAlert, ShieldCheck } from "lucide-react";
import { FormEvent, useState } from "react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { StatusBadge } from "@/components/ui/status-badge";
import { ApiError, apiFetch, type ActionPreview, type ActionRun, type SessionContext, type UserLicensing } from "@/lib/api/client";
import { PanelLoading } from "@/components/ui/loading-indicators";

export function UserLicensePanel({ userId }: { userId: string }) {
  const queryClient = useQueryClient();
  const licensing = useQuery({
    queryKey: ["user-licensing", userId],
    queryFn: () => apiFetch<UserLicensing>(`/api/v1/licenses/users/${userId}`),
  });
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const isDemo = session.data?.demo === true;
  const [actionCode, setActionCode] = useState("ACT-LIC-001");
  const [skuId, setSkuId] = useState("");
  const [reason, setReason] = useState("");
  const [preview, setPreview] = useState<ActionPreview | null>(null);
  const [confirmationText, setConfirmationText] = useState("");
  const [runId, setRunId] = useState<string | null>(null);
  const previewMutation = useMutation({
    mutationFn: () => apiFetch<ActionPreview>("/api/v1/actions/preview", {
      method: "POST",
      body: JSON.stringify({
        actionCode,
        actionVersion: 1,
        targetIds: [userId],
        parameters: actionCode === "ACT-LIC-001"
          ? { reason, skuId, disabledPlanIds: [] }
          : { reason, skuId },
      }),
    }),
    onSuccess: (value) => {
      setPreview(value);
      setRunId(null);
      setConfirmationText("");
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
          confirmationText: actionCode === "ACT-LIC-002" ? confirmationText : null,
        },
      }),
    }),
    onSuccess: (value) => setRunId(value.id),
  });
  const actionRun = useQuery({
    queryKey: ["license-action-run", runId],
    queryFn: () => apiFetch<ActionRun>(`/api/v1/action-runs/${runId}`),
    enabled: Boolean(runId),
    refetchInterval: (query) => {
      const status = query.state.data?.status;
      return status && ["succeeded", "pendingExternal", "failed"].includes(status) ? false : 700;
    },
  });
  const selectedSku = licensing.data?.availableSkus.find((item) => item.skuId === skuId);
  const error = [licensing.error, previewMutation.error, executeMutation.error, actionRun.error]
    .find((item): item is ApiError => item instanceof ApiError);

  async function submit(event: FormEvent) {
    event.preventDefault();
    await previewMutation.mutateAsync();
  }

  async function execute() {
    await executeMutation.mutateAsync();
    await queryClient.invalidateQueries({ queryKey: ["user-licensing", userId] });
    await queryClient.invalidateQueries({ queryKey: ["licenses"] });
  }

  if (!licensing.data && !error) return <PanelLoading label="Gebruikerslicenties laden…" />;
  if (!licensing.data && error) return <ProblemPanel problem={error.problem} actionLabel="Opnieuw proberen" onAction={() => licensing.refetch()} />;
  const data = licensing.data!;
  const writeAction = data.actions.find((item) => item.code === actionCode);
  const run = actionRun.data;
  const strongMatches = actionCode !== "ACT-LIC-002" || confirmationText === data.user.displayName;

  return (
    <div className="grid gap-6 xl:grid-cols-[minmax(0,1.25fr)_minmax(360px,0.75fr)]">
      <div className="space-y-6">
        {data.warnings.map((warning) => <div key={warning} className="flex gap-2 rounded-card border border-warning bg-warning-soft p-4 text-sm text-warning"><CircleAlert className="mt-0.5 shrink-0" size={17} aria-hidden="true" />{warning}</div>)}
        <Card>
          <CardHeader title="Effectieve assignments" description="Directe en groepsgeërfde bronnen blijven afzonderlijk zichtbaar." />
          {data.assignments.length === 0 ? <CardContent><p className="text-sm text-muted">Geen bekende licentieassignments.</p></CardContent> : (
            <div className="overflow-x-auto">
              <table className="w-full min-w-[760px] text-left text-sm">
                <thead className="bg-surface-raised text-xs uppercase tracking-wide text-muted"><tr><th className="px-5 py-3">SKU</th><th className="px-5 py-3">Bron</th><th className="px-5 py-3">Assignment</th><th className="px-5 py-3">Provisioning</th></tr></thead>
                <tbody className="divide-y">
                  {data.assignments.map((assignment) => (
                    <tr key={`${assignment.skuId}-${assignment.source}-${assignment.assignedByGroupExternalId ?? "direct"}`}>
                      <td className="px-5 py-4"><p className="font-medium">{assignment.skuPartNumber}</p><p className="mt-1 font-mono text-xs text-muted">{assignment.skuId}</p></td>
                      <td className="px-5 py-4"><StatusBadge tone={assignment.source === "direct" ? "success" : "neutral"}>{assignment.source === "direct" ? "Direct" : "Groep"}</StatusBadge>{assignment.assignedByGroupExternalId ? <p className="mt-1 font-mono text-xs text-muted">{assignment.assignedByGroupExternalId}</p> : null}</td>
                      <td className="px-5 py-4"><StatusBadge tone={assignment.assignmentError ? "danger" : assignment.assignmentState === "Active" ? "success" : "attention"}>{assignment.assignmentState}</StatusBadge>{assignment.assignmentError ? <p className="mt-1 text-xs text-danger">{assignment.assignmentError}</p> : null}</td>
                      <td className="px-5 py-4">{assignment.servicePlans.map((plan) => <div key={plan.servicePlanId} className="mb-1 flex items-center justify-between gap-3"><span>{plan.servicePlanName}</span><StatusBadge tone={plan.provisioningStatus === "Success" ? "success" : plan.provisioningStatus === "PendingProvisioning" ? "attention" : "danger"}>{plan.provisioningStatus}</StatusBadge></div>)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </Card>
      </div>

      <Card>
        <CardHeader icon={<ShieldCheck aria-hidden="true" />} title="Directe licentieactie" description="Live capaciteit, usage location, bron, protection en service-impact worden server-side herbeoordeeld." />
        <CardContent className="space-y-5">
          {error ? <ProblemPanel problem={error.problem} /> : null}
          <form className="space-y-4" onSubmit={submit}>
            <label className="block"><span className="text-sm font-medium">Actie</span><select value={actionCode} onChange={(event) => { setActionCode(event.target.value); setPreview(null); }} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm"><option value="ACT-LIC-001">Direct toewijzen</option><option value="ACT-LIC-002">Direct verwijderen</option></select></label>
            <label className="block"><span className="text-sm font-medium">SKU</span><select value={skuId} onChange={(event) => { setSkuId(event.target.value); setPreview(null); }} required className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm"><option value="">Selecteer een SKU</option>{data.availableSkus.map((sku) => <option key={sku.skuId} value={sku.skuId}>{sku.skuPartNumber} · {sku.availableUnits} beschikbaar</option>)}</select></label>
            {selectedSku ? <div className="rounded-control border bg-surface-raised p-3 text-sm"><p>{selectedSku.consumedUnits} van {selectedSku.enabledUnits} units verbruikt.</p><p className="mt-1 text-xs text-muted">{selectedSku.servicePlans.map((plan) => plan.servicePlanName).join(", ")}</p></div> : null}
            <label className="block"><span className="text-sm font-medium">Reden</span><textarea value={reason} onChange={(event) => setReason(event.target.value)} minLength={5} maxLength={500} required rows={3} className="mt-1 w-full rounded-control border bg-surface p-3 text-sm" /></label>
            <Button type="submit" loading={previewMutation.isPending} disabled={writeAction?.availability === "unavailable"}>Impact previewen</Button>
          </form>
          {writeAction?.availability !== "available" ? <p className="text-sm text-muted">{writeAction?.unavailableReason ?? "Planningmodus kan preview toestaan; uitvoering vereist change-modus."}</p> : null}

          {preview ? (
            <div className={`rounded-card border p-4 ${preview.status === "blocked" ? "border-danger bg-danger-soft" : "bg-surface-raised"}`}>
              <div className="flex items-center justify-between gap-3"><p className="font-medium">Preview</p><StatusBadge tone={preview.status === "ready" ? "success" : "danger"}>{preview.status}</StatusBadge></div>
              <p className="mt-3 text-sm">{String(preview.impact.summary ?? "Impact gecontroleerd.")}</p>
              <p className="mt-2 break-all font-mono text-xs text-muted">beforeStateHash {preview.beforeStateHash}</p>
              {preview.status === "blocked" ? <p className="mt-2 text-sm text-danger">{String(preview.guardrails.blockReason ?? preview.guardrails.blockCode ?? "Geblokkeerd")}</p> : null}
              {preview.status === "ready" && actionCode === "ACT-LIC-002" ? <label className="mt-4 block"><span className="text-sm font-medium">Typ exact {data.user.displayName}</span><input value={confirmationText} onChange={(event) => setConfirmationText(event.target.value)} className="mt-1 h-10 w-full rounded-control border bg-surface px-3" /></label> : null}
              {preview.status === "ready" ? <Button className="mt-4" loading={executeMutation.isPending} disabled={isDemo || !strongMatches} onClick={execute}>{isDemo ? "Uitvoering niet beschikbaar in demo" : "Bevestigen en uitvoeren"}</Button> : null}
            </div>
          ) : null}

          {run ? <div className="rounded-control border bg-surface-raised p-4"><div className="flex items-center justify-between gap-3"><p className="font-medium">Uitvoering</p><StatusBadge tone={run.status === "succeeded" ? "success" : run.status === "failed" ? "danger" : "attention"}>{run.status}</StatusBadge></div><p className="mt-2 text-sm text-muted">{run.targetResults[0]?.message ?? "Providerjob wordt gevalideerd."}</p></div> : null}
        </CardContent>
      </Card>
    </div>
  );
}
