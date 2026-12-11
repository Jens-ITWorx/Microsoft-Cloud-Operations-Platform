"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowRight, Database, KeyRound, ServerCog, ShieldCheck } from "lucide-react";
import Link from "next/link";
import { FormEvent, useState } from "react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { CapabilityNotice } from "@/components/ui/capability-notice";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { WorkflowProgress } from "@/components/ui/workflow-progress";
import {
  ApiError,
  apiFetch,
  type AuthFlowReference,
  type BootstrapAdminRequest,
  type OperationReference,
  type ProviderHealth,
  type SessionContext,
  type SetupStatus,
  type TenantContext,
  type TenantProfileInput,
} from "@/lib/api/client";
import { InlineLoading } from "@/components/ui/loading-indicators";

const steps = [
  { code: "administrator", label: "Administrator" },
  { code: "tenant", label: "Tenant" },
  { code: "providers", label: "Providers" },
  { code: "inventory", label: "Inventaris" },
  { code: "review", label: "Gereed" },
] as const;

const fieldClass = "mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm";

export default function SetupPage() {
  const queryClient = useQueryClient();
  const [admin, setAdmin] = useState<BootstrapAdminRequest>({
    displayName: "",
    email: "",
    password: "",
    bootstrapToken: null,
  });
  const [tenant, setTenant] = useState<TenantProfileInput>({
    externalTenantId: "northwind-cloud-lab.example",
    displayName: "Northwind Cloud Lab",
    primaryDomain: "northwind.example",
    environment: "sandbox",
    cloud: "public",
    language: "nl-BE",
    timeZone: "Europe/Brussels",
    publicUrl: "",
    defaultMode: "read-only",
    retentionDays: 90,
    syncCadenceMinutes: 30,
  });
  const status = useQuery({
    queryKey: ["setup-status"],
    queryFn: () => apiFetch<SetupStatus>("/api/v1/setup/status"),
    refetchInterval: (query) => query.state.data?.state === "inventoryRunning" ? 1000 : false,
  });

  const providers = useQuery({
    queryKey: ["providers", "setup"],
    queryFn: () => apiFetch<ProviderHealth[]>("/api/v1/providers"),
    enabled: Boolean(status.data && ["tenantConfigured", "inventoryRunning", "complete"].includes(status.data.state)),
    refetchInterval: status.data?.state === "tenantConfigured" ? 5000 : false,
  });

  const refreshSetup = async () => {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: ["setup-status"] }),
      queryClient.invalidateQueries({ queryKey: ["providers"] }),
      queryClient.invalidateQueries({ queryKey: ["session"] }),
    ]);
  };
  const bootstrap = useMutation({
    mutationFn: () => apiFetch<SessionContext>("/api/v1/setup/bootstrap-admin", {
      method: "POST",
      body: JSON.stringify(admin),
    }),
    onSuccess: async () => {
      setAdmin((current) => ({ ...current, password: "", bootstrapToken: null }));
      await refreshSetup();
    },
  });
  const configureTenant = useMutation({
    mutationFn: () => apiFetch<TenantContext>("/api/v1/setup/tenant", {
      method: "PUT",
      headers: { "Idempotency-Key": crypto.randomUUID() },
      body: JSON.stringify(tenant),
    }),
    onSuccess: refreshSetup,
  });
  const connectGraph = useMutation({
    mutationFn: () => apiFetch<AuthFlowReference>("/api/v1/providers/graph/connect", {
      method: "POST",
      body: JSON.stringify({
        authMode: "delegated",
        requestedCapabilityGroups: ["identity-read"],
        returnUrl: "/setup",
      }),
    }),
    onSuccess: (flow) => globalThis.location.assign(flow.authorizationUrl),
  });
  const complete = useMutation({
    mutationFn: () => apiFetch<OperationReference>("/api/v1/setup/complete", {
      method: "POST",
      headers: { "Idempotency-Key": crypto.randomUUID() },
    }),
    onSuccess: refreshSetup,
  });

  const currentStep = status.data?.state === "notBootstrapped"
    ? "administrator"
    : status.data?.state === "adminCreated"
      ? "tenant"
      : status.data?.state === "tenantConfigured"
        ? "providers"
        : status.data?.state === "inventoryRunning"
          ? "inventory"
          : "review";
  const mutationError = [bootstrap.error, configureTenant.error, connectGraph.error, complete.error]
    .find((error): error is ApiError => error instanceof ApiError);

  function submitAdmin(event: FormEvent) {
    event.preventDefault();
    bootstrap.mutate();
  }

  function submitTenant(event: FormEvent) {
    event.preventDefault();
    configureTenant.mutate();
  }

  return (
    <div className="space-y-6">
      <PageHeader eyebrow="First-run" title="Configureer een veilige, hervatbare installatie" description="De browser bewaart geen tokens of setupgeheimen. Iedere stap wordt server-side vastgelegd en de installatie start altijd in read-onlymodus." />

      <WorkflowProgress
        label="Voortgang eerste configuratie"
        className="xl:grid-cols-5"
        steps={steps.map((step) => ({
          id: step.code,
          label: step.label,
          status: status.data?.completedSteps.includes(step.code)
            ? "succeeded"
            : currentStep === step.code
              ? status.data?.state === "inventoryRunning" && step.code === "inventory" ? "running" : "running"
              : "pending",
        }))}
      />

      {status.isLoading ? <InlineLoading label="Configuratiestatus laden…" /> : null}
      {status.error instanceof ApiError ? <ProblemPanel problem={status.error.problem} /> : null}
      {mutationError ? <ProblemPanel problem={mutationError.problem} /> : null}
      {status.data?.warnings.map((warning) => (
        <div key={warning} role="status" className="rounded-card border bg-warning-soft p-4 text-sm text-warning">{warning}</div>
      ))}

      {status.data?.state === "notBootstrapped" ? (
        <Card>
          <CardHeader
            icon={<KeyRound aria-hidden="true" />}
            title="Eenmalige bootstrapadministrator"
            description="Dit lokale account is uitsluitend voor eerste configuratie en recovery. Gebruik daarna Entra OIDC voor dagelijks beheer."
          />
          <CardContent>
            <form className="max-w-xl space-y-4" onSubmit={submitAdmin}>
              <div>
                <label className="text-sm font-medium" htmlFor="setup-display-name">Weergavenaam</label>
                <input id="setup-display-name" className={fieldClass} required minLength={2} maxLength={200} autoComplete="name" value={admin.displayName} onChange={(event) => setAdmin({ ...admin, displayName: event.target.value })} />
              </div>
              <div>
                <label className="text-sm font-medium" htmlFor="setup-email">E-mailadres</label>
                <input id="setup-email" className={fieldClass} required type="email" autoComplete="username" value={admin.email} onChange={(event) => setAdmin({ ...admin, email: event.target.value })} />
              </div>
              <div>
                <label className="text-sm font-medium" htmlFor="setup-password">Sterk recoverywachtwoord</label>
                <input id="setup-password" className={fieldClass} required type="password" minLength={16} maxLength={256} autoComplete="new-password" aria-describedby="setup-password-help" value={admin.password} onChange={(event) => setAdmin({ ...admin, password: event.target.value })} />
                <p id="setup-password-help" className="mt-1 text-xs leading-5 text-muted">Minimaal 16 tekens met hoofdletter, kleine letter, cijfer en symbool.</p>
              </div>
              {status.data.bootstrapTokenRequired ? (
                <div>
                  <label className="text-sm font-medium" htmlFor="setup-token">Eenmalig deploymenttoken</label>
                  <input id="setup-token" className={fieldClass} required type="password" minLength={32} autoComplete="off" value={admin.bootstrapToken ?? ""} onChange={(event) => setAdmin({ ...admin, bootstrapToken: event.target.value })} />
                  <p className="mt-1 text-xs leading-5 text-muted">Lees dit token uit het beschermde bootstrapbestand. Het wordt niet opgeslagen.</p>
                </div>
              ) : null}
              <Button type="submit" loading={bootstrap.isPending}>Administrator aanmaken <ArrowRight size={16} aria-hidden="true" /></Button>
              {bootstrap.isPending ? <p className="text-sm text-muted" role="status">Sterk recoverywachtwoord veilig afleiden en administrator opslaan… Dit kan op beperkte hardware enkele seconden duren.</p> : null}
            </form>
          </CardContent>
        </Card>
      ) : null}

      {status.data?.state === "adminCreated" ? (
        <Card>
          <CardHeader
            icon={<ServerCog aria-hidden="true" />}
            title="Tenant, omgeving en veilige defaults"
            description="De setupstate blijft behouden wanneer API, web of database opnieuw start."
          />
          <CardContent>
            <form className="grid max-w-3xl gap-4 sm:grid-cols-2" onSubmit={submitTenant}>
              <div>
                <label className="text-sm font-medium" htmlFor="tenant-name">Tenantnaam</label>
                <input id="tenant-name" className={fieldClass} required value={tenant.displayName} onChange={(event) => setTenant({ ...tenant, displayName: event.target.value })} />
              </div>
              <div>
                <label className="text-sm font-medium" htmlFor="tenant-id">Externe tenant-ID of mock-ID</label>
                <input id="tenant-id" className={fieldClass} required value={tenant.externalTenantId} onChange={(event) => setTenant({ ...tenant, externalTenantId: event.target.value })} />
              </div>
              <div>
                <label className="text-sm font-medium" htmlFor="tenant-domain">Primair domein</label>
                <input id="tenant-domain" className={fieldClass} required value={tenant.primaryDomain} onChange={(event) => setTenant({ ...tenant, primaryDomain: event.target.value })} />
              </div>
              <div>
                <label className="text-sm font-medium" htmlFor="tenant-environment">Omgeving</label>
                <select id="tenant-environment" className={fieldClass} value={tenant.environment} onChange={(event) => setTenant({ ...tenant, environment: event.target.value as TenantProfileInput["environment"] })}>
                  <option value="sandbox">Sandbox</option>
                  <option value="development">Development</option>
                  <option value="test">Test</option>
                  <option value="acceptance">Acceptance</option>
                  <option value="production">Production</option>
                </select>
              </div>
              <div>
                <label className="text-sm font-medium" htmlFor="tenant-timezone">Tijdzone</label>
                <input id="tenant-timezone" className={fieldClass} required value={tenant.timeZone ?? ""} onChange={(event) => setTenant({ ...tenant, timeZone: event.target.value })} />
              </div>
              <div>
                <label className="text-sm font-medium" htmlFor="tenant-public-url">Publieke URL</label>
                <input id="tenant-public-url" className={fieldClass} required type="url" value={tenant.publicUrl ?? ""} onChange={(event) => setTenant({ ...tenant, publicUrl: event.target.value })} />
              </div>
              <div>
                <label className="text-sm font-medium" htmlFor="tenant-retention">Retentie (dagen)</label>
                <input id="tenant-retention" className={fieldClass} required type="number" min={30} max={3650} value={tenant.retentionDays ?? 90} onChange={(event) => setTenant({ ...tenant, retentionDays: Number(event.target.value) })} />
              </div>
              <div>
                <label className="text-sm font-medium" htmlFor="tenant-sync">Syncinterval (minuten)</label>
                <input id="tenant-sync" className={fieldClass} required type="number" min={5} max={1440} value={tenant.syncCadenceMinutes ?? 30} onChange={(event) => setTenant({ ...tenant, syncCadenceMinutes: Number(event.target.value) })} />
              </div>
              <CapabilityNotice availability="Read-only" reason="De huidige administrator en break-glassbaseline worden beschermd. Change mode vereist later een afzonderlijke, geaudite reden." className="sm:col-span-2" />
              <div className="sm:col-span-2">
                <Button type="submit" loading={configureTenant.isPending}>Tenant en guardrails opslaan <ArrowRight size={16} aria-hidden="true" /></Button>
              </div>
            </form>
          </CardContent>
        </Card>
      ) : null}

      {status.data?.state === "tenantConfigured" ? (
        <div className="grid gap-4 lg:grid-cols-[1.2fr_0.8fr]">
          <Card>
            <CardHeader
              icon={<Database aria-hidden="true" />}
              title="Provider- en capabilitydiagnose"
              description="Een defecte provider blokkeert de overige providers of gecachete reads niet."
            />
            <CardContent className="space-y-3">
              {providers.isLoading ? <p className="text-sm text-muted">Providers controleren…</p> : null}
              {providers.data?.map((provider) => (
                <div key={provider.provider} className="flex flex-wrap items-start justify-between gap-3 rounded-control border p-3">
                  <div>
                    <p className="font-medium">{provider.provider}</p>
                    <p className="mt-1 text-sm text-muted">{provider.diagnostics?.[0] ?? "Geen diagnose beschikbaar."}</p>
                  </div>
                  <StatusBadge tone={provider.status === "connected" ? "success" : provider.status === "degraded" ? "attention" : "danger"}>{provider.status}</StatusBadge>
                </div>
              ))}
              {status.data.profile === "live" && providers.data?.find((provider) => provider.provider === "graph")?.status !== "connected" ? (
                <Button type="button" loading={connectGraph.isPending} onClick={() => connectGraph.mutate()}>Microsoft Graph verbinden</Button>
              ) : null}
            </CardContent>
          </Card>
          <Card>
            <CardHeader
              icon={<ShieldCheck aria-hidden="true" />}
              title="Review"
              description="Controleer de veilige basis voordat de initiële sync start."
            />
            <CardContent className="space-y-3 text-sm">
              <p>• Server-side sessie en CSRF-controle</p>
              <p>• Tenantisolatie en providerdiagnose</p>
              <p>• Protected-objectbaseline</p>
              <p>• Read-only als vaste startmodus</p>
              <p>• Hervatbare full inventory</p>
              <Button className="mt-3 w-full" type="button" loading={complete.isPending} disabled={!status.data.canComplete} onClick={() => complete.mutate()}>
                Initial sync starten
              </Button>
            </CardContent>
          </Card>
        </div>
      ) : null}

      {status.data?.state === "inventoryRunning" ? (
        <Card aria-live="polite">
          <CardHeader icon={<Database aria-hidden="true" />} title="Initiële inventaris draait" description="U mag deze pagina sluiten of de stack herstarten; de runstate blijft persistent." />
          <CardContent>
            <div className="h-2 overflow-hidden rounded-full bg-surface-raised">
              <div className="h-full w-2/3 animate-pulse rounded-full bg-brand motion-reduce:animate-none" />
            </div>
            <p className="mt-3 text-sm text-muted">Inventoryrun {status.data.initialSyncRunId ?? "wordt aangemaakt"}</p>
          </CardContent>
        </Card>
      ) : null}

      {status.data?.state === "complete" ? (
        <Card>
          <CardHeader icon={<ShieldCheck aria-hidden="true" />} title="Installatie gereed" description="First-run, providerbasis en initiële inventaris zijn persistent voltooid." />
          <CardContent className="space-y-4">
            <StatusBadge tone="success">Read-only en gereed</StatusBadge>
            <p className="max-w-2xl text-sm leading-6 text-muted">Open het Command Center. Providerwrites blijven geblokkeerd tot rol, capability, mode, guardrails, preview en bevestiging allemaal server-side slagen.</p>
            <Link className="inline-flex h-10 items-center gap-2 rounded-control bg-brand px-4 text-sm font-medium text-on-brand hover:bg-brand-strong" href="/">
              Naar Command Center <ArrowRight size={16} aria-hidden="true" />
            </Link>
          </CardContent>
        </Card>
      ) : null}
    </div>
  );
}
