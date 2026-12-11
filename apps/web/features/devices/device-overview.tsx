"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Activity,
  Laptop,
  ListRestart,
  RefreshCw,
  RotateCw,
  ShieldCheck,
} from "lucide-react";
import { FormEvent, useState } from "react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { ObjectTabs } from "@/components/ui/object-tabs";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import {
  ApiError,
  apiFetch,
  type ActionDefinitionSummary,
  type ActionPreview,
  type ActionRun,
  type DeviceSnapshot,
  type IdentityGovernanceItem,
  type IdentityGovernanceSyncBatch,
  type SessionContext,
} from "@/lib/api/client";
import { InlineLoading } from "@/components/ui/loading-indicators";

const queryKey = ["devices"];
const terminalStates = new Set(["succeeded", "failed", "partiallySucceeded", "cancelled"]);
function tone(value: string): "success" | "attention" | "danger" | "neutral" {
  if (["available", "connected", "recent", "succeeded", "active", "healthy", "low", "compliant", "enrolled", "published"].includes(value)) return "success";
  if (["readOnly", "degraded", "queued", "running", "stale", "medium", "unknown", "pendingExternal", "pending"].includes(value)) return "attention";
  if (["unavailable", "failed", "partiallySucceeded", "high", "critical", "attention", "noncompliant"].includes(value)) return "danger";
  return "neutral";
}

function valueText(value: unknown): string {
  if (value === null || value === undefined || value === "") return "onbekend";
  if (typeof value === "boolean") return value ? "ja" : "nee";
  if (typeof value === "string" || typeof value === "number") return String(value);
  if (Array.isArray(value)) return `${value.length} resultaat${value.length === 1 ? "" : "en"}`;
  return JSON.stringify(value);
}

function visibleProperties(item: IdentityGovernanceItem): [string, unknown][] {
  const blocked = /(secret|token|password|credential|recoverykey|hardwarehash|productkey|packagecontent|icon)$/i;
  const preferred = [
    "deviceName",
    "operatingSystem",
    "osVersion",
    "complianceState",
    "isEncrypted",
    "lastSyncDateTime",
    "userPrincipalName",
    "serialNumber",
    "managedDeviceOwnerType",
    "managementState",
    "deviceId",
    "trustType",
    "isManaged",
    "groupTag",
    "enrollmentState",
    "managedDeviceId",
    "publisher",
    "publishingState",
    "lastModifiedDateTime",
    "version",
    "actionState",
    "lastRequestedAction",
    "physicalCompletion",
  ];
  const selected = preferred.filter((key) => Object.hasOwn(item.properties, key) && !blocked.test(key));
  const remaining = Object.keys(item.properties)
    .filter((key) => !selected.includes(key) && !blocked.test(key))
    .slice(0, Math.max(0, 10 - selected.length));
  return [...selected, ...remaining].slice(0, 12).map((key) => [key, item.properties[key]]);
}

function confirmationLevel(preview: ActionPreview | null): string {
  return typeof preview?.confirmation.level === "string" ? preview.confirmation.level : "standard";
}

