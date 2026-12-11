"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { CloudCog, DatabaseBackup, LockKeyhole, RefreshCw, Shield } from "lucide-react";
import { useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { ObjectTabs } from "@/components/ui/object-tabs";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import { EmptyState } from "@/components/ui/system-states";
import {
  ApiError,
  apiFetch,
  type AzureGovernanceSnapshot,
  type IdentityGovernanceItem,
  type IdentityGovernanceSyncBatch,
} from "@/lib/api/client";
import { useSessionAccess } from "@/lib/session/use-session-access";
import { InlineLoading } from "@/components/ui/loading-indicators";

const queryKey = ["azure-governance"];
const terminalStates = new Set(["succeeded", "failed", "partiallySucceeded", "cancelled"]);
function tone(value: string): "success" | "attention" | "danger" | "neutral" {
  if (["available", "connected", "recent", "succeeded", "active", "healthy", "low", "onTrack", "allocated", "protected", "restricted"].includes(value)) return "success";
  if (["readOnly", "degraded", "queued", "running", "stale", "medium", "unknown", "proposal", "candidate", "observed", "assigned"].includes(value)) return "attention";
  if (["unavailable", "failed", "partiallySucceeded", "high", "critical", "attention", "forecastExceeded", "unallocated", "unprotected", "public", "nonCompliant"].includes(value)) return "danger";
  return "neutral";
}

function valueText(value: unknown): string {
  if (value === null || value === undefined || value === "") return "onbekend";
  if (typeof value === "boolean") return value ? "ja" : "nee";
  if (typeof value === "string" || typeof value === "number") return String(value);
  if (Array.isArray(value)) return value.join(", ");
  return JSON.stringify(value);
}

function visibleProperties(item: IdentityGovernanceItem): [string, unknown][] {
  const blocked = /(secret|token|password|credential|keyvalue|connectionstring|accesskey)$/i;
  const preferred = [
    "subscriptionDisplayName",
    "principalDisplayName",
    "principalId",
    "principalType",
    "roleDefinitionName",
    "roleDefinitionId",
    "scope",
    "enforcementMode",
    "complianceState",
    "nonCompliantResources",
    "level",
    "exposure",
    "category",
    "impact",
    "shortDescription",
    "protectionState",
    "lastBackupStatus",
    "reason",
    "amount",
    "currentSpend",
    "forecastSpend",
    "cost",
    "currency",
    "allocationKey",
    "resourceGroup",
    "estimatedMonthlySavings",
    "evidenceSources",
    "authorizationState",
    "automaticExecutionAllowed",
  ];
  const selected = preferred.filter((key) => Object.hasOwn(item.properties, key) && !blocked.test(key));
  const remaining = Object.keys(item.properties)
    .filter((key) => !selected.includes(key) && !blocked.test(key))
    .slice(0, Math.max(0, 12 - selected.length));
  return [...selected, ...remaining].slice(0, 12).map((key) => [key, item.properties[key]]);
}

export function AzureGovernanceOverview() {
  const queryClient = useQueryClient();
  const { isDemo } = useSessionAccess();
  const [selected, setSelected] = useState("rbac");
  const snapshot = useQuery({
    queryKey,
    queryFn: () => apiFetch<AzureGovernanceSnapshot>("/api/v1/azure/governance"),
    refetchInterval: (query) =>
      query.state.data?.sections.some((section) =>
        section.runs.some((run) => !terminalStates.has(run.status)),
      )
        ? 500
        : 30_000,
  });
  const sync = useMutation({
    mutationFn: (sections: string[]) =>
      apiFetch<IdentityGovernanceSyncBatch>("/api/v1/azure/governance/sync", {
        method: "POST",
        body: JSON.stringify({ sections }),
      }),
    onSuccess: async () => queryClient.invalidateQueries({ queryKey }),
  });
  const sections = snapshot.data?.sections ?? [];
  const active = sections.find((section) => section.code === selected) ?? sections[0];
  const error = [snapshot.error, sync.error].find(
    (value): value is ApiError => value instanceof ApiError,
  );

  return (
    <div className="space-y-8">
      <PageHeader eyebrow="Azure Governance & FinOps" title="Governancebewijs, kostenzicht en veilige voorstellen" description="RBAC, Policy, locks, exposure, Advisor, backup, hygiene, budgets en kosten blijven tenantgescopet en read-first. Optimization proposals zijn bewijs—geen toestemming voor providerwrites." actions={<Button onClick={() => sync.mutate([])} loading={sync.isPending} disabled={isDemo}>
          <RefreshCw size={17} aria-hidden="true" /> Alle collecties vernieuwen
        </Button>} />

      {isDemo ? <DemoReadOnlyNotice description="Verken de fictieve Azure-governancegegevens; collectors starten en providerdata wijzigen is uitgeschakeld." /> : null}

      {error ? <ProblemPanel problem={error.problem} actionLabel="Opnieuw laden" onAction={() => void snapshot.refetch()} /> : null}

      {snapshot.data ? (
        <Card>
          <CardHeader title={snapshot.data.provider.displayName} description={snapshot.data.provider.diagnostics[0] ?? "Nog geen providerdiagnostiek."} />
          <CardContent className="flex flex-wrap items-center gap-2">
            <StatusBadge tone={tone(snapshot.data.provider.status)}>{snapshot.data.provider.status}</StatusBadge>
            <span className="text-sm text-muted">Azure-login verleent niet automatisch governance- of Cost Management-capabilities.</span>
          </CardContent>
        </Card>
      ) : null}

      <SummaryStrip label="Azure-governancesamenvatting" className="xl:grid-cols-5" items={[
        { label: "Collecties", value: sections.length, detail: "Onafhankelijk gesynchroniseerd", icon: CloudCog },
        { label: "Objecten", value: sections.reduce((sum, section) => sum + section.totalItems, 0), detail: "Gecachete governancebewijzen", icon: DatabaseBackup },
        { label: "Beschikbaar", value: sections.filter((section) => section.availability === "available").length, detail: "Volledige capability", icon: Shield, tone: "success" },
        { label: "Beperkt", value: sections.filter((section) => section.availability !== "available").length, detail: "Read-only of unavailable", icon: LockKeyhole, tone: "warning" },
        { label: "Actieve runs", value: sections.flatMap((section) => section.runs).filter((run) => !terminalStates.has(run.status)).length, detail: "Persistente collectors", icon: RefreshCw },
      ]} />

      <ObjectTabs
        label="Azure Governance en FinOps collecties"
        tabs={sections.map((section) => ({ id: section.code, label: section.displayName, badge: <><StatusBadge tone={tone(section.availability)}>{section.availability}</StatusBadge><span className="font-mono text-xs text-muted">{section.totalItems} objecten</span></> }))}
        activeTab={active?.code ?? selected}
        onChange={setSelected}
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
              <RefreshCw size={16} aria-hidden="true" /> Collectie vernieuwen
            </Button>
          </div>
          <CardContent className="space-y-5">
            <div className="flex flex-wrap gap-2">
              {active.requiredConditions.map((condition) => <StatusBadge key={condition} tone="neutral">{condition}</StatusBadge>)}
            </div>
            {active.items.length === 0 ? (
              <EmptyState compact title="Nog geen gecachete metadata" description="Start deze collector; provider- en capabilityfouten blijven section-local zichtbaar." />
            ) : (
              <div className="grid gap-3 xl:grid-cols-2">
                {active.items.map((item) => (
                  <article key={item.id} className="rounded-card border bg-surface-raised p-4">
                    <div className="flex flex-wrap items-start justify-between gap-3">
                      <div>
                        <p className="break-words font-medium">{item.displayName}</p>
                        <p className="mt-1 font-mono text-xs text-muted">{item.objectType}</p>
                      </div>
                      <div className="flex gap-2">
                        <StatusBadge tone={tone(item.status)}>{item.status}</StatusBadge>
                        <StatusBadge tone={tone(item.health ?? "unknown")}>{item.health ?? "unknown"}</StatusBadge>
                        <StatusBadge tone={tone(item.risk ?? "unknown")}>{item.risk ?? "unknown"}</StatusBadge>
                      </div>
                    </div>
                    <dl className="mt-4 grid gap-3 text-sm sm:grid-cols-2">
                      {visibleProperties(item).map(([key, value]) => (
                        <div key={key} className="min-w-0">
                          <dt className="text-xs font-medium text-muted">{key}</dt>
                          <dd className="mt-1 break-words">{valueText(value)}</dd>
                        </div>
                      ))}
                    </dl>
                    <p className="mt-4 text-xs text-muted">{item.freshness.state} · verzameld {item.freshness.collectedAt ? new Date(item.freshness.collectedAt).toLocaleString("nl-BE") : "onbekend"}</p>
                  </article>
                ))}
              </div>
            )}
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
      ) : snapshot.isPending ? <InlineLoading label="Azure governance-inventory laden…" /> : null}
    </div>
  );
}
