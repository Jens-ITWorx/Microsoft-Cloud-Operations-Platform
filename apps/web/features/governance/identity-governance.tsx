"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  AppWindow,
  BadgeCheck,
  Fingerprint,
  KeyRound,
  RefreshCw,
  ShieldCheck,
  UserRoundSearch,
  UsersRound,
} from "lucide-react";
import { useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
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
  type IdentityGovernanceItem,
  type IdentityGovernanceSection,
  type IdentityGovernanceSnapshot,
  type IdentityGovernanceSyncBatch,
} from "@/lib/api/client";
import { useSessionAccess } from "@/lib/session/use-session-access";
import { InlineLoading } from "@/components/ui/loading-indicators";

const queryKey = ["identity-governance"];

const icons = {
  roles: ShieldCheck,
  pim: BadgeCheck,
  authentication: Fingerprint,
  guests: UsersRound,
  conditionalAccess: ShieldCheck,
  accessReviews: UserRoundSearch,
  applications: AppWindow,
  consents: BadgeCheck,
  credentials: KeyRound,
};

function tone(value: string): "success" | "attention" | "danger" | "neutral" {
  if (["available", "connected", "recent", "succeeded", "active"].includes(value)) return "success";
  if (["readOnly", "degraded", "queued", "running", "stale", "medium"].includes(value)) return "attention";
  if (["unavailable", "failed", "partiallySucceeded", "high", "critical"].includes(value)) return "danger";
  return "neutral";
}

function valueText(value: unknown): string {
  if (value === null || value === undefined || value === "") return "—";
  if (typeof value === "boolean") return value ? "ja" : "nee";
  if (typeof value === "string" || typeof value === "number") return String(value);
  if (Array.isArray(value)) return value.map(valueText).join(", ") || "geen";
  return JSON.stringify(value);
}

function visibleProperties(item: IdentityGovernanceItem): [string, unknown][] {
  const preferred = [
    "userPrincipalName",
    "state",
    "status",
    "assignmentType",
    "memberType",
    "roleDefinitionId",
    "principalId",
    "externalUserState",
    "isMfaRegistered",
    "isPasswordlessCapable",
    "methodsRegistered",
    "appId",
    "servicePrincipalType",
    "grantType",
    "appRoleAssignments",
    "consentType",
    "scopes",
    "credentialType",
    "endDateTime",
    "daysRemaining",
    "lifecycleState",
  ];
  return preferred
    .filter((key) => Object.hasOwn(item.properties, key))
    .map((key) => [key, item.properties[key]]);
}

function SectionItems({ section }: { section: IdentityGovernanceSection }) {
  if (section.items.length === 0) {
    return (
      <div className="rounded-control border border-dashed p-6 text-center">
        <p className="font-medium">Nog geen gecachete objecten</p>
        <p className="mt-2 text-sm text-muted">
          Start deze read-only collector. Een ontbrekende permission blijft zichtbaar als capabilityreden.
        </p>
      </div>
    );
  }

  return (
    <div className="grid gap-3 xl:grid-cols-2">
      {section.items.map((item) => (
        <article key={item.id} className="rounded-card border bg-surface-raised p-4">
          <div className="flex flex-wrap items-start justify-between gap-3">
            <div>
              <p className="font-medium">{item.displayName}</p>
              <p className="mt-1 font-mono text-xs text-muted">{item.objectType}</p>
            </div>
            <div className="flex gap-2">
              {item.isPrivileged ? <StatusBadge tone="attention">privileged</StatusBadge> : null}
              <StatusBadge tone={tone(item.risk ?? "neutral")}>{item.risk ?? "unknown"}</StatusBadge>
            </div>
          </div>
          <dl className="mt-4 grid gap-2 text-sm sm:grid-cols-2">
            {visibleProperties(item).map(([key, value]) => (
              <div key={key} className="min-w-0">
                <dt className="text-xs font-medium text-muted">{key}</dt>
                <dd className="mt-1 break-words">{valueText(value)}</dd>
              </div>
            ))}
          </dl>
          <p className="mt-4 text-xs text-muted">
            {item.freshness.state} · verzameld{" "}
            {item.freshness.collectedAt
              ? new Date(item.freshness.collectedAt).toLocaleString("nl-BE")
              : "onbekend"}
          </p>
        </article>
      ))}
    </div>
  );
}

