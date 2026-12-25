"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Activity, Database, KeyRound, Link2, RefreshCw, Search, ShieldCheck } from "lucide-react";
import { FormEvent, useEffect, useState } from "react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { CapabilityNotice } from "@/components/ui/capability-notice";
import { DataTable, DataTableCell, DataTableContainer, DataTableHead, DataTableHeaderCell, DataTableRow } from "@/components/ui/data-table";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import { CapacityBar, DistributionBar, ProgressRing } from "@/components/ui/visual-metrics";
import {
  ApiError,
  apiFetch,
  type AuthFlowReference,
  type Capability,
  type OperationReference,
  type ProviderHealth,
  type SessionContext,
  type SyncRun,
  type SyncRunRequest,
  type WriteReadiness,
} from "@/lib/api/client";
import { providerDisplayName, providerStatusLabel, providerStatusTone, summarizeProviders } from "@/lib/provider-health";
import { InlineLoading } from "@/components/ui/loading-indicators";

const terminalRunStates = new Set(["succeeded", "partiallySucceeded", "failed", "cancelled"]);

function capabilityTone(availability: Capability["availability"]): "success" | "attention" | "danger" | "neutral" {
  if (availability === "available") return "success";
  if (availability === "readOnly" || availability === "experimental") return "attention";
  return "danger";
}

const capabilityLabels: Record<string, string> = {
  available: "Beschikbaar",
  readOnly: "Alleen lezen",
  unavailable: "Niet beschikbaar",
  experimental: "Experimenteel",
};

function runTone(status: SyncRun["status"]): "success" | "attention" | "danger" | "neutral" {
  if (status === "succeeded") return "success";
  if (status === "partiallySucceeded" || status === "running" || status === "cancelRequested") return "attention";
  if (status === "failed") return "danger";
  return "neutral";
}

function readinessTone(status: WriteReadiness["status"]): "success" | "attention" | "danger" | "neutral" {
  if (status === "ready") return "success";
  if (status === "planning") return "attention";
  if (status === "blocked") return "danger";
  return "neutral";
}

function formatDate(value?: string | null): string {
  if (!value) return "Nog niet beschikbaar";
  return new Intl.DateTimeFormat("nl-BE", { dateStyle: "medium", timeStyle: "short" }).format(new Date(value));
}

