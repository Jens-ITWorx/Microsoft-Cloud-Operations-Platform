"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Activity,
  Building2,
  Cloud,
  GitCompareArrows,
  Network,
  RefreshCw,
  Save,
  ServerCog,
  Settings2,
  ShieldCheck,
} from "lucide-react";
import { useEffect, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { BulkSelectionBar } from "@/components/ui/bulk-selection-bar";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import { TopologyView } from "@/components/ui/topology-view";
import {
  ApiError,
  apiFetch,
  type OperationReference,
  type SyncRun,
  type TenancyOverview,
  type TenantComparison,
  type TenantContext,
  type TenantProfileUpdate,
  type SessionContext,
} from "@/lib/api/client";
import { InlineLoading } from "@/components/ui/loading-indicators";

const terminalRunStates = new Set(["succeeded", "partiallySucceeded", "failed", "cancelled"]);

function tone(value: string): "success" | "attention" | "danger" | "neutral" {
  if (["active", "healthy", "connected", "succeeded"].includes(value)) return "success";
  if (["degraded", "read-only", "gdap", "lighthouse", "partiallySucceeded"].includes(value)) return "attention";
  if (["expired", "revoked", "unavailable", "failed"].includes(value)) return "danger";
  return "neutral";
}

const labels: Record<string, string> = {
  active: "Actief",
  healthy: "Gezond",
  connected: "Verbonden",
  succeeded: "Geslaagd",
  degraded: "Verminderd",
  "read-only": "Alleen-lezen",
  planning: "Planning",
  change: "Wijzigen",
  gdap: "GDAP",
  lighthouse: "Azure Lighthouse",
  direct: "Rechtstreeks",
  expired: "Verlopen",
  revoked: "Ingetrokken",
  unavailable: "Niet beschikbaar",
  failed: "Mislukt",
  development: "Ontwikkeling",
  test: "Test",
  acceptance: "Acceptatie",
  sandbox: "Sandbox",
  production: "Productie",
  public: "Microsoft Public Cloud",
  usgov: "Microsoft US Government",
  usGovernment: "Microsoft US Government",
  usGovernmentDoD: "Microsoft US Government DoD",
  china: "Microsoft China",
  cloud: "Cloudzone",
  hybrid: "Hybride zone",
};

function label(value: string): string {
  return labels[value] ?? value;
}

function date(value?: string | null): string {
  return value
    ? new Intl.DateTimeFormat("nl-BE", { dateStyle: "medium", timeStyle: "short" }).format(new Date(value))
    : "Niet begrensd";
}

export function TenancyHybridFoundation() {
  const queryClient = useQueryClient();
  const [selectedTenants, setSelectedTenants] = useState<string[] | null>(null);
  const [hybridRunId, setHybridRunId] = useState<string | null>(null);
  const [profileSaved, setProfileSaved] = useState(false);
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const isDemo = session.data?.demo === true;
  const overview = useQuery({
    queryKey: ["tenancy"],
    queryFn: () => apiFetch<TenancyOverview>("/api/v1/tenancy"),
    refetchInterval: 30_000,
  });
  const comparison = useMutation({
    mutationFn: (tenantIds: string[]) =>
      apiFetch<TenantComparison>("/api/v1/tenancy/comparison", {
        method: "POST",
        body: JSON.stringify({ tenantIds }),
      }),
  });
  const updateProfile = useMutation({
    mutationFn: (profile: TenantProfileUpdate) =>
      apiFetch<TenantContext>("/api/v1/tenancy/profile", {
        method: "PUT",
        body: JSON.stringify(profile),
      }),
    onMutate: () => setProfileSaved(false),
    onSuccess: async () => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ["tenancy"] }),
        queryClient.invalidateQueries({ queryKey: ["session"] }),
      ]);
      setProfileSaved(true);
    },
  });
  const startHybridSync = useMutation({
    mutationFn: () =>
      apiFetch<OperationReference>("/api/v1/sync-runs", {
        method: "POST",
        body: JSON.stringify({
          provider: "hybridad",
          mode: "full",
          scope: "hybrid-directory",
        }),
      }),
    onSuccess: (operation) => setHybridRunId(operation.id),
  });
  const hybridRun = useQuery({
    queryKey: ["hybrid-run", hybridRunId],
    queryFn: () => apiFetch<SyncRun>(`/api/v1/sync-runs/${hybridRunId}`),
    enabled: hybridRunId !== null,
    refetchInterval: (query) => terminalRunStates.has(query.state.data?.status ?? "") ? false : 500,
  });

  useEffect(() => {
    if (hybridRun.data && terminalRunStates.has(hybridRun.data.status)) {
      void queryClient.invalidateQueries({ queryKey: ["tenancy"] });
    }
  }, [hybridRun.data, queryClient]);

  const data = overview.data;
  const activeTenant = data?.tenants.find((tenant) => tenant.active);

  const problem = [overview.error, updateProfile.error, comparison.error, startHybridSync.error, hybridRun.error]
    .find((error): error is ApiError => error instanceof ApiError);
  const canEditProfile = Boolean(
    activeTenant
    && !isDemo
    && session.data?.roles.includes("Platform Administrator")
    && activeTenant.actionScopes.includes("execute")
    && (activeTenant.domainScopes.includes("configuration") || activeTenant.domainScopes.includes("tenant"))
    && activeTenant.resourceScopes.includes("tenant"),
  );
  const canStartHybridSync = Boolean(
    activeTenant
    && !isDemo
    && activeTenant.actionScopes.includes("execute")
    && (activeTenant.domainScopes.includes("hybrid") || activeTenant.domainScopes.includes("tenant"))
    && activeTenant.resourceScopes.includes("tenant"),
  );
  const comparableTenantIds = data?.tenants
    .filter((tenant) => tenant.actionScopes.includes("compare"))
    .map((tenant) => tenant.tenantId)
    ?? [];
  const effectiveSelectedTenants = selectedTenants
    ?? comparableTenantIds;

  return (
    <div className="space-y-6">
      <PageHeader eyebrow="Tenants en hybride beheer" title="Tenantportfolio en uitvoeringszones" description="Bekijk welke tenant actief is, welke klantrelaties toegang geven en waar provideracties mogen worden uitgevoerd. De server blijft iedere scope afzonderlijk afdwingen." actions={<Button
          variant="secondary"
          loading={overview.isFetching}
          onClick={() => queryClient.invalidateQueries({ queryKey: ["tenancy"] })}
        >
          <RefreshCw size={16} aria-hidden="true" />
          Vernieuwen
        </Button>} />

      {problem ? <ProblemPanel problem={problem.problem} /> : null}
      {isDemo ? (
        <DemoReadOnlyNotice
          title="Tenantprofielen blijven ongewijzigd in de gastdemo"
          description="Je kunt de volledige tenant- en hybridetopologie bekijken en tussen fictieve demotenants wisselen. Naam, omgeving en Microsoftconfiguratie blijven strikt alleen-lezen."
        />
      ) : null}

      {data ? (
        <>
          <SummaryStrip items={[
            { label: "Beheerde tenants", value: data.tenants.length, detail: "Control-plane metadata", icon: Building2, tone: "brand" },
            { label: "Actieve context", value: data.tenants.find((tenant) => tenant.active)?.displayName ?? "geen", detail: "Server-side tenantbinding", icon: ShieldCheck, tone: "success" },
            { label: "Delegated relaties", value: data.delegatedRelationships.length, detail: "GDAP en Lighthouse evidence", icon: GitCompareArrows, tone: data.delegatedRelationships.length ? "brand" : "neutral" },
            { label: "Sovereign clouds", value: data.sovereignClouds.length, detail: "Geen cross-cloud tokenhergebruik", icon: Cloud, tone: "neutral" },
          ]} />
          {activeTenant ? (
            <Card>
              <CardHeader
                title="Actief tenantprofiel"
                description="Beheer herkenbare platformmetadata zonder de immutable Microsoft tenant-ID, het primaire domein of de cloudboundary te wijzigen. Elke wijziging is versiegebonden en geaudit."
                icon={<Settings2 size={20} aria-hidden="true" />}
              />
              <CardContent>
                <form
                  className="grid gap-5 xl:grid-cols-[minmax(0,1.3fr)_minmax(260px,0.7fr)]"
                  key={`${activeTenant.tenantId}:${activeTenant.profileVersion}`}
                  onChange={() => setProfileSaved(false)}
                  onSubmit={(event) => {
                    event.preventDefault();
                    if (!canEditProfile) return;
                    const form = new FormData(event.currentTarget);
                    updateProfile.mutate({
                      displayName: String(form.get("displayName") ?? "").trim(),
                      environment: String(form.get("environment") ?? "") as TenantProfileUpdate["environment"],
                      expectedVersion: activeTenant.profileVersion,
                      reason: String(form.get("reason") ?? "").trim(),
                    });
                  }}
                >
                  <div className="grid gap-4 sm:grid-cols-2">
                    <label className="text-sm font-medium">
                      Weergavenaam
                      <input
                        className="mt-1 block w-full rounded-control border bg-surface px-3 py-2 font-normal"
                        disabled={!canEditProfile || updateProfile.isPending}
                        defaultValue={activeTenant.displayName}
                        maxLength={200}
                        minLength={2}
                        name="displayName"
                        required
                      />
                    </label>
                    <label className="text-sm font-medium">
                      Lifecycleomgeving
                      <select
                        className="mt-1 block w-full rounded-control border bg-surface px-3 py-2 font-normal"
                        defaultValue={activeTenant.environment}
                        disabled={!canEditProfile || updateProfile.isPending}
                        name="environment"
                      >
                        {(["development", "test", "acceptance", "sandbox", "production"] as const).map((environment) => (
                          <option key={environment} value={environment}>{label(environment)}</option>
                        ))}
                      </select>
                    </label>
                    <label className="text-sm font-medium sm:col-span-2">
                      Reden voor wijziging
                      <textarea
                        className="mt-1 block min-h-24 w-full rounded-control border bg-surface px-3 py-2 font-normal"
                        disabled={!canEditProfile || updateProfile.isPending}
                        maxLength={500}
                        minLength={5}
                        name="reason"
                        placeholder="Bijvoorbeeld: gecontroleerde promotie na releasevalidatie."
                        required
                      />
                    </label>
                    <div className="flex flex-wrap items-center gap-3 sm:col-span-2">
                      <Button
                        disabled={!canEditProfile}
                        loading={updateProfile.isPending}
                        type="submit"
                      >
                        <Save size={16} aria-hidden="true" />
                        Profiel opslaan
                      </Button>
                      {profileSaved ? <p className="text-sm font-medium text-success" role="status">Profiel geaudit bijgewerkt.</p> : null}
                      {!canEditProfile && !isDemo ? <p className="text-sm text-muted">Platform Administrator en configuration/execute-grant vereist.</p> : null}
                    </div>
                  </div>
                  <dl className="grid content-start gap-3 rounded-control border bg-surface-raised p-4 text-sm">
                    <div><dt className="font-medium">Primair domein</dt><dd className="mt-1 break-all text-muted">{activeTenant.primaryDomain}</dd></div>
                    <div><dt className="font-medium">Microsoft-cloud</dt><dd className="mt-1 text-muted">{label(activeTenant.cloud)}</dd></div>
                    <div><dt className="font-medium">Profielversie</dt><dd className="mt-1 font-mono text-muted">{activeTenant.profileVersion}</dd></div>
                    <div><dt className="font-medium">Werkmodus</dt><dd className="mt-1 text-muted">{label(activeTenant.mode)}</dd></div>
                  </dl>
                </form>
              </CardContent>
            </Card>
          ) : null}
          <TopologyView label="Tenant- en cloudtopologie" nodes={data.tenants.map((tenant) => ({ id: tenant.tenantId, label: tenant.displayName, detail: `${tenant.primaryDomain} · ${label(tenant.cloud)}`, status: <StatusBadge tone={tenant.active ? "success" : tone(tenant.status)}>{tenant.active ? "Actieve tenant" : tenant.displayName.toLocaleLowerCase("nl-BE").includes("demo") ? "Klantdemo" : label(tenant.status)}</StatusBadge> }))} />
          <section aria-label="Tenantportfolio" className="grid gap-4 lg:grid-cols-2">
            {data.tenants.map((tenant) => (
              <Card key={tenant.tenantId} className={tenant.active ? "ring-2 ring-brand" : undefined}>
                <CardHeader
                  title={tenant.displayName}
                  description={`${tenant.primaryDomain} · ${label(tenant.environment)}`}
                  icon={<Building2 size={20} aria-hidden="true" />}
                />
                <CardContent className="space-y-4">
                  <div className="flex flex-wrap gap-2">
                    <StatusBadge tone={tone(tenant.status)}>{label(tenant.status)}</StatusBadge>
                    <StatusBadge tone={tone(tenant.delegationModel)}>{label(tenant.delegationModel)}</StatusBadge>
                    <StatusBadge tone="neutral">{label(tenant.cloud)}</StatusBadge>
                    <StatusBadge tone={tone(tenant.mode)}>{label(tenant.mode)}</StatusBadge>
                    {tenant.active ? <StatusBadge tone="success">Actieve tenant</StatusBadge> : tenant.displayName.toLocaleLowerCase("nl-BE").includes("demo") ? <StatusBadge tone="attention">Klantdemo</StatusBadge> : null}
                  </div>
                  <dl className="grid gap-3 text-sm sm:grid-cols-2">
                    <div>
                      <dt className="font-medium">Domeinscope</dt>
                      <dd className="mt-1 text-muted">{tenant.domainScopes.join(", ")}</dd>
                    </div>
                    <div>
                      <dt className="font-medium">Actiescope</dt>
                      <dd className="mt-1 text-muted">{tenant.actionScopes.join(", ")}</dd>
                    </div>
                    <div>
                      <dt className="font-medium">Resourcescope</dt>
                      <dd className="mt-1 text-muted">{tenant.resourceScopes.join(", ")}</dd>
                    </div>
                    <div>
                      <dt className="font-medium">Grant verloopt</dt>
                      <dd className="mt-1 text-muted">{date(tenant.expiresAt)}</dd>
                    </div>
                  </dl>
                </CardContent>
              </Card>
            ))}
          </section>

          <section className="grid gap-6 xl:grid-cols-[1.2fr_1fr]">
            <Card>
              <CardHeader
                title="Gedelegeerd beheer"
                description="Klantgoedgekeurde GDAP- en Lighthouse-relaties bewijzen toegang, maar geven nooit automatisch wijzigingsrechten."
                icon={<ShieldCheck size={20} aria-hidden="true" />}
              />
              <CardContent>
                {data.delegatedRelationships.length ? (
                  <div className="space-y-4">
                    {data.delegatedRelationships.map((relationship) => {
                      const tenant = data.tenants.find((item) => item.tenantId === relationship.tenantId);
                      return (
                        <article key={`${relationship.tenantId}-${relationship.model}`} className="rounded-control border bg-surface-raised p-4">
                          <div className="flex flex-wrap items-center justify-between gap-2">
                            <div>
                              <h3 className="font-medium">{tenant?.displayName ?? relationship.tenantId}</h3>
                              <p className="text-sm text-muted">{relationship.model.toUpperCase()}</p>
                            </div>
                            <StatusBadge tone={tone(relationship.status)}>{label(relationship.status)}</StatusBadge>
                          </div>
                          <p className="mt-3 text-sm"><span className="font-medium">Rollen:</span> {relationship.roleScopes.join(", ")}</p>
                          <p className="mt-1 text-sm"><span className="font-medium">Resources:</span> {relationship.resourceScopes.join(", ")}</p>
                          <p className="mt-2 text-xs text-muted">Gecontroleerd {date(relationship.lastVerifiedAt)} · verloopt {date(relationship.expiresAt)}</p>
                        </article>
                      );
                    })}
                  </div>
                ) : <p className="text-sm text-muted">Geen delegated relaties in de actieve portfolio.</p>}
              </CardContent>
            </Card>

            <Card>
              <CardHeader
                title="Cloudgrenzen"
                description="Aanmelding, Graph en Azure Resource Manager blijven per cloud gescheiden; tokens zijn nooit tussen clouds herbruikbaar."
                icon={<Cloud size={20} aria-hidden="true" />}
              />
              <CardContent className="space-y-3">
                {data.sovereignClouds.map((cloud) => (
                  <article key={cloud.cloud} className="rounded-control border p-3 text-sm">
                    <div className="flex items-center justify-between gap-2">
                      <span className="font-medium">{label(cloud.cloud)}</span>
                      {cloud.current ? <StatusBadge tone="success">actief</StatusBadge> : null}
                    </div>
                    <dl className="mt-2 space-y-1 break-all text-xs text-muted">
                      <div><dt className="inline font-medium text-ink">Authority: </dt><dd className="inline">{cloud.authorityHost}</dd></div>
                      <div><dt className="inline font-medium text-ink">Graph: </dt><dd className="inline">{cloud.graphEndpoint}</dd></div>
                      <div><dt className="inline font-medium text-ink">ARM: </dt><dd className="inline">{cloud.azureResourceManagerEndpoint}</dd></div>
                    </dl>
                  </article>
                ))}
              </CardContent>
            </Card>
          </section>

          <Card>
            <CardHeader
              title="Tenants vergelijken"
              description="Alleen totalen van expliciet geselecteerde tenants; geen objectlijsten, zoekresultaten of uitvoering over tenantgrenzen heen."
              icon={<GitCompareArrows size={20} aria-hidden="true" />}
            />
            <CardContent className="space-y-4">
              <div className="flex flex-wrap items-end gap-3">
                {data.tenants.map((tenant) => (
                  <label key={tenant.tenantId} className="flex items-center gap-2 rounded-control border bg-surface-raised px-3 py-2 text-sm">
                    <input
                      type="checkbox"
                      disabled={!tenant.actionScopes.includes("compare")}
                      checked={effectiveSelectedTenants.includes(tenant.tenantId)}
                      onChange={(event) => setSelectedTenants((current) =>
                        event.target.checked
                          ? [...(current ?? effectiveSelectedTenants), tenant.tenantId]
                          : (current ?? effectiveSelectedTenants).filter((id) => id !== tenant.tenantId))}
                    />
                    {tenant.displayName}
                    {!tenant.actionScopes.includes("compare") ? " · geen compare-scope" : null}
                  </label>
                ))}
              </div>
              <BulkSelectionBar count={effectiveSelectedTenants.length} onClear={() => setSelectedTenants([])} className="static shadow-card">
                <Button
                  size="sm"
                  disabled={effectiveSelectedTenants.length < 2}
                  loading={comparison.isPending}
                  onClick={() => comparison.mutate(effectiveSelectedTenants)}
                >
                  Vergelijk aggregaten
                </Button>
              </BulkSelectionBar>
              {comparison.data ? (
                <div className="overflow-x-auto" role="region" aria-label="Vergelijking van tenants" tabIndex={0}>
                  <table className="w-full min-w-[760px] text-left text-sm">
                    <thead className="border-b text-muted">
                      <tr>
                        <th className="py-2 pr-4">Tenant</th>
                        <th className="py-2 pr-4">Cloud</th>
                        <th className="py-2 pr-4">Delegatie</th>
                        <th className="py-2 pr-4">Objecten</th>
                        <th className="py-2 pr-4">Findings</th>
                        <th className="py-2 pr-4">Open jobs</th>
                        <th className="py-2">Providerissues</th>
                      </tr>
                    </thead>
                    <tbody>
                      {comparison.data.tenants.map((tenant) => (
                        <tr key={tenant.tenantId} className="border-b last:border-0">
                          <td className="py-3 pr-4 font-medium">{tenant.displayName}</td>
                          <td className="py-3 pr-4">{label(tenant.cloud)}</td>
                          <td className="py-3 pr-4">{label(tenant.delegationModel)}</td>
                          <td className="py-3 pr-4">{tenant.managedObjectCount}</td>
                          <td className="py-3 pr-4">{tenant.findingCount}</td>
                          <td className="py-3 pr-4">{tenant.openJobCount}</td>
                          <td className="py-3">{tenant.degradedProviderCount}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                  <p className="mt-3 text-xs text-muted">{comparison.data.limitations.join(" ")}</p>
                </div>
              ) : null}
            </CardContent>
          </Card>

          <section className="grid gap-6 xl:grid-cols-[1fr_1.2fr]">
            <Card>
              <CardHeader
              title="Tenantgebonden uitvoeringszones"
              description="De server controleert tenant, provider en toegestane operatie voordat een uitvoeringsproces werk ontvangt."
                icon={<ServerCog size={20} aria-hidden="true" />}
              />
              <CardContent className="space-y-3">
                {data.workerAssignments.map((assignment) => (
                  <article key={`${assignment.workerId}-${assignment.tenantId}-${assignment.providerCode}`} className="rounded-control border p-3 text-sm">
                    <div className="flex flex-wrap items-center justify-between gap-2">
                      <span className="font-medium">{assignment.zoneDisplayName}</span>
                      <StatusBadge tone={tone(assignment.zoneStatus)}>{label(assignment.zoneStatus)}</StatusBadge>
                    </div>
                    <p className="mt-2 text-muted">{label(assignment.zoneType)} · {assignment.networkBoundary}</p>
                    <p className="mt-1"><span className="font-medium">Provider:</span> {assignment.providerCode}</p>
                    <p className="mt-1"><span className="font-medium">Operations:</span> {assignment.operations.join(", ")}</p>
                    <p className="mt-2 break-all text-xs text-muted">{assignment.workerId}</p>
                  </article>
                ))}
              </CardContent>
            </Card>

            <Card>
              <CardHeader
                title="Hybride Active Directory"
                description="Alleen-lezen connector- en objectmetadata; geen Domain Admin-geheim, AD-wijziging of overdracht van de gezaghebbende bron."
                icon={<Network size={20} aria-hidden="true" />}
              />
              <CardContent className="space-y-4">
                {data.hybridDirectory ? (
                  <>
                    <div className="flex flex-wrap items-center justify-between gap-3">
                      <div>
                        <p className="font-medium">{data.hybridDirectory.forestName}</p>
                        <p className="text-sm text-muted">{data.hybridDirectory.connectorType} · zone {data.hybridDirectory.workerZoneCode}</p>
                      </div>
                      <div className="flex items-center gap-2">
                        <StatusBadge tone={tone(data.hybridDirectory.status)}>{label(data.hybridDirectory.status)}</StatusBadge>
                        <Button
                          aria-describedby={!canStartHybridSync && !isDemo ? "hybrid-sync-permission" : undefined}
                          loading={startHybridSync.isPending}
                          disabled={!canStartHybridSync}
                          onClick={() => startHybridSync.mutate()}
                          size="sm"
                        >
                          <Activity size={15} aria-hidden="true" />
                          Alleen-lezen synchroniseren
                        </Button>
                      </div>
                    </div>
                    {!canStartHybridSync && !isDemo ? (
                      <p className="text-xs text-muted" id="hybrid-sync-permission">
                        Voor synchronisatie is een actieve hybrid/execute-grant voor de tenantresource vereist.
                      </p>
                    ) : null}
                    {hybridRun.data ? (
                      <div className="rounded-control border bg-surface-raised p-3 text-sm" aria-live="polite">
                        Inventoryrun <span className="font-mono">{hybridRun.data.id.slice(0, 8)}</span>{" "}
                        <StatusBadge tone={tone(hybridRun.data.status)}>{hybridRun.data.status}</StatusBadge>
                      </div>
                    ) : null}
                    <ul className="space-y-1 text-sm text-muted">
                      {data.hybridDirectory.diagnostics.map((diagnostic) => <li key={diagnostic}>• {diagnostic}</li>)}
                    </ul>
                    <div className="overflow-x-auto" role="region" aria-label="Hybrid AD-objecten" tabIndex={0}>
                      <table className="w-full min-w-[580px] text-left text-sm">
                        <thead className="border-b text-muted">
                          <tr>
                            <th className="py-2 pr-4">Object</th>
                            <th className="py-2 pr-4">Type</th>
                            <th className="py-2 pr-4">Gezaghebbende bron</th>
                            <th className="py-2">Freshness</th>
                          </tr>
                        </thead>
                        <tbody>
                          {data.hybridDirectory.objects.map((item) => (
                            <tr key={item.id} className="border-b last:border-0">
                              <td className="py-3 pr-4"><span className="font-medium">{item.displayName}</span><br /><span className="text-xs text-muted">{item.canonicalName}</span></td>
                              <td className="py-3 pr-4">{item.objectType}</td>
                              <td className="py-3 pr-4">{item.sourceOfAuthority}</td>
                              <td className="py-3">{date(item.collectedAt)}</td>
                            </tr>
                          ))}
                        </tbody>
                      </table>
                    </div>
                  </>
                ) : <p className="text-sm text-muted">Geen Hybrid AD-profiel voor de actieve tenant.</p>}
              </CardContent>
            </Card>
          </section>

          <Card>
            <CardHeader title="Afgedwongen securityboundary" icon={<ShieldCheck size={20} aria-hidden="true" />} />
            <CardContent>
              <ul className="grid gap-2 text-sm md:grid-cols-2">
                {data.securityBoundary.map((item) => <li key={item} className="rounded-control border bg-surface-raised p-3">✓ {item}</li>)}
              </ul>
            </CardContent>
          </Card>
        </>
      ) : (
        <Card>
          <CardContent><InlineLoading label="Tenantportfolio laden…" /></CardContent>
        </Card>
      )}
    </div>
  );
}
