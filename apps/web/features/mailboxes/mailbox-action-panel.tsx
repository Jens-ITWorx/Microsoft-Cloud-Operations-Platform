"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Play, ShieldCheck } from "lucide-react";
import { FormEvent, useEffect, useState } from "react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { ActionPreview as ActionPreviewPanel, BeforeAfterDiff, ImpactSummary, TypedConfirmation } from "@/components/ui/action-preview";
import { Button } from "@/components/ui/button";
import { CapabilityNotice } from "@/components/ui/capability-notice";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { StatusBadge } from "@/components/ui/status-badge";
import {
  ApiError,
  apiFetch,
  type ActionPreview,
  type ActionRun,
  type MailboxDetail,
  type ObjectCollection,
  type SessionContext,
} from "@/lib/api/client";

interface MailboxActionPanelProps {
  detail: MailboxDetail;
}

const trusteeActions = new Set(["ACT-MBX-001", "ACT-MBX-002", "ACT-MBX-003", "ACT-MBX-004", "ACT-MBX-005", "ACT-MBX-006"]);
const aliasActions = new Set(["ACT-MBX-007", "ACT-MBX-008"]);

export function MailboxActionPanel({ detail }: MailboxActionPanelProps) {
  const queryClient = useQueryClient();
  const mailbox = detail.mailbox;
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const isDemo = session.data?.demo === true;
  const [actionCode, setActionCode] = useState(detail.actions[0]?.code ?? "ACT-MBX-001");
  const [reason, setReason] = useState("");
  const [trusteeExternalId, setTrusteeExternalId] = useState("");
  const [smtpAddress, setSmtpAddress] = useState("");
  const [autoMapping, setAutoMapping] = useState(true);
  const [preview, setPreview] = useState<ActionPreview | null>(null);
  const [confirmationText, setConfirmationText] = useState("");
  const [runId, setRunId] = useState<string | null>(null);
  const selected = detail.actions.find((action) => action.code === actionCode) ?? detail.actions[0];
  const directory = useQuery({
    queryKey: ["mailbox-trustees"],
    queryFn: () => apiFetch<ObjectCollection>("/api/v1/users?pageSize=200&sort=name"),
    enabled: trusteeActions.has(actionCode),
  });
  const previewMutation = useMutation({
    mutationFn: (parameters: Record<string, unknown>) => apiFetch<ActionPreview>("/api/v1/actions/preview", {
      method: "POST",
      body: JSON.stringify({ actionCode, actionVersion: 1, targetIds: [mailbox.id], parameters }),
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
        confirmation: confirmationLevel(preview) === "none"
          ? {}
          : {
              confirmed: true,
              confirmationText: confirmationLevel(preview) === "strong" ? confirmationText : null,
            },
      }),
    }),
    onSuccess: (run) => setRunId(run.id),
  });
  const run = useQuery({
    queryKey: ["mailbox-action-run", runId],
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
      queryClient.invalidateQueries({ queryKey: ["mailbox", mailbox.id] }),
      queryClient.invalidateQueries({ queryKey: ["mailboxes"] }),
    ]);
  }, [mailbox.id, queryClient, run.data?.status, runId]);

  async function submitPreview(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const parameters: Record<string, unknown> = { reason };
    if (trusteeActions.has(actionCode)) {
      parameters.trusteeExternalId = trusteeExternalId;
      if (actionCode === "ACT-MBX-001") parameters.autoMapping = autoMapping;
    }
    if (aliasActions.has(actionCode)) parameters.smtpAddress = smtpAddress;
    await previewMutation.mutateAsync(parameters);
  }

  async function execute() {
    await executeMutation.mutateAsync();
  }

  if (!selected) return null;
  const level = confirmationLevel(preview);
  const strongText = typeof preview?.confirmation.confirmationText === "string"
    ? preview.confirmation.confirmationText
    : mailbox.displayName;
  const strongMatches = level !== "strong" || confirmationText === strongText;

  return (
    <Card aria-label="Mailboxacties">
      <CardHeader icon={<ShieldCheck aria-hidden="true" />} title="Veilige mailboxacties" description="Capability, live refresh, impact, bevestiging, typed Exchangeoperation, validatie en audit worden server-side afgedwongen." />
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

        <CapabilityNotice availability={selected.availability} reason={selected.unavailableReason ?? "Alle server-side voorwaarden zijn aanwezig."} />

        <form className="space-y-4" onSubmit={submitPreview}>
          {trusteeActions.has(actionCode) ? (
            <label className="block">
              <span className="text-sm font-medium">Gebruiker of trustee</span>
              <select required value={trusteeExternalId} onChange={(event) => setTrusteeExternalId(event.target.value)} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm">
                <option value="">Selecteer een tenantgebonden gebruiker</option>
                {directory.data?.items.map((item) => <option key={item.id} value={item.externalId}>{item.displayName} — {item.canonicalName}</option>)}
              </select>
            </label>
          ) : null}
          {actionCode === "ACT-MBX-001" ? (
            <label className="flex items-center gap-2 text-sm"><input type="checkbox" checked={autoMapping} onChange={(event) => setAutoMapping(event.target.checked)} />Automapping aanvragen</label>
          ) : null}
          {aliasActions.has(actionCode) ? (
            <label className="block"><span className="text-sm font-medium">SMTP-alias</span><input type="email" required maxLength={320} value={smtpAddress} onChange={(event) => setSmtpAddress(event.target.value)} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm" placeholder="alias@contoso.example" /></label>
          ) : null}
          <label className="block"><span className="text-sm font-medium">Reden</span><textarea required minLength={5} maxLength={500} value={reason} onChange={(event) => setReason(event.target.value)} rows={3} className="mt-1 w-full rounded-control border bg-surface p-3 text-sm" placeholder="Verwijs naar een goedgekeurd verzoek of incident." /></label>
          <Button type="submit" variant="secondary" loading={previewMutation.isPending} disabled={selected.availability === "unavailable"}>
            <Play size={16} aria-hidden="true" />Impact previewen
          </Button>
        </form>

        {previewMutation.error instanceof ApiError ? <ProblemPanel problem={previewMutation.error.problem} /> : null}
        {preview ? (
          <ActionPreviewPanel
            title="Mailboxactiepreview"
            status={preview.status}
            summary={<><p>{String(preview.impact.summary ?? "Impactanalyse voltooid.")}</p><p className="mt-1 break-all font-mono text-xs">beforeStateHash {preview.beforeStateHash}</p></>}
            beforeAfter={<BeforeAfterDiff before="Exchange live state vastgelegd" after={selected.name} />}
            impact={<ImpactSummary items={[{ label: "Mailbox", value: mailbox.displayName }, { label: "Actie", value: actionCode }, { label: "Risico", value: selected.risk }, { label: "Bevestiging", value: level }]} />}
            checks={[
              { label: "Capability", value: selected.availability, passed: selected.availability === "available" },
              { label: "Exchange refresh", value: preview.beforeStateHash ? "before-state aanwezig" : "ontbreekt", passed: Boolean(preview.beforeStateHash) },
              { label: "Guardrails", value: preview.status, passed: preview.status === "ready" },
              { label: "Previewbinding", value: preview.fingerprint ? "fingerprint aanwezig" : "ontbreekt", passed: Boolean(preview.fingerprint) },
            ]}
          >
            {preview.status === "blocked" ? (
              <div className="mt-2 space-y-1 text-sm text-danger">
                <p>{String(preview.guardrails.blockReason ?? "De server-side guardrail blokkeert deze actie.")}</p>
                <p className="font-mono text-xs">{String(preview.guardrails.blockCode ?? "guardrail.blocked")}</p>
              </div>
            ) : null}
            {preview.status === "ready" && level === "strong" ? <TypedConfirmation expected={strongText} value={confirmationText} onChange={setConfirmationText} /> : null}
            {preview.status === "ready" ? <Button type="button" className="mt-4" loading={executeMutation.isPending} disabled={isDemo || !strongMatches} onClick={execute}>{isDemo ? "Uitvoering niet beschikbaar in demo" : "Bevestigen en uitvoeren"}</Button> : null}
          </ActionPreviewPanel>
        ) : null}
        {executeMutation.error instanceof ApiError ? <ProblemPanel problem={executeMutation.error.problem} /> : null}
        {run.data ? (
          <section aria-live="polite" className="rounded-card border bg-surface-raised p-4">
            <div className="flex items-center justify-between gap-3"><h3 className="font-semibold">Uitvoering</h3><StatusBadge tone={run.data.status === "succeeded" ? "success" : run.data.status === "failed" ? "danger" : "attention"}>{run.data.status}</StatusBadge></div>
            <p className="mt-2 text-sm text-muted">{run.data.targetResults[0]?.message ?? "De typed provideroperation wordt gevalideerd."}</p>
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}

function confirmationLevel(preview: ActionPreview | null): string {
  return typeof preview?.confirmation.level === "string" ? preview.confirmation.level : "standard";
}
