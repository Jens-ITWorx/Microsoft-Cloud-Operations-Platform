"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  BadgeCheck,
  Building2,
  FileKey2,
  Globe2,
  HardDrive,
  Mail,
  MessagesSquare,
  Network,
  RefreshCw,
  Settings2,
  UsersRound,
} from "lucide-react";
import { useState } from "react";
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
  type CollaborationSection,
  type CollaborationSnapshot,
  type SessionContext,
  type CollaborationSyncBatch,
  type IdentityGovernanceItem,
} from "@/lib/api/client";
import { summarizeProviders } from "@/lib/provider-health";
import { InlineLoading } from "@/components/ui/loading-indicators";

const queryKey = ["collaboration"];
const terminalStates = new Set(["succeeded", "failed", "partiallySucceeded", "cancelled"]);
const icons = {
  teams: UsersRound,
  channels: MessagesSquare,
  policies: Settings2,
  sharepoint: Building2,
  onedrive: HardDrive,
  mailflow: Mail,
  acceptedDomains: Globe2,
  emailAuthentication: BadgeCheck,
  dnsHealth: Network,
  certificateHealth: FileKey2,
};

function tone(value: string): "success" | "attention" | "danger" | "neutral" {
  if (["available", "connected", "recent", "succeeded", "active", "healthy", "low"].includes(value)) return "success";
  if (["readOnly", "degraded", "queued", "running", "stale", "medium", "unknown"].includes(value)) return "attention";
  if (["unavailable", "failed", "partiallySucceeded", "high", "critical", "attention"].includes(value)) return "danger";
  return "neutral";
}

function valueText(value: unknown): string {
  if (value === null || value === undefined || value === "") return "onbekend";
  if (typeof value === "boolean") return value ? "ja" : "nee";
  if (typeof value === "string" || typeof value === "number") return String(value);
  if (Array.isArray(value)) return value.map(valueText).join(", ") || "geen";
  return JSON.stringify(value);
}

function visibleProperties(item: IdentityGovernanceItem): [string, unknown][] {
  const hidden = /(secret|token|privatekey|password|credential|content)$/i;
  const preferred = [
    "teamId",
    "groupId",
    "channelId",
    "membershipType",
    "membershipSource",
    "tenantPolicyCoverage",
    "sharePointSiteId",
    "sharePointSiteUrl",
    "siteUrl",
    "ownerPrincipalName",
    "lastActivityDate",
    "storageUsedBytes",
    "storageAllocatedBytes",
    "domainName",
    "domainType",
    "enabled",
    "state",
    "mode",
    "priority",
    "connectorType",
    "requireTls",
    "dkim",
    "spf",
    "dmarc",
    "coverage",
    "observationCoverage",
    "endpoint",
    "daysRemaining",
  ];
  const selected = preferred.filter((key) => Object.hasOwn(item.properties, key));
  const remaining = Object.keys(item.properties)
    .filter((key) => !selected.includes(key) && !hidden.test(key))
    .slice(0, Math.max(0, 8 - selected.length));
  return [...selected, ...remaining]
    .slice(0, 10)
    .map((key) => [key, item.properties[key]]);
}

