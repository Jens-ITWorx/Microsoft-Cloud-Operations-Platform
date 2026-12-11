"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  ArchiveRestore,
  Braces,
  CheckCircle2,
  FileClock,
  GitCompareArrows,
  Play,
  RefreshCw,
  RotateCcw,
  ShieldCheck,
} from "lucide-react";
import { FormEvent, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { StatusBadge } from "@/components/ui/status-badge";
import {
  ApiError,
  apiFetch,
  type ConfigurationBaseline,
  type ConfigurationBaselineManifest,
  type ConfigurationDrift,
  type ConfigurationRecoveryPreview,
  type ConfigurationRecoveryRun,
  type ConfigurationRecoverySnapshot,
  type ConfigurationSnapshotMetadata,
  type RecoveryPlaybookRun,
} from "@/lib/api/client";
import { useSessionAccess } from "@/lib/session/use-session-access";
import { InlineLoading } from "@/components/ui/loading-indicators";

const queryKey = ["configuration-recovery"] as const;
const terminalRunStates = new Set([
  "succeeded",
  "failed",
  "cancelled",
]);

function tone(value: string): "success" | "attention" | "danger" | "neutral" {
  if (["available", "complete", "approved", "inSync", "succeeded", "recent", "connected", "mockControlled"].includes(value)) return "success";
  if (["readOnly", "draft", "waiting", "running", "stale", "configurationDrift", "unapprovedDrift"].includes(value)) return "attention";
  if (["unavailable", "failed", "cancelled", "driftDetected", "critical", "high"].includes(value)) return "danger";
  return "neutral";
}

function shortHash(value: string | null | undefined) {
  return value ? `${value.slice(0, 12)}…` : "—";
}

function date(value: string | null | undefined) {
  return value ? new Intl.DateTimeFormat("nl-BE", { dateStyle: "medium", timeStyle: "short" }).format(new Date(value)) : "—";
}

export function ConfigurationRecoveryOverview() {
  const queryClient = useQueryClient();
  const { isDemo } = useSessionAccess();
  const [selectedProfile, setSelectedProfile] = useState("identity-access");
  const [selectedSnapshotId, setSelectedSnapshotId] = useState("");
  const [selectedBaselineId, setSelectedBaselineId] = useState("");
  const [selectedCurrentSnapshotId, setSelectedCurrentSnapshotId] = useState("");
  const [selectedDriftId, setSelectedDriftId] = useState("");
  const [preview, setPreview] = useState<ConfigurationRecoveryPreview | null>(null);
  const [confirmation, setConfirmation] = useState("");
  const [scenario, setScenario] = useState("standard");
  const [manifest, setManifest] = useState<ConfigurationBaselineManifest | null>(null);
  const [defaultReviewDate] = useState(() =>
    new Date(Date.now() + 30 * 86_400_000).toISOString().slice(0, 10),
  );

  const overview = useQuery({
    queryKey,
    queryFn: () =>
      apiFetch<ConfigurationRecoverySnapshot>("/api/v1/configuration/recovery"),
    refetchInterval: (query) =>
      query.state.data?.recoveryRuns.some(
        (run) => !terminalRunStates.has(run.status),
      )
        ? 750
        : 30_000,
  });
  const refresh = async () => queryClient.invalidateQueries({ queryKey });

  const capture = useMutation({
    mutationFn: (input: { scenario: "current" | "configurationDrift" }) =>
      apiFetch<ConfigurationSnapshotMetadata>("/api/v1/configuration/snapshots", {
        method: "POST",
        body: JSON.stringify({
          profileCode: selectedProfile,
          scenario: input.scenario,
          retainUntil: new Date(Date.now() + 90 * 86_400_000).toISOString(),
        }),
      }),
    onSuccess: async (snapshot, input) => {
      if (input.scenario === "current") setSelectedSnapshotId(snapshot.id);
      setSelectedCurrentSnapshotId(snapshot.id);
      await refresh();
    },
  });
  const createBaseline = useMutation({
    mutationFn: (input: { snapshotId: string; name: string; reviewAt: string }) =>
      apiFetch<ConfigurationBaseline>("/api/v1/configuration/baselines", {
        method: "POST",
        body: JSON.stringify(input),
      }),
    onSuccess: async (baseline) => {
      setSelectedBaselineId(baseline.id);
      await refresh();
    },
  });
  const approveBaseline = useMutation({
    mutationFn: (baseline: ConfigurationBaseline) =>
      apiFetch<ConfigurationBaseline>(
        `/api/v1/configuration/baselines/${baseline.id}/approval`,
        {
          method: "PUT",
          body: JSON.stringify({
            reason: "Approved after provider-, impact-, emergency-access- and recovery review.",
            rowVersion: baseline.rowVersion,
          }),
        },
      ),
    onSuccess: refresh,
  });
  const exportManifest = useMutation({
    mutationFn: (baselineId: string) =>
      apiFetch<ConfigurationBaselineManifest>(
        `/api/v1/configuration/baselines/${baselineId}/manifest`,
      ),
    onSuccess: setManifest,
  });
  const evaluateDrift = useMutation({
    mutationFn: (input: { baselineId: string; currentSnapshotId: string }) =>
      apiFetch<ConfigurationDrift>("/api/v1/configuration/drifts", {
        method: "POST",
        body: JSON.stringify(input),
      }),
    onSuccess: async (drift) => {
      setSelectedDriftId(drift.id);
      setPreview(null);
      await refresh();
    },
  });
  const previewRecovery = useMutation({
    mutationFn: (driftId: string) =>
      apiFetch<ConfigurationRecoveryPreview>(
        "/api/v1/configuration/recovery/previews",
        {
          method: "POST",
          body: JSON.stringify({ driftId, canaryPercent: 25 }),
        },
      ),
    onSuccess: (value) => {
      setPreview(value);
      setConfirmation("");
    },
  });
  const executeRecovery = useMutation({
    mutationFn: (value: ConfigurationRecoveryPreview) =>
      apiFetch<ConfigurationRecoveryRun>("/api/v1/configuration/recovery/runs", {
        method: "POST",
        body: JSON.stringify({
          previewId: value.id,
          fingerprint: value.fingerprint,
          confirmationText: confirmation,
          scenario,
          idempotencyKey: `configuration-recovery-${crypto.randomUUID()}`,
        }),
      }),
    onSuccess: async () => {
      setPreview(null);
      setConfirmation("");
      await refresh();
    },
  });
  const transitionRun = useMutation({
    mutationFn: (input: {
      run: ConfigurationRecoveryRun;
      transition: "resume" | "cancel" | "retry";
    }) =>
      apiFetch<ConfigurationRecoveryRun>(
        `/api/v1/configuration/recovery/runs/${input.run.id}/${input.transition}`,
        {
          method: "POST",
          body: JSON.stringify({
            rowVersion: input.run.rowVersion,
            reason: `Operator requested ${input.transition} after reviewing persisted recovery evidence.`,
          }),
        },
      ),
    onSuccess: refresh,
  });
  const startPlaybook = useMutation({
    mutationFn: (playbookCode: string) =>
      apiFetch<RecoveryPlaybookRun>("/api/v1/recovery/playbook-runs", {
        method: "POST",
        body: JSON.stringify({
          playbookCode,
          rtoMinutes: 60,
          rpoMinutes: 15,
        }),
      }),
    onSuccess: refresh,
  });
  const checkpointPlaybook = useMutation({
    mutationFn: (run: RecoveryPlaybookRun) => {
      const next = run.steps.find((step) => step.status === "pending");
      if (!next) throw new Error("Geen pending checkpoint beschikbaar.");
      return apiFetch<RecoveryPlaybookRun>(
        `/api/v1/recovery/playbook-runs/${run.id}/checkpoint`,
        {
          method: "PUT",
          body: JSON.stringify({
            stepCode: next.code,
            result: "passed",
            evidenceReference: `run:${run.id}:${next.code}`,
            note: "Checkpoint handmatig gevalideerd met niet-gevoelige operationele evidence.",
            actualRecoveryMinutes: next.code === "report" ? 42 : null,
            rowVersion: run.rowVersion,
          }),
        },
      );
    },
    onSuccess: refresh,
  });
  const cancelPlaybook = useMutation({
    mutationFn: (run: RecoveryPlaybookRun) =>
      apiFetch<RecoveryPlaybookRun>(
        `/api/v1/recovery/playbook-runs/${run.id}/cancel`,
        {
          method: "POST",
          body: JSON.stringify({
            rowVersion: run.rowVersion,
            reason: "Operator cancelled the non-destructive recovery readiness run.",
          }),
        },
      ),
    onSuccess: refresh,
  });

  const data = overview.data;
  const profile = data?.profiles.find((item) => item.code === selectedProfile);
  const snapshots =
    data?.snapshots.filter((item) => item.profileCode === selectedProfile) ?? [];
  const baselines =
    data?.baselines.filter((item) => item.profileCode === selectedProfile) ?? [];
  const approvedBaselines = baselines.filter((item) => item.status === "approved");
  const drifts =
    data?.drifts.filter((item) =>
      baselines.some((baseline) => baseline.id === item.baselineId),
    ) ?? [];
  const errors = [
    overview.error,
    capture.error,
    createBaseline.error,
    approveBaseline.error,
    exportManifest.error,
    evaluateDrift.error,
    previewRecovery.error,
    executeRecovery.error,
    transitionRun.error,
    startPlaybook.error,
    checkpointPlaybook.error,
    cancelPlaybook.error,
  ].filter((error): error is ApiError => error instanceof ApiError);

  function submitBaseline(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isDemo) return;
    const form = new FormData(event.currentTarget);
    createBaseline.mutate({
      snapshotId: String(form.get("snapshotId") ?? ""),
      name: String(form.get("name") ?? ""),
      reviewAt: new Date(String(form.get("reviewAt") ?? "")).toISOString(),
    });
  }

  return (
    <div className="space-y-8">
      <header className="flex flex-col gap-4 border-b pb-6 lg:flex-row lg:items-end lg:justify-between">
        <div className="max-w-4xl">
          <p className="text-sm font-semibold uppercase tracking-[0.12em] text-brand">
            Configuration &amp; Recovery
          </p>
          <h1 className="mt-1 text-3xl font-semibold tracking-tight sm:text-4xl">
            Versleutelde baselines, verklaarbare drift en gecontroleerd herstel
          </h1>
          <p className="mt-3 leading-7 text-muted">
            Snapshots blijven server-side versleuteld. Live Microsoft-restore is
            fail-closed; alleen de mockprovider bewijst preview, canary,
            compensatie, retry en post-validatie.
          </p>
        </div>
        <Button
          variant="secondary"
          onClick={() => void overview.refetch()}
          loading={overview.isFetching}
        >
          <RefreshCw size={17} aria-hidden="true" /> Vernieuwen
        </Button>
      </header>

      {isDemo ? <DemoReadOnlyNotice description="Bestaande snapshots, baselines, drift en herstelruns blijven zichtbaar; captures, approvals, restores en playbookchecks zijn uitgeschakeld." /> : null}

      {errors[0] ? (
        <ProblemPanel
          problem={errors[0].problem}
          actionLabel="Opnieuw laden"
          onAction={() => void overview.refetch()}
        />
      ) : null}

      {overview.isLoading ? (
        <Card aria-live="polite">
          <CardContent>
            <InlineLoading label="Configurationstatus laden…" />
          </CardContent>
        </Card>
      ) : null}

      <section
        aria-label="Configurationprofielen"
        className="grid gap-3 md:grid-cols-2 xl:grid-cols-4"
      >
        {data?.profiles.map((item) => (
          <button
            type="button"
            key={item.code}
            aria-pressed={selectedProfile === item.code}
            onClick={() => {
              setSelectedProfile(item.code);
              setSelectedSnapshotId("");
              setSelectedBaselineId("");
              setSelectedCurrentSnapshotId("");
              setSelectedDriftId("");
              setPreview(null);
              setManifest(null);
            }}
            className={`rounded-card border p-4 text-left shadow-sm transition ${
              selectedProfile === item.code
                ? "border-brand bg-brand-soft"
                : "bg-surface hover:bg-surface-raised"
            }`}
          >
            <span className="font-semibold">{item.displayName}</span>
            <span className="mt-3 flex flex-wrap gap-2">
              <StatusBadge tone={tone(item.captureAvailability)}>
                capture {item.captureAvailability}
              </StatusBadge>
              <StatusBadge tone={tone(item.restoreAvailability)}>
                restore {item.restoreAvailability}
              </StatusBadge>
            </span>
            <span className="mt-3 block text-sm text-muted">
              {item.currentItemCount} objecten · {item.providerCode}
            </span>
          </button>
        ))}
      </section>

      {profile ? (
        <Card>
          <CardHeader
            title={`${profile.displayName}: capabilitydiagnostiek`}
            description={profile.captureExplanation}
            icon={<ShieldCheck size={19} aria-hidden="true" />}
          />
          <CardContent className="space-y-3">
            <div className="flex flex-wrap gap-2">
              <StatusBadge tone={tone(profile.captureAvailability)}>
                capture {profile.captureAvailability}
              </StatusBadge>
              <StatusBadge tone={tone(profile.restoreAvailability)}>
                restore {profile.restoreAvailability}
              </StatusBadge>
              <StatusBadge tone={tone(profile.restoreSupport)}>
                {profile.restoreSupport}
              </StatusBadge>
              <StatusBadge tone={tone(profile.freshness.state)}>
                freshness {profile.freshness.state}
              </StatusBadge>
            </div>
            <p className="text-sm leading-6 text-muted">
              {profile.restoreExplanation}
            </p>
            <p className="font-mono text-xs text-muted">
              {profile.readCapabilityCode} · {profile.objectTypes.join(", ")}
            </p>
          </CardContent>
        </Card>
      ) : null}

      <div className="grid gap-6 xl:grid-cols-2">
        <Card>
          <CardHeader
            title="1. Snapshot en immutable baseline"
            description="Capture normaliseert volatile providerdata en bewaart uitsluitend een encrypted payload en metadata."
            icon={<FileClock size={19} aria-hidden="true" />}
          />
          <CardContent className="space-y-5">
            <Button
              onClick={() => capture.mutate({ scenario: "current" })}
              loading={capture.isPending}
              disabled={isDemo || profile?.captureAvailability === "unavailable"}
            >
              Current snapshot vastleggen
            </Button>
            {snapshots.length ? (
              <div className="overflow-x-auto">
                <table className="w-full text-left text-sm">
                  <thead className="text-muted">
                    <tr>
                      <th className="pb-2">Bron</th>
                      <th className="pb-2">Items</th>
                      <th className="pb-2">Hash</th>
                      <th className="pb-2">Captured</th>
                    </tr>
                  </thead>
                  <tbody>
                    {snapshots.slice(0, 8).map((snapshot) => (
                      <tr key={snapshot.id} className="border-t">
                        <td className="py-2">{snapshot.sourceMode}</td>
                        <td className="py-2">{snapshot.itemCount}</td>
                        <td className="py-2 font-mono">{shortHash(snapshot.contentHash)}</td>
                        <td className="py-2">{date(snapshot.capturedAt)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            ) : (
              <p className="text-sm text-muted">Nog geen snapshots voor dit profiel.</p>
            )}
            <form className="grid gap-3" onSubmit={submitBaseline}>
              <label className="grid gap-1 text-sm" htmlFor="baseline-snapshot">
                Snapshot
                <select
                  id="baseline-snapshot"
                  name="snapshotId"
                  required
                  value={selectedSnapshotId}
                  onChange={(event) => setSelectedSnapshotId(event.target.value)}
                  className="h-10 rounded-control border bg-surface px-3"
                >
                  <option value="">Kies snapshot</option>
                  {snapshots.map((snapshot) => (
                    <option key={snapshot.id} value={snapshot.id}>
                      {snapshot.sourceMode} · {date(snapshot.capturedAt)}
                    </option>
                  ))}
                </select>
              </label>
              <label className="grid gap-1 text-sm" htmlFor="baseline-name">
                Baselinenaam
                <input
                  id="baseline-name"
                  name="name"
                  required
                  minLength={3}
                  defaultValue={`${profile?.displayName ?? "Configuration"} production baseline`}
                  className="h-10 rounded-control border bg-surface px-3"
                />
              </label>
              <label className="grid gap-1 text-sm" htmlFor="baseline-review">
                Reviewdatum
                <input
                  id="baseline-review"
                  name="reviewAt"
                  type="date"
                  required
                  defaultValue={defaultReviewDate}
                  className="h-10 rounded-control border bg-surface px-3"
                />
              </label>
              <Button type="submit" loading={createBaseline.isPending} disabled={isDemo}>
                Baseline draft maken
              </Button>
            </form>
            {baselines.map((baseline) => (
              <div
                key={baseline.id}
                className="flex flex-wrap items-center justify-between gap-3 rounded-control border p-3"
              >
                <button
                  type="button"
                  className="text-left"
                  onClick={() => setSelectedBaselineId(baseline.id)}
                >
                  <span className="block font-medium">
                    {baseline.name} v{baseline.version}
                  </span>
                  <span className="font-mono text-xs text-muted">
                    {shortHash(baseline.contentHash)}
                  </span>
                </button>
                <div className="flex flex-wrap gap-2">
                  <StatusBadge tone={tone(baseline.status)}>
                    {baseline.status}
                  </StatusBadge>
                  {baseline.status === "draft" ? (
                    <Button
                      size="sm"
                      onClick={() => approveBaseline.mutate(baseline)}
                      loading={approveBaseline.isPending}
                      disabled={isDemo}
                    >
                      Goedkeuren
                    </Button>
                  ) : null}
                  <Button
                    size="sm"
                    variant="secondary"
                    onClick={() => exportManifest.mutate(baseline.id)}
                  >
                    Manifest
                  </Button>
                </div>
              </div>
            ))}
            {manifest ? (
              <div className="rounded-control border bg-surface-raised p-3 text-sm">
                <p className="font-medium">Policy-as-code manifest</p>
                <p className="mt-1 font-mono text-xs">
                  {manifest.schemaVersion} · {shortHash(manifest.contentHash)}
                </p>
                <p className="mt-2 text-muted">
                  {manifest.selectors.join(", ")} ·{" "}
                  {manifest.requiredCapabilities.join(", ")}
                </p>
              </div>
            ) : null}
          </CardContent>
        </Card>

        <Card>
          <CardHeader
            title="2. Semantische drift en frozen preview"
            description="Alleen hashes en begrensde paden verlaten de encrypted snapshotboundary."
            icon={<GitCompareArrows size={19} aria-hidden="true" />}
          />
          <CardContent className="space-y-4">
            <label className="grid gap-1 text-sm" htmlFor="drift-baseline">
              Approved baseline
              <select
                id="drift-baseline"
                value={selectedBaselineId}
                onChange={(event) => setSelectedBaselineId(event.target.value)}
                className="h-10 rounded-control border bg-surface px-3"
              >
                <option value="">Kies approved baseline</option>
                {approvedBaselines.map((baseline) => (
                  <option key={baseline.id} value={baseline.id}>
                    {baseline.name} v{baseline.version}
                  </option>
                ))}
              </select>
            </label>
            <div className="flex flex-wrap gap-2">
              <Button
                variant="secondary"
                onClick={() => capture.mutate({ scenario: "configurationDrift" })}
                loading={capture.isPending}
                disabled={isDemo || !selectedBaselineId}
              >
                Mock drift snapshot
              </Button>
              <Button
                onClick={() =>
                  evaluateDrift.mutate({
                    baselineId: selectedBaselineId,
                    currentSnapshotId: selectedCurrentSnapshotId,
                  })
                }
                loading={evaluateDrift.isPending}
                disabled={isDemo || !selectedBaselineId || !selectedCurrentSnapshotId}
              >
                Drift evalueren
              </Button>
            </div>
            {drifts.map((drift) => (
              <button
                type="button"
                key={drift.id}
                onClick={() => setSelectedDriftId(drift.id)}
                className={`w-full rounded-control border p-3 text-left ${
                  selectedDriftId === drift.id ? "border-brand bg-brand-soft" : ""
                }`}
              >
                <span className="flex flex-wrap items-center gap-2">
                  <StatusBadge tone={tone(drift.status)}>{drift.status}</StatusBadge>
                  <StatusBadge tone={tone(drift.risk)}>{drift.risk}</StatusBadge>
                  <span className="text-sm">{drift.changes.length} wijzigingen</span>
                </span>
                <span className="mt-2 block font-mono text-xs text-muted">
                  {shortHash(drift.diffHash)}
                </span>
              </button>
            ))}
            <Button
              onClick={() => previewRecovery.mutate(selectedDriftId)}
              loading={previewRecovery.isPending}
              disabled={isDemo || !selectedDriftId}
            >
              Controlled restore previewen
            </Button>
            {preview ? (
              <div className="space-y-3 rounded-card border border-warning bg-warning-soft p-4">
                <p className="font-semibold">Frozen preview</p>
                <p className="text-sm">
                  {preview.targetIds.length} targets · {preview.canaryIds.length} canary ·
                  {" "}25%
                </p>
                <p className="font-mono text-xs">{preview.fingerprint}</p>
                <label
                  className="grid gap-1 text-sm"
                  htmlFor="configuration-confirmation"
                >
                  Typ exact: <span className="font-mono">{preview.confirmationText}</span>
                  <input
                    id="configuration-confirmation"
                    value={confirmation}
                    onChange={(event) => setConfirmation(event.target.value)}
                    className="h-10 rounded-control border bg-surface px-3"
                  />
                </label>
                <label className="grid gap-1 text-sm" htmlFor="recovery-scenario">
                  Mockscenario
                  <select
                    id="recovery-scenario"
                    value={scenario}
                    onChange={(event) => setScenario(event.target.value)}
                    className="h-10 rounded-control border bg-surface px-3"
                  >
                    <option value="standard">Succesvol</option>
                    <option value="canaryFailure">Canary failure + compensatie</option>
                    <option value="pauseAfterCanary">Pauze na canary</option>
                  </select>
                </label>
                <Button
                  variant="danger"
                  onClick={() => executeRecovery.mutate(preview)}
                  loading={executeRecovery.isPending}
                  disabled={isDemo || confirmation !== preview.confirmationText}
                >
                  Mock controlled restore uitvoeren
                </Button>
              </div>
            ) : null}
          </CardContent>
        </Card>
      </div>

      <Card>
        <CardHeader
          title="Persistente recoveryruns"
          description="Canary, compensatie, pause/resume, retry en cancellation blijven na restart zichtbaar."
          icon={<ArchiveRestore size={19} aria-hidden="true" />}
        />
        <CardContent>
          {data?.recoveryRuns.length ? (
            <div className="grid gap-3 lg:grid-cols-2">
              {data.recoveryRuns.map((run) => (
                <article key={run.id} className="rounded-control border p-4">
                  <div className="flex flex-wrap items-center gap-2">
                    <StatusBadge tone={tone(run.status)}>{run.status}</StatusBadge>
                    <span className="text-sm">{run.stage}</span>
                    <span className="text-sm text-muted">poging {run.attempt}</span>
                  </div>
                  <ol className="mt-3 space-y-1 text-sm">
                    {run.steps.map((step) => (
                      <li key={step.code} className="flex justify-between gap-3">
                        <span>{step.displayName}</span>
                        <span>{step.status}</span>
                      </li>
                    ))}
                  </ol>
                  <div className="mt-4 flex flex-wrap gap-2">
                    {run.status === "waiting" ? (
                      <>
                        <Button
                          size="sm"
                          disabled={isDemo}
                          onClick={() => transitionRun.mutate({ run, transition: "resume" })}
                        >
                          Hervatten
                        </Button>
                        <Button
                          size="sm"
                          variant="secondary"
                          disabled={isDemo}
                          onClick={() => transitionRun.mutate({ run, transition: "cancel" })}
                        >
                          Annuleren + compenseren
                        </Button>
                      </>
                    ) : null}
                    {run.status === "failed" && run.stage === "compensated" ? (
                      <Button
                        size="sm"
                        disabled={isDemo}
                        onClick={() => transitionRun.mutate({ run, transition: "retry" })}
                      >
                        Veilig opnieuw proberen
                      </Button>
                    ) : null}
                  </div>
                </article>
              ))}
            </div>
          ) : (
            <p className="text-sm text-muted">Nog geen recoveryruns.</p>
          )}
        </CardContent>
      </Card>

      <Card>
        <CardHeader
          title="Recovery readiness playbooks"
          description="Versioned, sequentieel en zonder browsergestuurde shell of providerwrite."
          icon={<Braces size={19} aria-hidden="true" />}
        />
        <CardContent className="grid gap-5 xl:grid-cols-2">
          <div className="space-y-3">
            {data?.playbooks.map((playbook) => (
              <div
                key={playbook.code}
                className="flex flex-wrap items-center justify-between gap-3 rounded-control border p-3"
              >
                <div>
                  <p className="font-medium">
                    {playbook.displayName} · v{playbook.version}
                  </p>
                  <p className="mt-1 text-sm text-muted">{playbook.purpose}</p>
                  <p className="mt-1 font-mono text-xs">
                    {playbook.code} · provider writes: nee
                  </p>
                </div>
                <Button
                  size="sm"
                  disabled={isDemo}
                  onClick={() => startPlaybook.mutate(playbook.code)}
                  loading={startPlaybook.isPending}
                >
                  <Play size={15} aria-hidden="true" /> Start
                </Button>
              </div>
            ))}
          </div>
          <div className="space-y-3">
            {data?.playbookRuns.map((run) => {
              const next = run.steps.find((step) => step.status === "pending");
              return (
                <article key={run.id} className="rounded-control border p-3">
                  <div className="flex flex-wrap items-center gap-2">
                    <StatusBadge tone={tone(run.status)}>{run.status}</StatusBadge>
                    <span className="font-mono text-xs">{run.playbookCode}</span>
                  </div>
                  <p className="mt-2 text-sm">
                    {next ? `Volgend checkpoint: ${next.displayName}` : `Resultaat: ${run.result ?? "afgerond"}`}
                  </p>
                  <div className="mt-3 flex flex-wrap gap-2">
                    {run.status === "running" && next ? (
                      <Button
                        size="sm"
                        disabled={isDemo}
                        onClick={() => checkpointPlaybook.mutate(run)}
                        loading={checkpointPlaybook.isPending}
                      >
                        <CheckCircle2 size={15} aria-hidden="true" /> Checkpoint geslaagd
                      </Button>
                    ) : null}
                    {run.status === "running" ? (
                      <Button
                        size="sm"
                        variant="secondary"
                        disabled={isDemo}
                        onClick={() => cancelPlaybook.mutate(run)}
                      >
                        <RotateCcw size={15} aria-hidden="true" /> Annuleren
                      </Button>
                    ) : null}
                  </div>
                </article>
              );
            })}
          </div>
        </CardContent>
      </Card>
    </div>
  );
}