export function ProviderFoundation() {
  const queryClient = useQueryClient();
  const [runId, setRunId] = useState<string | null>(null);
  const [selectedProvider, setSelectedProvider] = useState("graph");
  const [selectedMode, setSelectedMode] = useState<SyncRunRequest["mode"]>("full");
  const [scope, setScope] = useState("users");
  const [capabilityQuery, setCapabilityQuery] = useState("");
  const [capabilityProvider, setCapabilityProvider] = useState("all");
  const [capabilityAvailability, setCapabilityAvailability] = useState("all");
  const [capabilityPage, setCapabilityPage] = useState(1);
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const providers = useQuery({
    queryKey: ["providers"],
    queryFn: () => apiFetch<ProviderHealth[]>("/api/v1/providers"),
    refetchInterval: 30_000,
  });
  const capabilities = useQuery({
    queryKey: ["capabilities"],
    queryFn: () => apiFetch<Capability[]>("/api/v1/capabilities"),
  });
  const writeReadiness = useQuery({
    queryKey: ["write-readiness"],
    queryFn: () => apiFetch<WriteReadiness>("/api/v1/write-readiness"),
  });
  const isDemo = session.data?.demo === true;
  const syncRun = useQuery({
    queryKey: ["sync-run", runId],
    queryFn: () => apiFetch<SyncRun>(`/api/v1/sync-runs/${runId}`),
    enabled: runId !== null,
    refetchInterval: (query) => terminalRunStates.has(query.state.data?.status ?? "") ? false : 400,
  });

  useEffect(() => {
    if (syncRun.data && terminalRunStates.has(syncRun.data.status)) {
      void queryClient.invalidateQueries({ queryKey: ["providers"] });
    }
  }, [queryClient, syncRun.data]);

  async function refreshFoundation() {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: ["providers"] }),
      queryClient.invalidateQueries({ queryKey: ["capabilities"] }),
      queryClient.invalidateQueries({ queryKey: ["write-readiness"] }),
    ]);
  }

  const connect = useMutation({
    mutationFn: (provider: string) => apiFetch<AuthFlowReference>(`/api/v1/providers/${provider}/connect`, {
      method: "POST",
      body: JSON.stringify({
        authMode: "delegated",
        requestedCapabilityGroups: provider === "exchange"
          ? ["mailbox-read", "collaboration-read"]
          : provider === "azure"
            ? ["resource-read"]
            : [
                "identity-read",
                "identity-governance-read",
                "licensing-read",
                "collaboration-read",
                "devices-read",
                "security-operations-read",
              ],
        returnUrl: "/settings/providers",
      }),
    }),
    onSuccess: (flow) => window.location.assign(flow.authorizationUrl),
  });
  const disconnect = useMutation({
    mutationFn: (provider: string) => apiFetch<OperationReference>(`/api/v1/providers/${provider}/disconnect`, {
      method: "POST",
      headers: { "X-Reason": "Providerverbinding expliciet verbroken vanuit beheerinterface" },
    }),
    onSuccess: refreshFoundation,
  });
  const diagnose = useMutation({
    mutationFn: (provider: string) => apiFetch<OperationReference>(`/api/v1/providers/${provider}/diagnose`, { method: "POST" }),
    onSuccess: refreshFoundation,
  });
  const refreshCapabilities = useMutation({
    mutationFn: () => apiFetch<OperationReference>("/api/v1/capabilities/refresh", { method: "POST" }),
    onSuccess: refreshFoundation,
  });
  const startRun = useMutation({
    mutationFn: (request: SyncRunRequest) => apiFetch<OperationReference>("/api/v1/sync-runs", {
      method: "POST",
      body: JSON.stringify(request),
    }),
    onSuccess: (operation) => {
      setRunId(operation.id);
      void refreshFoundation();
    },
  });
  const cancelRun = useMutation({
    mutationFn: (id: string) => apiFetch<OperationReference>(`/api/v1/sync-runs/${id}/cancel`, {
      method: "POST",
      headers: { "X-Reason": "Inventory-run geannuleerd vanuit beheerinterface" },
    }),
    onSuccess: (_, id) => queryClient.invalidateQueries({ queryKey: ["sync-run", id] }),
  });
  const retryRun = useMutation({
    mutationFn: (id: string) => apiFetch<OperationReference>(`/api/v1/sync-runs/${id}/retry`, { method: "POST" }),
    onSuccess: (operation) => setRunId(operation.id),
  });

  const mutationError = [connect.error, disconnect.error, diagnose.error, refreshCapabilities.error, startRun.error, cancelRun.error, retryRun.error]
    .find((error): error is ApiError => error instanceof ApiError);
  const queryError = [providers.error, capabilities.error, writeReadiness.error, syncRun.error]
    .find((error): error is ApiError => error instanceof ApiError);
  const currentRun = syncRun.data;
  const canCancel = currentRun && ["queued", "running", "cancelRequested"].includes(currentRun.status);
  const canRetry = currentRun && ["partiallySucceeded", "failed", "cancelled"].includes(currentRun.status);
  const providerItems = providers.data ?? [];
  const capabilityItems = capabilities.data ?? [];
  const normalizedCapabilityQuery = capabilityQuery.trim().toLocaleLowerCase("nl-BE");
  const filteredCapabilities = capabilityItems.filter((capability) =>
    (capabilityProvider === "all" || (capability.provider ?? "platform") === capabilityProvider)
    && (capabilityAvailability === "all" || capability.availability === capabilityAvailability)
    && (!normalizedCapabilityQuery || [capability.code, capability.provider, capability.explanation, capability.reasonCode]
      .some((value) => value?.toLocaleLowerCase("nl-BE").includes(normalizedCapabilityQuery))));
  const capabilityPageSize = 25;
  const capabilityPageCount = Math.max(1, Math.ceil(filteredCapabilities.length / capabilityPageSize));
  const visibleCapabilities = filteredCapabilities.slice((capabilityPage - 1) * capabilityPageSize, capabilityPage * capabilityPageSize);
  const providerSummary = summarizeProviders(providerItems);
  const connectedProviders = providerSummary.connected.length;
  const availableCapabilities = capabilityItems.filter((capability) => capability.availability === "available").length;
  const providerHealthPercent = providerSummary.active.length > 0 ? (connectedProviders / providerSummary.active.length) * 100 : null;
  const capabilityPercent = capabilityItems.length > 0 ? (availableCapabilities / capabilityItems.length) * 100 : 0;

  function submitRun(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    startRun.mutate({ provider: selectedProvider, mode: selectedMode, scope: scope.trim() });
  }

  return (
    <div className="space-y-8">
      <PageHeader eyebrow="Platformbeheer" title="Providers en mogelijkheden" description="Controleer verbindingen en los eerst concrete problemen op. Technische mogelijkheden, schrijfgereedheid en inventarisruns blijven beschikbaar als verdiepende details." />

      {isDemo ? (
        <CapabilityNotice
          availability="Read-only"
          reason="De publieke demo toont providerhealth en capabilities, maar kan geen verbindingen, diagnoses, capabilityrefreshes of inventory-runs wijzigen. Meld u met een geautoriseerd ITWorx-account aan voor platformbeheer."
        />
      ) : null}

      <SummaryStrip label="Providersamenvatting" items={[
        { label: "Providers", value: providerItems.length, detail: "Tenantgescopeerde registraties", icon: Link2 },
        { label: "Verbonden", value: connectedProviders, detail: "Healthy en actueel", icon: Activity, tone: "success" },
        { label: "Degraded", value: providerItems.filter((provider) => provider.status === "degraded" || provider.status === "reauthenticationRequired").length, detail: "Geïsoleerde providerissues", icon: Database, tone: "warning" },
        { label: "Capabilities", value: availableCapabilities, detail: `${capabilityItems.length} geëvalueerd`, icon: ShieldCheck },
      ]} />

      <section aria-label="Provider visualisaties" className="grid gap-4 lg:grid-cols-[minmax(240px,0.55fr)_minmax(0,1fr)]">
        <Card>
          <CardHeader title="Tenantconnectiviteit" description="Geregistreerde providers met onafhankelijke degraded mode." />
          <CardContent>
            <ProgressRing label="Actieve providers verbonden" value={providerHealthPercent} tone={providerSummary.issues.length === 0 ? "success" : "warning"} size="lg" detail={`${connectedProviders}/${providerSummary.active.length} actieve providers zijn verbonden; ${providerSummary.inactive.length} niet geconfigureerd.`} />
          </CardContent>
        </Card>
        <Card>
          <CardHeader title="Capabilitymix" description="Beschikbaar, read-only, unavailable en experimental blijven afzonderlijke securitysignalen." />
          <CardContent className="space-y-4">
            <CapacityBar label="Beschikbare mogelijkheden" value={availableCapabilities} max={capabilityItems.length} tone={capabilityPercent === 100 ? "success" : "brand"} />
            <DistributionBar
              label="Capabilityverdeling"
              segments={[
                { label: "available", value: availableCapabilities, tone: "success" },
                { label: "read-only", value: capabilityItems.filter((capability) => capability.availability === "readOnly").length, tone: "warning" },
                { label: "unavailable", value: capabilityItems.filter((capability) => capability.availability === "unavailable").length, tone: "danger" },
                { label: "experimental", value: capabilityItems.filter((capability) => capability.availability === "experimental").length, tone: "governance" },
              ]}
            />
          </CardContent>
        </Card>
      </section>

      {mutationError ? <ProblemPanel problem={mutationError.problem} /> : null}
      {queryError ? <ProblemPanel problem={queryError.problem} actionLabel="Opnieuw laden" onAction={() => void refreshFoundation()} /> : null}

      <section aria-labelledby="provider-status-heading" className="space-y-4">
        <div className="flex flex-wrap items-end justify-between gap-3">
          <div>
            <h2 id="provider-status-heading" className="text-xl font-semibold">Providerstatus</h2>
            <p className="mt-1 text-sm text-muted">Healthchecks en verbindingen worden per tenant geïsoleerd en door de backend gehandhaafd.</p>
          </div>
          <Button variant="secondary" size="sm" onClick={() => refreshCapabilities.mutate()} loading={refreshCapabilities.isPending} disabled={!session.data || isDemo}>
            <RefreshCw size={16} aria-hidden="true" /> Capabilities vernieuwen
          </Button>
        </div>
        {providers.isPending ? <InlineLoading label="Providerstatus laden…" /> : null}
        <div className="grid gap-4 lg:grid-cols-2">
          {providers.data?.map((provider) => (
            <Card key={provider.provider}>
              <CardHeader
                icon={<Link2 aria-hidden="true" />}
                title={providerDisplayName(provider.provider)}
                description={`${provider.authMode ?? "geen authmode"} · ${provider.version ?? "versie onbekend"}`}
              />
              <CardContent className="space-y-4">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <StatusBadge tone={providerStatusTone(provider.status)}>{providerStatusLabel(provider.status)}</StatusBadge>
                  <span className="text-xs text-muted">Gecontroleerd {formatDate(provider.checkedAt)}</span>
                </div>
                <dl className="grid grid-cols-2 gap-3 text-sm sm:grid-cols-4">
                  {Object.entries(provider.capabilitySummary ?? {}).map(([state, count]) => (
                    <div key={state}>
                      <dt className="text-xs text-muted">{state}</dt>
                      <dd className="mt-1 font-mono text-lg font-semibold">{count}</dd>
                    </div>
                  ))}
                </dl>
                {provider.capabilitySummary ? (
                  <DistributionBar
                    label={`${providerDisplayName(provider.provider)} capabilities`}
                    segments={[
                      { label: "available", value: provider.capabilitySummary.available ?? 0, tone: "success" },
                      { label: "read-only", value: provider.capabilitySummary.readOnly ?? 0, tone: "warning" },
                      { label: "unavailable", value: provider.capabilitySummary.unavailable ?? 0, tone: "danger" },
                      { label: "experimental", value: provider.capabilitySummary.experimental ?? 0, tone: "governance" },
                    ]}
                  />
                ) : null}
                <div>
                  <details>
                    <summary className="min-h-11 cursor-pointer py-2 text-xs font-semibold uppercase tracking-wide text-muted">Diagnostiek en technisch bewijs</summary>
                    <ul className="mt-1 list-disc space-y-1 pl-5 text-sm leading-6">
                      {(provider.diagnostics ?? ["Geen aanvullende diagnose beschikbaar."]).map((item) => <li key={item}>{item}</li>)}
                    </ul>
                  </details>
                </div>
                <p className="text-xs text-muted">Laatste inventory: {formatDate(provider.lastSyncAt)}</p>
                <div className="flex flex-wrap gap-2">
                  <Button size="sm" variant="secondary" onClick={() => diagnose.mutate(provider.provider)} loading={diagnose.isPending && diagnose.variables === provider.provider} disabled={!session.data || isDemo}>
                    <Activity size={16} aria-hidden="true" /> Diagnose
                  </Button>
                  {provider.provider === "graph" || provider.provider === "exchange" || provider.provider === "azure" ? (
                    <>
                      <Button size="sm" onClick={() => connect.mutate(provider.provider)} loading={connect.isPending} disabled={!session.data || isDemo}>
                        {provider.status === "connected" ? "Opnieuw verbinden" : "Verbinden"}
                      </Button>
                      {provider.status !== "disabled" && provider.status !== "notConfigured" ? (
                        <Button size="sm" variant="danger" onClick={() => disconnect.mutate(provider.provider)} loading={disconnect.isPending} disabled={!session.data || isDemo}>Verbinding verbreken</Button>
                      ) : null}
                    </>
                  ) : null}
                </div>
                {provider.provider === "graph" || provider.provider === "exchange" || provider.provider === "azure" ? (
                  <p className="text-xs text-muted">
                    Verbinden vraagt uitsluitend read-capabilitygroepen. Write-consent en write-RBAC worden niet door deze knop geactiveerd.
                  </p>
                ) : null}
              </CardContent>
            </Card>
          ))}
        </div>
      </section>

      <details className="rounded-card border bg-surface shadow-card">
        <summary className="min-h-16 cursor-pointer px-5 py-4 text-base font-semibold">Mogelijkheden en technische verklaringen <span className="ml-2 text-sm font-normal text-muted">{capabilityItems.length} gecontroleerd</span></summary>
        <CardContent className="border-t p-0">
          {capabilities.isPending ? <InlineLoading className="p-5" label="Capabilities laden…" /> : null}
          {capabilities.data ? (
            <>
            <div className="grid gap-3 border-t p-4 md:grid-cols-[minmax(240px,1fr)_180px_180px]">
              <label className="relative"><span className="sr-only">Mogelijkheden zoeken</span><Search className="pointer-events-none absolute left-3 top-3 text-muted" size={16} aria-hidden="true" /><input className="h-11 w-full rounded-control border bg-surface pl-9 pr-3 text-sm" placeholder="Zoek code, provider of verklaring" value={capabilityQuery} onChange={(event) => { setCapabilityQuery(event.target.value); setCapabilityPage(1); }} /></label>
              <label><span className="sr-only">Filter op provider</span><select className="h-11 w-full rounded-control border bg-surface px-3 text-sm" value={capabilityProvider} onChange={(event) => { setCapabilityProvider(event.target.value); setCapabilityPage(1); }}><option value="all">Alle providers</option>{Array.from(new Set(capabilityItems.map((item) => item.provider ?? "platform"))).sort().map((provider) => <option key={provider} value={provider}>{providerDisplayName(provider)}</option>)}</select></label>
              <label><span className="sr-only">Filter op status</span><select className="h-11 w-full rounded-control border bg-surface px-3 text-sm" value={capabilityAvailability} onChange={(event) => { setCapabilityAvailability(event.target.value); setCapabilityPage(1); }}><option value="all">Alle statussen</option>{Object.entries(capabilityLabels).map(([value, label]) => <option key={value} value={value}>{label}</option>)}</select></label>
              <p className="text-xs text-muted md:col-span-3" role="status">{filteredCapabilities.length} van {capabilityItems.length} mogelijkheden · pagina {capabilityPage} van {capabilityPageCount}</p>
            </div>
            <DataTableContainer
              aria-label="Providerstatussen"
              className="rounded-none border-x-0 border-b-0 shadow-none"
              tabIndex={0}
            >
            <DataTable className="min-w-[760px]">
              <DataTableHead>
                <DataTableRow><DataTableHeaderCell scope="col">Capability</DataTableHeaderCell><DataTableHeaderCell scope="col">Provider</DataTableHeaderCell><DataTableHeaderCell scope="col">Status</DataTableHeaderCell><DataTableHeaderCell scope="col">Verklaring</DataTableHeaderCell></DataTableRow>
              </DataTableHead>
              <tbody className="divide-y">
                {visibleCapabilities.map((capability) => (
                  <DataTableRow key={`${capability.provider ?? "platform"}-${capability.code}`}>
                    <DataTableHeaderCell className="font-mono text-xs" scope="row">{capability.code}</DataTableHeaderCell>
                    <DataTableCell>{capability.provider ?? "platform"}</DataTableCell>
                    <DataTableCell><StatusBadge tone={capabilityTone(capability.availability)}>{capabilityLabels[capability.availability] ?? capability.availability}</StatusBadge></DataTableCell>
                    <DataTableCell className="leading-6">
                      <p>{capability.explanation ?? "Geen aanvullende uitleg."}</p>
                      {capability.reasonCode ? <p className="mt-1 font-mono text-xs text-muted">{capability.reasonCode}</p> : null}
                      {(capability.requiredConditions?.length ?? 0) > 0 ? <p className="mt-1 text-xs text-muted">Voorwaarden: {capability.requiredConditions?.join(", ")}</p> : null}
                    </DataTableCell>
                  </DataTableRow>
                ))}
              </tbody>
            </DataTable>
            </DataTableContainer>
            {capabilityPageCount > 1 ? <div className="flex items-center justify-between gap-3 border-t p-4"><Button size="sm" variant="secondary" disabled={capabilityPage === 1} onClick={() => setCapabilityPage((page) => Math.max(1, page - 1))}>Vorige</Button><span className="text-xs text-muted">Pagina {capabilityPage} van {capabilityPageCount}</span><Button size="sm" variant="secondary" disabled={capabilityPage === capabilityPageCount} onClick={() => setCapabilityPage((page) => Math.min(capabilityPageCount, page + 1))}>Volgende</Button></div> : null}
            </>
          ) : null}
        </CardContent>
      </details>

      <details className="rounded-card border bg-surface shadow-card">
        <summary className="flex min-h-16 cursor-pointer items-center gap-3 px-5 py-4 text-base font-semibold"><KeyRound size={18} aria-hidden="true" />Gereedheid voor wijzigingen {writeReadiness.data ? <StatusBadge tone={readinessTone(writeReadiness.data.status)}>{writeReadiness.data.status}</StatusBadge> : null}</summary>
        <CardContent className="space-y-5 border-t">
          {writeReadiness.isPending ? <InlineLoading label="Write readiness laden…" /> : null}
          {writeReadiness.data ? (
            <>
              <CapabilityNotice availability={writeReadiness.data.status === "ready" ? "Available" : writeReadiness.data.status === "planning" ? "Read-only" : "Unavailable"} reason="Een providerlogin alleen is onvoldoende: delegated permissions, provider-RBAC, tenantgrant, expliciete mode, UTC-window en exacte targetallowlist worden server-side gecombineerd." />
              <div className="flex flex-wrap items-center gap-3">
                <StatusBadge tone={readinessTone(writeReadiness.data.status)}>{writeReadiness.data.status}</StatusBadge>
                <span className="text-sm text-muted">
                  {writeReadiness.data.profile} · mode {writeReadiness.data.mode} · {writeReadiness.data.allowedTargetCount} exacte targets
                </span>
              </div>
              <dl className="grid gap-3 text-sm sm:grid-cols-2 lg:grid-cols-4">
                <div className="rounded-control border bg-surface-raised p-3"><dt className="text-xs text-muted">Ownercontrol</dt><dd className="mt-1 font-medium">{writeReadiness.data.controlStatus}</dd></div>
                <div className="rounded-control border bg-surface-raised p-3"><dt className="text-xs text-muted">Tenantbinding</dt><dd className="mt-1 font-medium">{writeReadiness.data.profile === "mock" ? "n.v.t." : writeReadiness.data.tenantMatches ? "exact" : "geblokkeerd"}</dd></div>
                <div className="rounded-control border bg-surface-raised p-3"><dt className="text-xs text-muted">Execute-scope</dt><dd className="mt-1 font-medium">{writeReadiness.data.tenantExecuteScope ? "aanwezig" : "ontbreekt"}</dd></div>
                <div className="rounded-control border bg-surface-raised p-3"><dt className="text-xs text-muted">UTC-window</dt><dd className="mt-1 font-medium">{writeReadiness.data.windowStatus}</dd></div>
              </dl>
              <ul className="grid gap-3 lg:grid-cols-2" aria-label="Write-readinesschecks">
                {writeReadiness.data.checks.map((check) => (
                  <li key={check.code} className="rounded-control border bg-surface-raised p-4">
                    <div className="flex items-center justify-between gap-3">
                      <span className="font-mono text-xs">{check.code}</span>
                      <StatusBadge tone={check.status === "pass" ? "success" : check.status === "blocked" ? "danger" : "neutral"}>{check.status}</StatusBadge>
                    </div>
                    <p className="mt-2 text-sm">{check.explanation}</p>
                    {check.status === "blocked" ? <p className="mt-2 text-xs text-muted">{check.recoveryAction}</p> : null}
                  </li>
                ))}
              </ul>
              {writeReadiness.data.authorizations.length > 0 ? (
                <div className="overflow-x-auto rounded-control border">
                  <table className="w-full min-w-[880px] text-left text-sm">
                    <thead className="border-b bg-surface-raised text-xs uppercase tracking-wide text-muted">
                      <tr><th className="px-4 py-3">Actie / target</th><th className="px-4 py-3">Provider</th><th className="px-4 py-3">Capability</th><th className="px-4 py-3">Benodigd</th><th className="px-4 py-3">Before-state</th></tr>
                    </thead>
                    <tbody className="divide-y">
                      {writeReadiness.data.authorizations.map((authorization) => (
                        <tr key={`${authorization.actionCode}-${authorization.targetIdSuffix}`}>
                          <td className="px-4 py-3 align-top"><p className="font-mono text-xs">{authorization.actionCode}</p><p className="mt-1">{authorization.targetName} · {authorization.targetIdSuffix}</p></td>
                          <td className="px-4 py-3 align-top">{authorization.provider}</td>
                          <td className="px-4 py-3 align-top"><StatusBadge tone={capabilityTone(authorization.capabilityAvailability)}>{authorization.capabilityAvailability}</StatusBadge><p className="mt-1 font-mono text-xs text-muted">{authorization.capabilityCode}</p></td>
                          <td className="px-4 py-3 align-top text-xs leading-5">{authorization.requiredConditions.join(", ") || "Geen extra providerconditie"}</td>
                          <td className="px-4 py-3 align-top"><StatusBadge tone={authorization.beforeStateHashConfigured ? "success" : "attention"}>{authorization.beforeStateHashConfigured ? "vastgelegd" : "na preview vastleggen"}</StatusBadge></td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              ) : <p className="text-sm text-muted">Er zijn geen exacte live-targetautorisaties. Een prefix of geldige providerlogin is nooit voldoende.</p>}
              <p className="text-xs leading-5 text-muted">
                Deze pagina wijzigt geen permissions, RBAC, mode of allowlist. Ownercontrol blijft buiten Git; iedere actie vereist daarna nog live refresh, preview, confirmation, validatie en audit.
              </p>
            </>
          ) : null}
        </CardContent>
      </details>

      <details className="rounded-card border bg-surface shadow-card">
        <summary className="flex min-h-16 cursor-pointer items-center gap-3 px-5 py-4 text-base font-semibold"><Database size={18} aria-hidden="true" />Inventaris vernieuwen</summary>
        <CardContent className="space-y-5 border-t">
          <form onSubmit={submitRun} className="grid items-end gap-3 sm:grid-cols-2 lg:grid-cols-[1fr_1fr_2fr_auto]">
            <div>
              <label htmlFor="inventory-provider" className="mb-1 block text-sm font-medium">Provider</label>
              <select
                id="inventory-provider"
                value={selectedProvider}
                onChange={(event) => {
                  const provider = event.target.value;
                  setSelectedProvider(provider);
                  setScope(provider === "exchange" ? "mailboxes" : provider === "azure" ? "resources" : "users");
                }}
                className="h-10 w-full rounded-control border bg-surface px-3 text-sm"
              >
                {providers.data?.map((provider) => <option key={provider.provider} value={provider.provider}>{provider.provider}</option>)}
              </select>
            </div>
            <div>
              <label htmlFor="inventory-mode" className="mb-1 block text-sm font-medium">Syncmodus</label>
              <select id="inventory-mode" value={selectedMode} onChange={(event) => setSelectedMode(event.target.value as SyncRunRequest["mode"])} className="h-10 w-full rounded-control border bg-surface px-3 text-sm">
                <option value="full">full</option><option value="delta">delta</option><option value="scoped">scoped</option>
              </select>
            </div>
            <div>
              <label htmlFor="inventory-scope" className="mb-1 block text-sm font-medium">Inventoryscope</label>
              <input id="inventory-scope" value={scope} onChange={(event) => setScope(event.target.value)} required className="h-10 w-full rounded-control border bg-surface px-3 text-sm" placeholder="users, licenses, mailboxes of resources" />
            </div>
            <Button type="submit" loading={startRun.isPending} disabled={!session.data || providers.isPending || isDemo}>Inventory starten</Button>
          </form>

          {currentRun ? (
            <section aria-label="Inventory-runstatus" aria-live="polite" className="rounded-card border bg-surface-raised p-4">
              <div className="flex flex-wrap items-center justify-between gap-3">
                <div className="flex items-center gap-3"><StatusBadge tone={runTone(currentRun.status)}>{currentRun.status}</StatusBadge><span className="font-mono text-xs text-muted">{currentRun.id}</span></div>
                <div className="flex gap-2">
                  {canCancel ? <Button size="sm" variant="danger" onClick={() => cancelRun.mutate(currentRun.id)} loading={cancelRun.isPending} disabled={isDemo}>Annuleren</Button> : null}
                  {canRetry ? <Button size="sm" variant="secondary" onClick={() => retryRun.mutate(currentRun.id)} loading={retryRun.isPending} disabled={isDemo}>Opnieuw proberen</Button> : null}
                </div>
              </div>
              <dl className="mt-4 grid gap-3 text-sm sm:grid-cols-2 lg:grid-cols-4">
                <div><dt className="text-xs text-muted">Provider / modus</dt><dd className="mt-1">{currentRun.provider} · {currentRun.mode}</dd></div>
                <div><dt className="text-xs text-muted">Poging</dt><dd className="mt-1 font-mono">{currentRun.attempt ?? 0}</dd></div>
                <div><dt className="text-xs text-muted">Gestart</dt><dd className="mt-1">{formatDate(currentRun.startedAt)}</dd></div>
                <div><dt className="text-xs text-muted">Freshness</dt><dd className="mt-1">{currentRun.freshness?.state ?? "unknown"} · {formatDate(currentRun.freshness?.collectedAt)}</dd></div>
              </dl>
              <div className="mt-4 flex flex-wrap gap-4 text-sm">
                {Object.entries(currentRun.counts ?? {}).map(([name, count]) => <span key={name}><span className="text-muted">{name}</span> <strong className="font-mono">{count}</strong></span>)}
              </div>
              {(currentRun.errors?.length ?? 0) > 0 ? (
                <ul className="mt-4 space-y-2">
                  {currentRun.errors?.map((error) => <li key={`${error.code}-${error.technicalReference ?? "safe"}`} className="rounded-control border border-danger bg-danger-soft p-3 text-sm"><strong>{error.code}</strong>: {error.safeMessage}</li>)}
                </ul>
              ) : null}
            </section>
          ) : <p className="text-sm text-muted">In deze browsersessie is nog geen inventory-run gestart. Eerdere freshness blijft zichtbaar per provider.</p>}
        </CardContent>
      </details>
    </div>
  );
}