function DeviceActionPanel({
  device,
  actions,
  isDemo,
}: {
  device: IdentityGovernanceItem;
  actions: ActionDefinitionSummary[];
  isDemo: boolean;
}) {
  const queryClient = useQueryClient();
  const [actionCode, setActionCode] = useState(actions[0]?.code ?? "ACT-DEVICE-001");
  const [reason, setReason] = useState("");
  const [preview, setPreview] = useState<ActionPreview | null>(null);
  const [confirmationText, setConfirmationText] = useState("");
  const [runId, setRunId] = useState<string | null>(null);
  const selected = actions.find((action) => action.code === actionCode) ?? actions[0];
  const previewMutation = useMutation({
    mutationFn: () => apiFetch<ActionPreview>("/api/v1/actions/preview", {
      method: "POST",
      body: JSON.stringify({
        actionCode,
        actionVersion: 1,
        targetIds: [device.id],
        parameters: { reason },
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
          confirmationText: confirmationLevel(preview) === "strong" ? confirmationText : null,
        },
      }),
    }),
    onSuccess: (run) => setRunId(run.id),
  });
  const run = useQuery({
    queryKey: ["device-action-run", runId],
    queryFn: () => apiFetch<ActionRun>(`/api/v1/action-runs/${runId}`),
    enabled: Boolean(runId),
    refetchInterval: (query) => {
      const status = query.state.data?.status;
      return status && ["succeeded", "pendingExternal", "failed"].includes(status) ? false : 700;
    },
  });

  if (!selected) return null;
  const level = confirmationLevel(preview);
  const strongText = typeof preview?.confirmation.confirmationText === "string"
    ? preview.confirmation.confirmationText
    : "";

  async function submitPreview(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    await previewMutation.mutateAsync();
  }

  async function execute() {
    await executeMutation.mutateAsync();
    await queryClient.invalidateQueries({ queryKey });
  }

  return (
    <details className="mt-4 rounded-control border bg-surface">
      <summary className="cursor-pointer px-4 py-3 text-sm font-medium">Veilige remote action</summary>
      <div className="space-y-4 border-t p-4">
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
            {actions.map((action) => <option key={action.code} value={action.code}>{action.name}</option>)}
          </select>
        </label>
        <div className="rounded-control border bg-surface-raised p-3 text-sm">
          <div className="flex items-center justify-between gap-3">
            <span className="font-medium">Backend capability</span>
            <StatusBadge tone={tone(selected.availability)}>{selected.availability}</StatusBadge>
          </div>
          <p className="mt-2 text-muted">{selected.unavailableReason ?? "Alle provider-, permission-, rol-, licentie- en modevoorwaarden zijn aanwezig."}</p>
        </div>
        <form className="space-y-3" onSubmit={submitPreview}>
          <label className="block">
            <span className="text-sm font-medium">Reden</span>
            <textarea
              required
              minLength={5}
              maxLength={500}
              value={reason}
              onChange={(event) => setReason(event.target.value)}
              className="mt-1 min-h-20 w-full rounded-control border bg-surface p-3 text-sm"
              placeholder="Verwijs naar een goedgekeurd verzoek of incident."
            />
          </label>
          <Button type="submit" size="sm" variant="secondary" loading={previewMutation.isPending} disabled={selected.availability === "unavailable"}>
            {actionCode === "ACT-DEVICE-001" ? <RefreshCw size={16} aria-hidden="true" /> : <ListRestart size={16} aria-hidden="true" />}
            Impact previewen
          </Button>
        </form>
        {previewMutation.error instanceof ApiError ? <ProblemPanel problem={previewMutation.error.problem} /> : null}
        {preview ? (
          <section aria-label="Device action preview" className={`rounded-control border p-4 ${preview.status === "blocked" ? "border-danger bg-danger-soft" : "bg-surface-raised"}`}>
            <div className="flex items-center justify-between gap-3">
              <p className="font-medium">Preview</p>
              <StatusBadge tone={tone(preview.status)}>{preview.status}</StatusBadge>
            </div>
            <p className="mt-2 text-sm">{String(preview.impact.summary ?? "Impactanalyse voltooid.")}</p>
            <p className="mt-2 text-sm text-warning">Graph-acceptatie is eventual en bewijst geen fysiek devicecontact of herstart.</p>
            {level === "strong" ? (
              <label className="mt-3 block">
                <span className="text-sm font-medium">Typ exact: {strongText}</span>
                <input value={confirmationText} onChange={(event) => setConfirmationText(event.target.value)} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm" />
              </label>
            ) : null}
            <div className="mt-3 flex flex-wrap gap-2">
              {preview.status === "ready" ? (
                <Button type="button" size="sm" loading={executeMutation.isPending} disabled={isDemo || (level === "strong" && confirmationText !== strongText)} onClick={execute}>
                  Bevestigen en uitvoeren
                </Button>
              ) : null}
              <Button type="button" size="sm" variant="secondary" onClick={() => { setPreview(null); setRunId(null); setConfirmationText(""); }}>
                Annuleren
              </Button>
            </div>
          </section>
        ) : null}
        {executeMutation.error instanceof ApiError ? <ProblemPanel problem={executeMutation.error.problem} /> : null}
        {run.data ? (
          <section aria-live="polite" className="rounded-control border bg-surface-raised p-4">
            <div className="flex items-center justify-between gap-3">
              <p className="font-medium">Uitvoering</p>
              <StatusBadge tone={tone(run.data.status)}>{run.data.status}</StatusBadge>
            </div>
            <p className="mt-2 text-sm text-muted">{run.data.targetResults[0]?.message ?? "De typed provideroperation wordt verwerkt."}</p>
          </section>
        ) : null}
      </div>
    </details>
  );
}