function SectionItems({ section }: { section: CollaborationSection }) {
  if (section.items.length === 0) {
    return (
      <div className="rounded-control border border-dashed p-6 text-center">
        <p className="font-medium">Nog geen gecachete metadata</p>
        <p className="mt-2 text-sm text-muted">
          Start deze collector. Ontbrekende permissions, providerverbindingen en coverage blijven als exacte backendreden zichtbaar.
        </p>
      </div>
    );
  }

  return (
    <div className="grid gap-3 xl:grid-cols-2">
      {section.items.map((item) => (
        <article key={item.id} className="rounded-card border bg-surface-raised p-4">
          <div className="flex flex-wrap items-start justify-between gap-3">
            <div className="min-w-0">
              <p className="break-words font-medium">{item.displayName}</p>
              <p className="mt-1 font-mono text-xs text-muted">{item.objectType}</p>
            </div>
            <div className="flex gap-2">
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

export function CollaborationOverview() {
  const queryClient = useQueryClient();
  const [selected, setSelected] = useState("teams");
  const snapshot = useQuery({
    queryKey,
    queryFn: () => apiFetch<CollaborationSnapshot>("/api/v1/collaboration"),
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
      apiFetch<CollaborationSyncBatch>("/api/v1/collaboration/sync", {
        method: "POST",
        body: JSON.stringify({ sections }),
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey });
    },
  });
  const sections = snapshot.data?.sections ?? [];
  const active = sections.find((section) => section.code === selected) ?? sections[0];
  const totalItems = sections.reduce((total, section) => total + section.totalItems, 0);
  const providerSummary = summarizeProviders(snapshot.data?.providers);
  const healthyProviders = providerSummary.connected.length;
  const blockedCollections = sections.filter((section) => section.availability === "unavailable").length;
  const staleCollections = sections.filter((section) => !["live", "recent"].includes(section.freshness.state)).length;
  const error = [snapshot.error, sync.error].find(
    (value): value is ApiError => value instanceof ApiError,
  );

  return (
    <div className="space-y-8">
      <PageHeader
        eyebrow="Collaboration & Messaging"
        title="Samenwerking, berichten en domeingezondheid"
        description="Alleen-lezen metadata over Teams, kanalen, SharePoint, OneDrive, Exchange-mailroutering en domeinbeveiliging. Chat-, bericht- en bestandsinhoud, ondertekeningssleutels en providertokens worden nooit naar de browser gestuurd."
        actions={<Button onClick={() => sync.mutate([])} loading={sync.isPending} disabled={isDemo}>
          <RefreshCw size={17} aria-hidden="true" /> Beschikbare providers vernieuwen
        </Button>}
      />

      <SummaryStrip items={[
        { label: "Objectmetadata", value: totalItems, detail: `${sections.length} alleen-lezen collecties`, icon: MessagesSquare, tone: "brand" },
        { label: "Providergezondheid", value: `${healthyProviders}/${providerSummary.active.length}`, detail: `${providerSummary.inactive.length} niet geconfigureerd`, icon: Network, tone: providerSummary.issues.length === 0 ? "success" : "warning" },
        { label: "Geblokkeerd", value: blockedCollections, detail: "Permission- of providergebonden", icon: FileKey2, tone: blockedCollections ? "danger" : "success" },
        { label: "Niet recent", value: staleCollections, detail: "Freshness blijft zichtbaar", icon: RefreshCw, tone: staleCollections ? "warning" : "success" },
      ]} />

      {error ? (
        <ProblemPanel
          problem={error.problem}
          actionLabel="Opnieuw laden"
          onAction={() => void snapshot.refetch()}
        />
      ) : null}

      {sync.data?.blockedScopes.length ? (
        <Card>
          <CardHeader
            title="Gedeeltelijk gestart"
            description="Andere providers zijn onafhankelijk gequeued; deze scopes blijven zichtbaar geblokkeerd."
          />
          <CardContent className="space-y-2">
            {sync.data.blockedScopes.map((blocked) => (
              <p key={`${blocked.providerCode}:${blocked.scope}`} className="text-sm">
                <span className="font-medium">{blocked.providerCode} · {blocked.scope}</span>
                <span className="text-muted"> — {blocked.reasonCode}: {blocked.explanation}</span>
              </p>
            ))}
          </CardContent>
        </Card>
      ) : null}

      <section aria-label="Collaborationproviders" className="grid gap-4 md:grid-cols-2">
        {snapshot.data?.providers.map((provider) => (
          <div key={provider.code} className="rounded-card">
            <Card>
              <CardHeader
                title={provider.displayName}
                description={provider.diagnostics[0] ?? "Nog geen providerdiagnostiek."}
              />
              <CardContent>
                <StatusBadge tone={tone(provider.status)}>{provider.status}</StatusBadge>
              </CardContent>
            </Card>
          </div>
        ))}
      </section>

      <ObjectTabs
        label="Collaborationcollecties"
        activeTab={active?.code ?? selected}
        onChange={setSelected}
        tabs={sections.map((section) => {
          const Icon = icons[section.code as keyof typeof icons] ?? Globe2;
          return {
            id: section.code,
            label: section.displayName,
            badge: <><Icon size={14} className="text-brand" aria-hidden="true" /><span className="text-xs text-muted">{section.totalItems} objecten</span><StatusBadge tone={tone(section.availability)}>{section.availability}</StatusBadge></>,
          };
        })}
      />

      {active ? (
        <Card>
          <div className="flex flex-wrap items-start justify-between gap-4 border-b p-5">
            <div className="max-w-4xl">
              <h2 className="font-semibold">{active.displayName}</h2>
              <p className="mt-1 text-sm text-muted">{active.explanation}</p>
              <p className="mt-2 text-sm text-muted">{active.coverageNote}</p>
              <p className="mt-2 font-mono text-xs text-muted">
                {active.providerCode} · {active.capabilityCode} · {active.reasonCode ?? "alle voorwaarden aanwezig"}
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
            {active.truncated ? (
              <p className="text-sm text-muted">
                De eerste 100 van {active.totalItems} objecten worden getoond; de volledige set blijft server-side gecachet.
              </p>
            ) : null}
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
        <InlineLoading label="Collaboration-inventory laden…" />
      ) : null}
    </div>
  );
}
