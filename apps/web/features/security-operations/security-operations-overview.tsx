"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Activity,
  Archive,
  CloudAlert,
  FileLock2,
  Gavel,
  RefreshCw,
  SearchCheck,
  ShieldAlert,
  Siren,
} from "lucide-react";
import { FormEvent, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { ObjectTabs } from "@/components/ui/object-tabs";
import { IncidentCard } from "@/components/ui/operational-cards";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import {
  ApiError,
  apiFetch,
  type CollaborationSyncBatch,
  type SecurityContainmentPreview,
  type SecurityContainmentRun,
  type SecurityEvidenceMetadata,
  type SecurityIncident,
  type SecurityOperationsSnapshot,
} from "@/lib/api/client";
import { summarizeProviders } from "@/lib/provider-health";
import { useSessionAccess } from "@/lib/session/use-session-access";
import { InlineLoading } from "@/components/ui/loading-indicators";

const queryKey = ["security-operations"] as const;
const terminalRunStates = new Set([
  "succeeded",
  "succeededWithPendingValidation",
  "failed",
  "partialFailure",
  "partiallySucceeded",
  "cancelled",
]);
const sectionIcons = {
  m365Health: Activity,
  azureHealth: CloudAlert,
  defenderIncidents: ShieldAlert,
  defenderAlerts: Siren,
  purviewCases: SearchCheck,
  purviewRetention: Archive,
  sentinelIncidents: Gavel,
} as const;

function tone(value: string): "success" | "attention" | "danger" | "neutral" {
  if (["available", "connected", "recent", "succeeded", "closed", "healthy", "verified", "low"].includes(value)) return "success";
  if (["readOnly", "degraded", "queued", "queueing", "running", "stale", "medium", "unknown", "new", "recovering", "succeededWithPendingValidation"].includes(value)) return "attention";
  if (["unavailable", "failed", "partialFailure", "partiallySucceeded", "high", "critical", "attention", "active"].includes(value)) return "danger";
  return "neutral";
}

function valueText(value: unknown): string {
  if (value === null || value === undefined || value === "") return "onbekend";
  if (typeof value === "boolean") return value ? "ja" : "nee";
  if (typeof value === "string" || typeof value === "number") return String(value);
  if (Array.isArray(value)) return value.map(valueText).join(", ") || "geen";
  return JSON.stringify(value);
}

function safeProperties(properties: Record<string, unknown>): [string, unknown][] {
  const forbidden = /(token|secret|password|credential|content|comment|entit|query|owneremail)/i;
  return Object.entries(properties)
    .filter(([key]) => !forbidden.test(key))
    .slice(0, 12);
}

function nextStatuses(status: string): string[] {
  if (status === "new") return ["active"];
  if (status === "active") return ["contained", "recovering", "closed"];
  if (status === "contained") return ["recovering", "active"];
  if (status === "recovering") return ["closed", "active"];
  return [];
}

export function SecurityOperationsOverview() {
  const queryClient = useQueryClient();
  const { isDemo } = useSessionAccess();
  const [selectedSection, setSelectedSection] = useState("m365Health");
  const [selectedIncidentId, setSelectedIncidentId] = useState<string | null>(null);
  const [containmentPreview, setContainmentPreview] =
    useState<SecurityContainmentPreview | null>(null);
  const [confirmationText, setConfirmationText] = useState("");
  const snapshot = useQuery({
    queryKey,
    queryFn: () =>
      apiFetch<SecurityOperationsSnapshot>("/api/v1/security/operations"),
    refetchInterval: (query) => {
      const data = query.state.data;
      const inventoryActive = data?.sections.some((section) =>
        section.runs.some((run) => !terminalRunStates.has(run.status)),
      );
      const containmentActive = data?.containmentRuns.some(
        (run) => !terminalRunStates.has(run.status),
      );
      return inventoryActive || containmentActive ? 500 : 30_000;
    },
  });
  const sync = useMutation({
    mutationFn: (sections: string[]) =>
      apiFetch<CollaborationSyncBatch>("/api/v1/security/operations/sync", {
        method: "POST",
        body: JSON.stringify({ sections }),
      }),
    onSuccess: async () => queryClient.invalidateQueries({ queryKey }),
  });
  const createIncident = useMutation({
    mutationFn: (input: {
      title: string;
      severity: string;
      summary: string;
      providerReference?: string;
    }) =>
      apiFetch<SecurityIncident>("/api/v1/security/incidents", {
        method: "POST",
        body: JSON.stringify({
          title: input.title,
          severity: input.severity,
          summary: input.summary,
          sourceType: "manual",
          affectedObjectIds: [],
          providerReferences: input.providerReference
            ? [input.providerReference]
            : [],
        }),
      }),
    onSuccess: async (incident) => {
      setSelectedIncidentId(incident.id);
      await queryClient.invalidateQueries({ queryKey });
    },
  });
  const updateIncident = useMutation({
    mutationFn: (input: {
      incidentId: string;
      status: string;
      reason: string;
      rowVersion: number;
    }) =>
      apiFetch<SecurityIncident>(
        `/api/v1/security/incidents/${input.incidentId}/status`,
        {
          method: "PUT",
          body: JSON.stringify({
            status: input.status,
            reason: input.reason,
            rowVersion: input.rowVersion,
          }),
        },
      ),
    onSuccess: async () => queryClient.invalidateQueries({ queryKey }),
  });
  const captureEvidence = useMutation({
    mutationFn: (input: {
      incidentId: string;
      targetObjectId: string | null;
      purpose: string;
      legalHold: boolean;
    }) =>
      apiFetch<SecurityEvidenceMetadata>(
        `/api/v1/security/incidents/${input.incidentId}/evidence`,
        {
          method: "POST",
          body: JSON.stringify({
            targetObjectId: input.targetObjectId || null,
            purpose: input.purpose,
            retainUntil: null,
            legalHold: input.legalHold,
          }),
        },
      ),
    onSuccess: async () => queryClient.invalidateQueries({ queryKey }),
  });
  const previewContainment = useMutation({
    mutationFn: (input: {
      incidentId: string;
      targetObjectId: string;
      evidenceArtifactId: string;
    }) =>
      apiFetch<SecurityContainmentPreview>(
        `/api/v1/security/incidents/${input.incidentId}/containment/preview`,
        {
          method: "POST",
          body: JSON.stringify({
            targetObjectId: input.targetObjectId,
            evidenceArtifactId: input.evidenceArtifactId,
          }),
        },
      ),
    onSuccess: (preview) => {
      setContainmentPreview(preview);
      setConfirmationText("");
    },
  });
  const executeContainment = useMutation({
    mutationFn: (input: {
      previewId: string;
      fingerprint: string;
      confirmationText: string;
    }) =>
      apiFetch<SecurityContainmentRun>("/api/v1/security/containment-runs", {
        method: "POST",
        body: JSON.stringify(input),
      }),
    onSuccess: async () => {
      setContainmentPreview(null);
      setConfirmationText("");
      await queryClient.invalidateQueries({ queryKey });
    },
  });

  const sections = snapshot.data?.sections ?? [];
  const activeSection =
    sections.find((section) => section.code === selectedSection) ?? sections[0];
  const selectedIncident =
    snapshot.data?.incidents.find((incident) => incident.id === selectedIncidentId) ??
    snapshot.data?.incidents[0];
  const incidentEvidence =
    snapshot.data?.evidence.filter(
      (evidence) => evidence.incidentId === selectedIncident?.id,
    ) ?? [];
  const errors = [
    snapshot.error,
    sync.error,
    createIncident.error,
    updateIncident.error,
    captureEvidence.error,
    previewContainment.error,
    executeContainment.error,
  ].filter((error): error is ApiError => error instanceof ApiError);

  function submitIncident(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isDemo) return;
    const form = new FormData(event.currentTarget);
    createIncident.mutate({
      title: String(form.get("title") ?? ""),
      severity: String(form.get("severity") ?? "medium"),
      summary: String(form.get("summary") ?? ""),
      providerReference: String(form.get("providerReference") ?? "").trim() || undefined,
    });
  }

  function submitStatus(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isDemo) return;
    if (!selectedIncident) return;
    const form = new FormData(event.currentTarget);
    updateIncident.mutate({
      incidentId: selectedIncident.id,
      status: String(form.get("status") ?? ""),
      reason: String(form.get("reason") ?? ""),
      rowVersion: selectedIncident.rowVersion,
    });
  }

  function submitEvidence(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isDemo) return;
    if (!selectedIncident) return;
    const form = new FormData(event.currentTarget);
    captureEvidence.mutate({
      incidentId: selectedIncident.id,
      targetObjectId: String(form.get("targetObjectId") ?? "").trim() || null,
      purpose: String(form.get("purpose") ?? ""),
      legalHold: form.get("legalHold") === "on",
    });
  }

  function submitContainmentPreview(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isDemo) return;
    if (!selectedIncident) return;
    const form = new FormData(event.currentTarget);
    previewContainment.mutate({
      incidentId: selectedIncident.id,
      targetObjectId: String(form.get("targetObjectId") ?? ""),
      evidenceArtifactId: String(form.get("evidenceArtifactId") ?? ""),
    });
  }

  const providerSummary = summarizeProviders(snapshot.data?.providers);

  return (
    <div className="space-y-8">
      <PageHeader
        eyebrow="Security Operations"
        title="Providerhealth, incidentregie en evidence-gebonden containment"
        description="Microsoft 365, Defender, Purview, Azure Health en Sentinel blijven onafhankelijke read-only signalen. Interne incidenten sluiten nooit autonoom; evidence blijft versleuteld en containment composeert alleen bestaande typed useracties."
        actions={<Button disabled={isDemo} onClick={() => sync.mutate([])} loading={sync.isPending}>
          <RefreshCw size={17} aria-hidden="true" /> Beschikbare collecties vernieuwen
        </Button>}
      />

      {isDemo ? <DemoReadOnlyNotice description="Securitysignalen, incidenten en evidence-metadata zijn fictief en leesbaar; sync, statuswijzigingen, captures en containment zijn uitgeschakeld." /> : null}

      <SummaryStrip items={[
        { label: "Securitysignalen", value: sections.reduce((total, section) => total + section.totalItems, 0), detail: `${sections.length} onafhankelijke collecties`, icon: ShieldAlert, tone: "brand" },
        { label: "Providerhealth", value: `${providerSummary.connected.length}/${providerSummary.active.length}`, detail: `${providerSummary.inactive.length} niet geconfigureerd`, icon: CloudAlert, tone: providerSummary.issues.length ? "warning" : "success" },
        { label: "Interne incidenten", value: snapshot.data?.incidents.length ?? 0, detail: "Alleen operatorgestuurde transitions", icon: Siren, tone: snapshot.data?.incidents.length ? "warning" : "success" },
        { label: "Evidence-artifacts", value: snapshot.data?.evidence.length ?? 0, detail: "Versleuteld, hash- en chaingebonden", icon: FileLock2, tone: "neutral" },
      ]} />

      {errors[0] ? (
        <ProblemPanel
          problem={errors[0].problem}
          actionLabel="Opnieuw laden"
          onAction={() => void snapshot.refetch()}
        />
      ) : null}

      {sync.data?.blockedScopes.length ? (
        <Card>
          <CardHeader
            title="Gedeeltelijk gestart"
            description="Gezonde providers werken door; geblokkeerde scopes blijven expliciet zichtbaar."
          />
          <CardContent className="space-y-2">
            {sync.data.blockedScopes.map((blocked) => (
              <p key={`${blocked.providerCode}:${blocked.scope}`} className="text-sm">
                <span className="font-medium">
                  {blocked.providerCode} · {blocked.scope}
                </span>
                <span className="text-muted">
                  {" "}— {blocked.reasonCode}: {blocked.explanation}
                </span>
              </p>
            ))}
          </CardContent>
        </Card>
      ) : null}

      <section aria-label="Securityproviders" className="grid gap-4 md:grid-cols-2">
        {snapshot.data?.providers.map((provider) => (
          <Card key={provider.code}>
            <CardHeader
              title={provider.displayName}
              description={
                provider.diagnostics[0] ?? "Nog geen providerdiagnostiek."
              }
            />
            <CardContent className="flex flex-wrap items-center gap-2">
              <StatusBadge tone={tone(provider.status)}>
                {provider.status}
              </StatusBadge>
              <span className="text-sm text-muted">
                Uitval schakelt cached reads en de andere provider niet uit.
              </span>
            </CardContent>
          </Card>
        ))}
      </section>

      <ObjectTabs
        label="Security Operations-collecties"
        activeTab={activeSection?.code ?? selectedSection}
        onChange={setSelectedSection}
        tabs={sections.map((section) => {
          const Icon = sectionIcons[section.code as keyof typeof sectionIcons] ?? ShieldAlert;
          return { id: section.code, label: section.displayName, badge: <><Icon size={14} className="text-brand" aria-hidden="true" /><span className="text-xs text-muted">{section.totalItems} objecten</span><StatusBadge tone={tone(section.availability)}>{section.availability}</StatusBadge></> };
        })}
      />

      {activeSection ? (
        <Card>
          <div className="flex flex-wrap items-start justify-between gap-4 border-b p-5">
            <div className="max-w-4xl">
              <h2 className="font-semibold">{activeSection.displayName}</h2>
              <p className="mt-1 text-sm text-muted">{activeSection.explanation}</p>
              <p className="mt-2 text-sm text-muted">{activeSection.coverageNote}</p>
              <p className="mt-2 font-mono text-xs text-muted">
                {activeSection.providerCode} · {activeSection.capabilityCode} ·{" "}
                {activeSection.reasonCode ?? "alle voorwaarden aanwezig"}
              </p>
            </div>
            <Button
              size="sm"
              variant="secondary"
              loading={sync.isPending}
              disabled={isDemo}
              onClick={() => sync.mutate([activeSection.code])}
            >
              <RefreshCw size={16} aria-hidden="true" /> Collectie vernieuwen
            </Button>
          </div>
          <CardContent className="space-y-5">
            <div className="flex flex-wrap gap-2">
              {activeSection.requiredConditions.map((condition) => (
                <StatusBadge key={condition} tone="neutral">
                  {condition}
                </StatusBadge>
              ))}
            </div>
            {activeSection.items.length === 0 ? (
              <div className="rounded-control border border-dashed p-6 text-center">
                <p className="font-medium">Nog geen gecachete metadata</p>
                <p className="mt-2 text-sm text-muted">
                  Start deze collector; provider- en permissionfouten blijven
                  section-local.
                </p>
              </div>
            ) : (
              <div className="grid gap-3 xl:grid-cols-2">
                {activeSection.items.map((item) => (
                  <article
                    key={item.id}
                    className="rounded-card border bg-surface-raised p-4"
                  >
                    <div className="flex flex-wrap items-start justify-between gap-3">
                      <div className="min-w-0">
                        <p className="break-words font-medium">{item.displayName}</p>
                        <p className="mt-1 font-mono text-xs text-muted">
                          {item.objectType}
                        </p>
                      </div>
                      <div className="flex gap-2">
                        <StatusBadge tone={tone(item.status)}>
                          {item.status}
                        </StatusBadge>
                        <StatusBadge tone={tone(item.risk ?? "unknown")}>
                          {item.risk ?? "unknown"}
                        </StatusBadge>
                      </div>
                    </div>
                    <dl className="mt-4 grid gap-3 text-sm sm:grid-cols-2">
                      {safeProperties(item.properties).map(([key, value]) => (
                        <div key={key} className="min-w-0">
                          <dt className="text-xs font-medium text-muted">{key}</dt>
                          <dd className="mt-1 break-words">{valueText(value)}</dd>
                        </div>
                      ))}
                    </dl>
                  </article>
                ))}
              </div>
            )}
            {activeSection.runs.length ? (
              <div>
                <h3 className="font-medium">Persistente runs</h3>
                <div className="mt-3 flex flex-wrap gap-2">
                  {activeSection.runs.slice(0, 6).map((run) => (
                    <StatusBadge key={run.id} tone={tone(run.status)}>
                      {run.scope} · {run.status}
                    </StatusBadge>
                  ))}
                </div>
              </div>
            ) : null}
          </CardContent>
        </Card>
      ) : snapshot.isPending ? (
        <InlineLoading label="Security Operations laden…" />
      ) : null}

      <section aria-labelledby="incident-heading" className="grid gap-6 xl:grid-cols-[1.2fr_0.8fr]">
        <Card>
          <CardHeader
            title="Interne incidenten"
            description="Providerincidenten zijn signalen; alleen een operator maakt en transitioneert het interne incident."
          />
          <CardContent className="space-y-4">
            <h2 id="incident-heading" className="sr-only">Interne incidenten</h2>
            {snapshot.data?.incidents.length ? (
              <div className="space-y-3">
                {snapshot.data.incidents.map((incident) => (
                  <IncidentCard
                    key={incident.id}
                    title={`${incident.code} · ${incident.title}`}
                    description={incident.summary}
                    status={incident.severity}
                    meta={<StatusBadge tone={tone(incident.status)}>{incident.status}</StatusBadge>}
                    selected={selectedIncident?.id === incident.id}
                    onSelect={() => {
                      setSelectedIncidentId(incident.id);
                      setContainmentPreview(null);
                      setConfirmationText("");
                    }}
                  />
                ))}
              </div>
            ) : (
              <p className="text-sm text-muted">Nog geen interne incidenten.</p>
            )}
          </CardContent>
        </Card>

        <Card>
          <CardHeader
            title="Incident registreren"
            description="Change-modus en de incident-managecapability worden server-side afgedwongen."
          />
          <CardContent>
            <form className="space-y-4" onSubmit={submitIncident}>
              <div>
                <label htmlFor="incident-title" className="text-sm font-medium">Titel</label>
                <input id="incident-title" name="title" required minLength={5} maxLength={300} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm" />
              </div>
              <div>
                <label htmlFor="incident-severity" className="text-sm font-medium">Severity</label>
                <select id="incident-severity" name="severity" defaultValue="medium" className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm">
                  <option value="low">low</option>
                  <option value="medium">medium</option>
                  <option value="high">high</option>
                  <option value="critical">critical</option>
                </select>
              </div>
              <div>
                <label htmlFor="incident-summary" className="text-sm font-medium">Samenvatting</label>
                <textarea id="incident-summary" name="summary" required minLength={10} maxLength={4000} rows={4} className="mt-1 w-full rounded-control border bg-surface p-3 text-sm" />
              </div>
              <div>
                <label htmlFor="incident-reference" className="text-sm font-medium">Providerreferentie (optioneel)</label>
                <input id="incident-reference" name="providerReference" maxLength={1000} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 font-mono text-sm" />
              </div>
              <Button type="submit" loading={createIncident.isPending} disabled={isDemo}>
                Incident registreren
              </Button>
            </form>
          </CardContent>
        </Card>
      </section>

      {selectedIncident ? (
        <section aria-label={`Incidentregie voor ${selectedIncident.code}`} className="grid gap-6 xl:grid-cols-3">
          <Card>
            <CardHeader
              title="Statusovergang"
              description="Sluiten vereist een expliciete toegestane overgang en reden."
            />
            <CardContent>
              {nextStatuses(selectedIncident.status).length ? (
                <form className="space-y-4" onSubmit={submitStatus}>
                  <div>
                    <label htmlFor="incident-next-status" className="text-sm font-medium">Nieuwe status</label>
                    <select id="incident-next-status" name="status" className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm">
                      {nextStatuses(selectedIncident.status).map((status) => (
                        <option key={status} value={status}>{status}</option>
                      ))}
                    </select>
                  </div>
                  <div>
                    <label htmlFor="incident-status-reason" className="text-sm font-medium">Reden</label>
                    <textarea id="incident-status-reason" name="reason" required minLength={10} maxLength={1000} rows={3} className="mt-1 w-full rounded-control border bg-surface p-3 text-sm" />
                  </div>
                  <Button type="submit" loading={updateIncident.isPending} disabled={isDemo}>Status wijzigen</Button>
                </form>
              ) : (
                <p className="text-sm text-muted">Dit incident is gesloten en heeft geen impliciete vervolgstatus.</p>
              )}
            </CardContent>
          </Card>

          <Card>
            <CardHeader
              title="Versleuteld evidence"
              description="Alleen metadata en hashes keren terug naar de browser; de artifactinhoud blijft server-side versleuteld."
              icon={<FileLock2 size={18} aria-hidden="true" />}
            />
            <CardContent className="space-y-5">
              <form key={selectedIncident.id} className="space-y-4" onSubmit={submitEvidence}>
                <div>
                  <label htmlFor="evidence-target" className="text-sm font-medium">Managed-object-ID (optioneel)</label>
                  <input
                    id="evidence-target"
                    name="targetObjectId"
                    type="text"
                    defaultValue={selectedIncident.affectedObjectIds[0] ?? ""}
                    pattern="[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}"
                    className="mt-1 h-10 w-full rounded-control border bg-surface px-3 font-mono text-sm"
                  />
                </div>
                <div>
                  <label htmlFor="evidence-purpose" className="text-sm font-medium">Doel van capture</label>
                  <textarea id="evidence-purpose" name="purpose" required minLength={10} maxLength={500} rows={3} className="mt-1 w-full rounded-control border bg-surface p-3 text-sm" />
                </div>
                <label className="flex items-center gap-2 text-sm">
                  <input type="checkbox" name="legalHold" /> Legal hold
                </label>
                <Button type="submit" loading={captureEvidence.isPending} disabled={isDemo}>Evidence vastleggen</Button>
              </form>
              {incidentEvidence.map((evidence) => (
                <article key={evidence.id} className="rounded-control border bg-surface-raised p-3 text-sm">
                  <div className="flex items-center justify-between gap-2">
                    <span className="font-medium">{evidence.artifactType}</span>
                    <span className="flex gap-2">
                      <StatusBadge tone="attention">{evidence.classification}</StatusBadge>
                      <StatusBadge tone={tone(evidence.integrity)}>
                        {evidence.integrity}
                      </StatusBadge>
                    </span>
                  </div>
                  <p className="mt-2 break-all font-mono text-xs text-muted">content {evidence.contentHash}</p>
                  <p className="mt-1 break-all font-mono text-xs text-muted">chain {evidence.chainHeadHash}</p>
                </article>
              ))}
            </CardContent>
          </Card>

          <Card>
            <CardHeader
              title="Emergency containment"
              description="Cloud Administrator, change-modus, verse providerstate, passend evidence en exacte bevestiging zijn verplicht."
              icon={<Siren size={18} aria-hidden="true" />}
            />
            <CardContent className="space-y-5">
              <form key={`${selectedIncident.id}:containment`} className="space-y-4" onSubmit={submitContainmentPreview}>
                <div>
                  <label htmlFor="containment-target" className="text-sm font-medium">Userobject-ID</label>
                  <input
                    id="containment-target"
                    name="targetObjectId"
                    required
                    defaultValue={selectedIncident.affectedObjectIds[0] ?? ""}
                    pattern="[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}"
                    className="mt-1 h-10 w-full rounded-control border bg-surface px-3 font-mono text-sm"
                  />
                </div>
                <div>
                  <label htmlFor="containment-evidence" className="text-sm font-medium">Evidence-artifact</label>
                  <select id="containment-evidence" name="evidenceArtifactId" required className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm">
                    <option value="">Selecteer passend evidence</option>
                    {incidentEvidence.filter((item) => item.targetObjectId).map((item) => (
                      <option key={item.id} value={item.id}>{item.artifactType} · {item.id}</option>
                    ))}
                  </select>
                </div>
                <Button type="submit" variant="secondary" loading={previewContainment.isPending} disabled={isDemo}>
                  Containment previewen
                </Button>
              </form>

              {containmentPreview ? (
                <div className="rounded-control border border-danger bg-danger-soft p-4">
                  <p className="font-medium text-danger">Typed acties</p>
                  <p className="mt-1 text-sm text-danger">
                    {containmentPreview.actionCodes.join(" → ")}
                  </p>
                  <label htmlFor="containment-confirmation" className="mt-4 block text-sm font-medium text-danger">
                    Typ exact: <span className="font-mono">{containmentPreview.confirmationText}</span>
                  </label>
                  <input
                    id="containment-confirmation"
                    value={confirmationText}
                    onChange={(event) => setConfirmationText(event.target.value)}
                    className="mt-2 h-10 w-full rounded-control border bg-surface px-3 font-mono text-sm"
                  />
                  <Button
                    type="button"
                    variant="danger"
                    className="mt-3"
                    disabled={isDemo || confirmationText !== containmentPreview.confirmationText}
                    loading={executeContainment.isPending}
                    onClick={() =>
                      executeContainment.mutate({
                        previewId: containmentPreview.id,
                        fingerprint: containmentPreview.fingerprint,
                        confirmationText,
                      })
                    }
                  >
                    Revoke sessies en blokkeer aanmelding
                  </Button>
                </div>
              ) : null}

              {snapshot.data?.containmentRuns
                .filter((run) => run.incidentId === selectedIncident.id)
                .map((run) => (
                  <article key={run.id} className="rounded-control border bg-surface-raised p-3 text-sm">
                    <div className="flex items-center justify-between gap-2">
                      <span className="font-mono text-xs">{run.id}</span>
                      <StatusBadge tone={tone(run.status)}>{run.status}</StatusBadge>
                    </div>
                    {run.status === "succeededWithPendingValidation" ? (
                      <p className="mt-2 text-xs text-muted">
                        Provider accepteerde sessierevocation; eventual sessiestatus blijft expliciet pending.
                      </p>
                    ) : null}
                  </article>
                ))}
            </CardContent>
          </Card>
        </section>
      ) : null}
    </div>
  );
}
