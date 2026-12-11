"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowLeft, CalendarClock, ShieldCheck } from "lucide-react";
import Link from "next/link";
import { FormEvent, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { EvidenceCard } from "@/components/ui/operational-cards";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import {
  ApiError,
  apiFetch,
  type Finding,
  type FindingPatch,
  type SessionContext,
} from "@/lib/api/client";
import { PanelLoading } from "@/components/ui/loading-indicators";

function formatDate(value: string): string {
  return new Intl.DateTimeFormat("nl-BE", { dateStyle: "long", timeStyle: "short" }).format(new Date(value));
}

export function FindingDetail({ findingId }: { findingId: string }) {
  const queryClient = useQueryClient();
  const [status, setStatus] = useState<NonNullable<FindingPatch["status"]>>("inProgress");
  const [reason, setReason] = useState("");
  const [expiresAt, setExpiresAt] = useState("");
  const [control, setControl] = useState("");
  const finding = useQuery({
    queryKey: ["finding", findingId],
    queryFn: () => apiFetch<Finding>(`/api/v1/findings/${findingId}`),
  });
  const session = useQuery({
    queryKey: ["session"],
    queryFn: () => apiFetch<SessionContext>("/api/v1/session"),
  });
  const update = useMutation({
    mutationFn: (patch: FindingPatch) => apiFetch<Finding>(`/api/v1/findings/${findingId}`, {
      method: "PATCH",
      body: JSON.stringify(patch),
    }),
    onSuccess: async (value) => {
      queryClient.setQueryData(["finding", findingId], value);
      await queryClient.invalidateQueries({ queryKey: ["findings"] });
      setReason("");
    },
  });

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (session.data?.demo) return;
    const actorId = session.data?.actor.id;
    if (!actorId) return;
    update.mutate({
      assigneeId: actorId,
      status,
      reason,
      approverId: status === "exception" ? actorId : null,
      expiresAt: status === "exception" && expiresAt ? new Date(expiresAt).toISOString() : null,
      compensatingControls: status === "exception" && control.trim() ? [control.trim()] : [],
    });
  }

  const current = finding.data;
  const isDemo = session.data?.demo === true;
  const error = [finding.error, session.error, update.error]
    .find((value): value is ApiError => value instanceof ApiError);

  return (
    <div className="space-y-6">
      <Link href="/security/findings" className="inline-flex items-center gap-2 text-sm font-medium text-brand hover:underline">
        <ArrowLeft size={16} aria-hidden="true" /> Terug naar findings
      </Link>
      {error ? <ProblemPanel problem={error.problem} actionLabel="Opnieuw laden" onAction={() => void finding.refetch()} /> : null}
      {finding.isPending ? <PanelLoading label="Findingdetail laden…" /> : null}
      {current ? (
        <>
          <PageHeader eyebrow={`${current.ruleCode} · immutable v${current.ruleVersion}`} title={current.title} description={`${current.targetType} · ${current.targetObjectId ?? "tenantniveau"}`} metadata={<div className="flex flex-wrap items-center gap-2">
              <StatusBadge tone={current.severity === "critical" || current.severity === "high" ? "danger" : "attention"}>{current.severity}</StatusBadge>
              <StatusBadge tone={current.status === "resolved" ? "success" : current.status === "unableToVerify" ? "attention" : "neutral"}>{current.status}</StatusBadge>
            </div>} />

          {isDemo ? <DemoReadOnlyNotice description="Evidence en aanbevelingen zijn volledig zichtbaar; workflowstatus en exceptions kunnen in de gastdemo niet worden gewijzigd." /> : null}

          <div className="grid gap-5 lg:grid-cols-[1.4fr_0.6fr]">
            <EvidenceCard title="Evidence" description="Genormaliseerde feiten, bron, dekking, freshness en ontbrekende data; geen token- of secretmateriaal." status={current.status}>
                <dl className="grid gap-4 sm:grid-cols-2">
                  {Object.entries(current.evidence).map(([key, value]) => (
                    <div key={key} className="min-w-0 border-b pb-3">
                      <dt className="text-xs font-medium uppercase tracking-wide text-muted">{key}</dt>
                      <dd className="mt-1 break-words font-mono text-xs leading-6">{typeof value === "string" ? value : JSON.stringify(value)}</dd>
                    </div>
                  ))}
                </dl>
            </EvidenceCard>
            <div className="space-y-5">
              <Card>
                <CardHeader icon={<ShieldCheck aria-hidden="true" />} title="Aanbeveling" />
                <CardContent><p className="text-sm leading-6">{current.recommendation ?? "Geen automatische remediation. Onderzoek de evidence en kies een expliciete vervolgstap."}</p></CardContent>
              </Card>
              <Card>
                <CardHeader icon={<CalendarClock aria-hidden="true" />} title="Detectie" />
                <CardContent>
                  <dl className="space-y-3 text-sm">
                    <div><dt className="text-muted">Eerst gezien</dt><dd>{formatDate(current.firstDetected)}</dd></div>
                    <div><dt className="text-muted">Laatst gezien</dt><dd>{formatDate(current.lastDetected)}</dd></div>
                    <div><dt className="text-muted">Severity-SLA</dt><dd>{formatDate(current.dueAt)}</dd></div>
                  </dl>
                </CardContent>
              </Card>
            </div>
          </div>

          {current.exception ? (
            <Card>
              <CardHeader title="Tijdelijke exception" description={`Status ${current.exception.status}; vervalt ${formatDate(current.exception.expiresAt)}.`} />
              <CardContent className="space-y-2 text-sm">
                <p><span className="font-medium">Reden:</span> {current.exception.reason}</p>
                <p><span className="font-medium">Compensating controls:</span> {current.exception.compensatingControls.join(", ")}</p>
                <p className="text-muted">Review uiterlijk {formatDate(current.exception.reviewAt)}. Na expiry heropent een nog aanwezige finding automatisch.</p>
              </CardContent>
            </Card>
          ) : null}

          {!isDemo ? <Card>
            <CardHeader title="Workflowstatus wijzigen" description="De backend valideert status, reden en exceptionvoorwaarden; de UI is geen securityboundary." />
            <CardContent>
              <form onSubmit={submit} className="grid gap-4 md:grid-cols-2">
                <label className="text-sm font-medium">Nieuwe status
                  <select value={status} onChange={(event) => setStatus(event.target.value as NonNullable<FindingPatch["status"]>)} className="mt-1 block h-10 w-full rounded-control border bg-surface px-3">
                    <option value="assigned">assigned</option><option value="inProgress">inProgress</option><option value="exception">exception</option>
                  </select>
                </label>
                <label className="text-sm font-medium">Reden
                  <input required minLength={5} maxLength={1000} value={reason} onChange={(event) => setReason(event.target.value)} className="mt-1 block h-10 w-full rounded-control border bg-surface px-3" />
                </label>
                {status === "exception" ? (
                  <>
                    <label className="text-sm font-medium">Vervalt op
                      <input required type="datetime-local" value={expiresAt} onChange={(event) => setExpiresAt(event.target.value)} className="mt-1 block h-10 w-full rounded-control border bg-surface px-3" />
                    </label>
                    <label className="text-sm font-medium">Compensating control
                      <input required value={control} onChange={(event) => setControl(event.target.value)} className="mt-1 block h-10 w-full rounded-control border bg-surface px-3" />
                    </label>
                  </>
                ) : null}
                <div className="md:col-span-2">
                  <Button type="submit" loading={update.isPending} disabled={!session.data}>Wijziging vastleggen</Button>
                </div>
              </form>
            </CardContent>
          </Card> : null}
        </>
      ) : null}
    </div>
  );
}