export function DeviceOverview() {
  const queryClient = useQueryClient();
  const [selected, setSelected] = useState("managed");
  const [visibleCount, setVisibleCount] = useState(6);
  const [actionDeviceId, setActionDeviceId] = useState<string | null>(null);
  const snapshot = useQuery({
    queryKey,
    queryFn: () => apiFetch<DeviceSnapshot>("/api/v1/devices"),
    refetchInterval: (query) =>
      query.state.data?.sections.some((section) =>
        section.runs.some((run) => !terminalStates.has(run.status)),
      )
        ? 500
        : 30_000,
  });
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const isDemo = session.data?.demo === true;
  const sync = useMutation({
    mutationFn: (sections: string[]) =>
      apiFetch<IdentityGovernanceSyncBatch>("/api/v1/devices/sync", {
        method: "POST",
        body: JSON.stringify({ sections }),
      }),
    onSuccess: async () => queryClient.invalidateQueries({ queryKey }),
  });
  const sections = snapshot.data?.sections ?? [];
  const active = sections.find((section) => section.code === selected) ?? sections[0];
  const itemCount = sections.reduce((total, section) => total + section.totalItems, 0);
  const unavailableCount = sections.filter((section) => section.availability === "unavailable").length;
  const activeRuns = sections.flatMap((section) => section.runs).filter((run) => !terminalStates.has(run.status)).length;
  const error = [snapshot.error, sync.error].find(
    (value): value is ApiError => value instanceof ApiError,
  );

  return (
    <div className="space-y-8">
      <PageHeader
        eyebrow="Devices · Microsoft Intune"
        title="Apparaten, compliance en veilige acties"
        description="Managed devices, compliance, encryptie, Autopilot, configuraties en apps. Recovery keys, hardware hashes, product keys, packages en providertokens bestaan niet in dit browsercontract."
        actions={<Button onClick={() => sync.mutate([])} loading={sync.isPending} disabled={isDemo}>
          <RefreshCw size={17} aria-hidden="true" /> Alle collecties vernieuwen
        </Button>}
      />

      <SummaryStrip items={[
        { label: "Geïnventariseerd", value: itemCount, detail: `${sections.length} allowlisted collecties`, icon: Laptop, tone: "brand" },
        { label: "Beschikbare collecties", value: `${sections.length - unavailableCount}/${sections.length || 0}`, detail: unavailableCount ? `${unavailableCount} providerbeperkt` : "Geen geblokkeerde collectie", icon: ShieldCheck, tone: unavailableCount ? "warning" : "success" },
        { label: "Actieve runs", value: activeRuns, detail: "Persistente collectoruitvoering", icon: Activity, tone: activeRuns ? "brand" : "neutral" },
        { label: "Safe actions", value: snapshot.data?.safeActions.length ?? 0, detail: "Typed, preview- en capabilitygebonden", icon: ListRestart, tone: "warning" },
      ]} />

      {error ? <ProblemPanel problem={error.problem} actionLabel="Opnieuw laden" onAction={() => void snapshot.refetch()} /> : null}

      {snapshot.data ? (
        <Card>
          <CardHeader title={snapshot.data.provider.displayName} description={snapshot.data.provider.diagnostics[0] ?? "Nog geen providerdiagnostiek."} />
          <CardContent className="flex flex-wrap items-center gap-2">
            <StatusBadge tone={tone(snapshot.data.provider.status)}>{snapshot.data.provider.status}</StatusBadge>
            <span className="text-sm text-muted">Graph login autoriseert niet automatisch Intune reads of remote actions.</span>
          </CardContent>
        </Card>
      ) : null}

      <ObjectTabs
        label="Devices collecties"
        activeTab={active?.code ?? selected}
        onChange={(value) => { setSelected(value); setVisibleCount(6); setActionDeviceId(null); }}
        tabs={sections.map((section) => ({
          id: section.code,
          label: section.displayName,
          badge: <><span className="text-xs text-muted">{section.totalItems} objecten</span><StatusBadge tone={tone(section.availability)}>{section.availability}</StatusBadge></>,
        }))}
      />

      {active ? (
        <Card>
          <div className="flex flex-wrap items-start justify-between gap-4 border-b p-5">
            <div className="max-w-4xl">
              <h2 className="font-semibold">{active.displayName}</h2>
              <p className="mt-1 text-sm text-muted">{active.explanation}</p>
              <p className="mt-2 text-sm text-muted">{active.coverageNote}</p>
              <p className="mt-2 font-mono text-xs text-muted">{active.capabilityCode} · {active.reasonCode ?? "alle voorwaarden aanwezig"}</p>
            </div>
            <Button size="sm" variant="secondary" loading={sync.isPending} disabled={isDemo} onClick={() => sync.mutate([active.code])}>
              <RotateCw size={16} aria-hidden="true" /> Collectie vernieuwen
            </Button>
          </div>
          <CardContent className="space-y-5">
            <div className="flex flex-wrap gap-2">
              {active.requiredConditions.map((condition) => <StatusBadge key={condition} tone="neutral">{condition}</StatusBadge>)}
            </div>
            {active.items.length === 0 ? (
              <div className="rounded-control border border-dashed p-6 text-center">
                <p className="font-medium">Nog geen gecachete metadata</p>
                <p className="mt-2 text-sm text-muted">Start deze collector; provider- en capabilityfouten blijven section-local zichtbaar.</p>
              </div>
            ) : (
              <div className="grid gap-3 xl:grid-cols-2">
                {active.items.slice(0, visibleCount).map((item) => (
                  <article key={item.id} className="rounded-card border bg-surface-raised p-4">
                    <div className="flex flex-wrap items-start justify-between gap-3">
                      <div>
                        <p className="break-words font-medium">{item.displayName}</p>
                        <p className="mt-1 font-mono text-xs text-muted">{item.objectType}</p>
                      </div>
                      <div className="flex gap-2">
                        <StatusBadge tone={tone(item.health ?? "unknown")}>{item.health ?? "unknown"}</StatusBadge>
                        <StatusBadge tone={tone(item.risk ?? "unknown")}>{item.risk ?? "unknown"}</StatusBadge>
                      </div>
                    </div>
                    <dl className="mt-4 grid gap-3 text-sm sm:grid-cols-2">
                      {visibleProperties(item).slice(0, 6).map(([key, value]) => (
                        <div key={key} className="min-w-0">
                          <dt className="text-xs font-medium text-muted">{key}</dt>
                          <dd className="mt-1 break-words">{valueText(value)}</dd>
                        </div>
                      ))}
                    </dl>
                    <p className="mt-4 text-xs text-muted">{item.freshness.state} · verzameld {item.freshness.collectedAt ? new Date(item.freshness.collectedAt).toLocaleString("nl-BE") : "onbekend"}</p>
                    {item.objectType === "device.managed" && snapshot.data ? <div className="mt-4"><Button size="sm" variant="secondary" onClick={() => setActionDeviceId((current) => current === item.id ? null : item.id)}>{actionDeviceId === item.id ? "Acties sluiten" : "Veilige acties openen"}</Button>{actionDeviceId === item.id ? <DeviceActionPanel device={item} actions={snapshot.data.safeActions} isDemo={isDemo} /> : null}</div> : null}
                  </article>
                ))}
              </div>
            )}
            {active.items.length > visibleCount ? <div className="flex justify-center"><Button variant="secondary" onClick={() => setVisibleCount((count) => count + 6)}>Meer apparaten tonen ({active.items.length - visibleCount} resterend)</Button></div> : null}
            {active.runs.length > 0 ? (
              <div>
                <h3 className="font-medium">Persistente runs</h3>
                <div className="mt-3 flex flex-wrap gap-2">
                  {active.runs.slice(0, 6).map((run) => <StatusBadge key={run.id} tone={tone(run.status)}>{run.scope} · {run.status}</StatusBadge>)}
                </div>
              </div>
            ) : null}
          </CardContent>
        </Card>
      ) : snapshot.isPending ? <InlineLoading label="Devices-inventory laden…" /> : null}
    </div>
  );
}