export function IdentityGovernance() {
  const queryClient = useQueryClient();
  const { isDemo } = useSessionAccess();
  const [selected, setSelected] = useState("roles");
  const snapshot = useQuery({
    queryKey,
    queryFn: () => apiFetch<IdentityGovernanceSnapshot>("/api/v1/security/governance"),
    refetchInterval: (query) =>
      query.state.data?.sections.some((section) =>
        section.runs.some((run) => ["queued", "running", "cancelRequested"].includes(run.status)),
      )
        ? 500
        : 30_000,
  });
  const sync = useMutation({
    mutationFn: (sections: string[]) =>
      apiFetch<IdentityGovernanceSyncBatch>("/api/v1/security/governance/sync", {
        method: "POST",
        body: JSON.stringify({ sections }),
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey });
    },
  });
  const sections = snapshot.data?.sections ?? [];
  const active = sections.find((section) => section.code === selected) ?? sections[0];
  const allItems = sections.flatMap((section) => section.items);
  const privilegedItems = allItems.filter((item) => item.isPrivileged).length;
  const highRiskItems = allItems.filter((item) => ["high", "critical"].includes(item.risk ?? "")).length;
  const unavailableSections = sections.filter((section) => section.availability === "unavailable").length;
  const error = [snapshot.error, sync.error].find(
    (value): value is ApiError => value instanceof ApiError,
  );

  return (
    <div className="space-y-8">
      <PageHeader
        eyebrow="Security & Governance · Identity"
        title="Privilege, toegang en applicatierisico"
        description="Read-first Graph-inventory voor directoryrollen, PIM, sterke authenticatie, guests, Conditional Access, access reviews, applicaties, consent en credentiallifecycle. Alleen metadata wordt verzameld; secretwaarden en tokens hebben geen browsercontract."
        actions={<Button
          onClick={() => sync.mutate([])}
          loading={sync.isPending}
          disabled={isDemo || snapshot.data?.providerStatus === "reauthenticationRequired"}
        >
          <RefreshCw size={17} aria-hidden="true" /> Alles vernieuwen
        </Button>}
      />

      {isDemo ? <DemoReadOnlyNotice description="De gastdemo toont fictieve identity-governancebewijzen; collectors en Microsoft-acties blijven uitgeschakeld." /> : null}

      <SummaryStrip items={[
        { label: "Governanceobjecten", value: allItems.length, detail: `${sections.length} capabilitygebonden collecties`, icon: Fingerprint, tone: "brand" },
        { label: "Privileged", value: privilegedItems, detail: "Read-first rol- en PIM-context", icon: ShieldCheck, tone: privilegedItems ? "warning" : "success" },
        { label: "Hoog risico", value: highRiskItems, detail: "Risico blijft gescheiden van health", icon: BadgeCheck, tone: highRiskItems ? "danger" : "success" },
        { label: "Niet beschikbaar", value: unavailableSections, detail: "Exacte permissionreden zichtbaar", icon: KeyRound, tone: unavailableSections ? "warning" : "success" },
      ]} />

      {error ? (
        <ProblemPanel
          problem={error.problem}
          actionLabel="Opnieuw laden"
          onAction={() => void snapshot.refetch()}
        />
      ) : null}

      <Card>
        <CardHeader
          title="Provider- en capabilitydiagnose"
          description="De backend verklaart per collectie permission-, licentie-, provider- en cached-readstatus."
        />
        <CardContent>
          <div className="flex flex-wrap items-center gap-2">
            <StatusBadge tone={tone(snapshot.data?.providerStatus ?? "unknown")}>
              Graph {snapshot.data?.providerStatus ?? "laden"}
            </StatusBadge>
            {snapshot.data?.providerDiagnostics.map((diagnostic) => (
              <span key={diagnostic} className="text-sm text-muted">{diagnostic}</span>
            ))}
          </div>
        </CardContent>
      </Card>

      <ObjectTabs
        label="Governancecollecties"
        activeTab={active?.code ?? selected}
        onChange={setSelected}
        tabs={sections.map((section) => {
          const Icon = icons[section.code as keyof typeof icons] ?? ShieldCheck;
          return {
            id: section.code,
            label: section.displayName,
            badge: <><Icon size={14} className="text-brand" aria-hidden="true" /><span className="text-xs text-muted">{section.items.length} objecten</span><StatusBadge tone={tone(section.availability)}>{section.availability}</StatusBadge></>,
          };
        })}
      />

      {active ? (
        <Card>
          <div className="flex flex-wrap items-start justify-between gap-4 border-b p-5">
            <div>
              <h2 className="font-semibold">{active.displayName}</h2>
              <p className="mt-1 text-sm text-muted">{active.explanation}</p>
              <p className="mt-2 font-mono text-xs text-muted">
                {active.capabilityCode} · {active.reasonCode ?? "alle voorwaarden aanwezig"}
              </p>
            </div>
            <Button
              size="sm"
              variant="secondary"
              loading={sync.isPending}
              disabled={isDemo}
              onClick={() => sync.mutate([active.code])}
            >
              <RefreshCw size={16} aria-hidden="true" /> Collectie vernieuwen
            </Button>
          </div>
          <CardContent className="space-y-5">
            <div className="flex flex-wrap gap-2">
              {active.requiredConditions.map((condition) => (
                <StatusBadge key={condition} tone="neutral">{condition}</StatusBadge>
              ))}
            </div>
            <SectionItems section={active} />
            {active.runs.length > 0 ? (
              <div>
                <h3 className="font-medium">Persistente runs</h3>
                <div className="mt-3 flex flex-wrap gap-2">
                  {active.runs.slice(0, 6).map((run) => (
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
        <InlineLoading label="Governance-inventory laden…" />
      ) : null}
    </div>
  );
}
