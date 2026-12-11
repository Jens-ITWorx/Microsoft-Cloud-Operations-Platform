"use client";

import { useQuery } from "@tanstack/react-query";
import { Activity, ArrowRight, LockKeyhole, RefreshCw, ShieldCheck, UserMinus, UserPlus, Workflow } from "lucide-react";
import Link from "next/link";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { ContextInspector, InspectorLayout } from "@/components/ui/context-inspector";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import {
  ApiError,
  apiFetch,
  type SessionContext,
  type WorkflowDefinitionSummary,
} from "@/lib/api/client";
import { PanelLoading } from "@/components/ui/loading-indicators";

const workflowRoutes: Record<string, string> = {
  "WF-ONB-001": "/operations/onboarding/new",
  "WF-OFF-001": "/operations/offboarding/new",
  "WF-BULK-LIC-001": "/licensing/bulk",
  "WF-HEALTH-001": "/security/findings",
};

export function WorkflowList() {
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const definitions = useQuery({
    queryKey: ["workflow-definitions"],
    queryFn: () => apiFetch<WorkflowDefinitionSummary[]>("/api/v1/workflow-definitions"),
  });
  const error = [session.error, definitions.error].find((candidate): candidate is ApiError => candidate instanceof ApiError) ?? null;
  const isDemo = session.data?.demo === true;
  const versionCounts = new Map<string, number>();
  for (const definition of definitions.data ?? []) {
    versionCounts.set(definition.code, (versionCounts.get(definition.code) ?? 0) + 1);
  }
  const currentDefinitions = definitions.data
    ? Array.from(definitions.data.reduce((latest, definition) => {
        const current = latest.get(definition.code);
        if (!current || definition.version > current.version) latest.set(definition.code, definition);
        return latest;
      }, new Map<string, WorkflowDefinitionSummary>()).values())
    : [];

  return (
    <div className="space-y-6">
      <PageHeader eyebrow="Automation & Operations · Provider/action composition" title="Persistente workflows" description="Preview de volledige impact, bevestig de bevroren targetset en volg iedere typed stap, retry, wachtstate en terminal rapport." actions={<Button variant="secondary" loading={definitions.isFetching} onClick={() => void definitions.refetch()}>
          <RefreshCw size={16} aria-hidden="true" />Vernieuwen
        </Button>} />

      {error ? <ProblemPanel problem={error.problem} actionLabel="Opnieuw proberen" onAction={() => void definitions.refetch()} /> : null}
      {isDemo ? <DemoReadOnlyNotice description="Bekijk de versioned workflowcontracten en beveiligingsstappen. Starten, previewen en hervatten zijn uitsluitend beschikbaar na aanmelding in een beheerde tenant." /> : null}
      {definitions.isLoading ? <PanelLoading label="Workflowdefinitions laden…" /> : null}
      {definitions.data ? (
        <>
        <SummaryStrip items={[
          { label: "Workflows", value: currentDefinitions.length, detail: "Actuele versies", icon: Workflow, tone: "brand" },
          { label: "Beschikbaar", value: currentDefinitions.filter((item) => item.availability === "available").length, detail: "Mogelijkheden gecontroleerd", icon: Activity, tone: "success" },
          { label: "Hoog risico", value: currentDefinitions.filter((item) => item.risk === "high").length, detail: "Altijd preview en bevestiging", icon: ShieldCheck, tone: "warning" },
          { label: "Versies", value: new Set(definitions.data.map((item) => `${item.code}:${item.version}`)).size, detail: "Hashgebonden uitvoeringscontract", icon: LockKeyhole, tone: "neutral" },
        ]} />
        <InspectorLayout inspector={<ContextInspector title="Uitvoeringscontract" description="De visuele catalogus verandert het versioned workflowcontract niet."><ol className="space-y-3 text-sm"><li><strong>1. Preview</strong><p className="text-xs text-muted">Targets, impact en providervoorwaarden worden bevroren.</p></li><li><strong>2. Bevestiging</strong><p className="text-xs text-muted">Risk bepaalt de vereiste confirmation.</p></li><li><strong>3. Persistente run</strong><p className="text-xs text-muted">Retries, wachtstates en compensatie overleven restart.</p></li><li><strong>4. Rapport</strong><p className="text-xs text-muted">Validation, change record en audit sluiten de run af.</p></li></ol></ContextInspector>}>
        <section aria-label="Beschikbare workflows" className="grid gap-5 lg:grid-cols-2">
          {currentDefinitions.map((definition) => (
            <Card key={`${definition.code}-${definition.version}`}>
              <CardHeader
                icon={definition.code === "WF-ONB-001"
                  ? <UserPlus aria-hidden="true" />
                  : definition.code === "WF-OFF-001"
                    ? <UserMinus aria-hidden="true" />
                    : <ShieldCheck aria-hidden="true" />}
                title={definition.name}
                description={`${definition.code} · actuele versie ${definition.version}${(versionCounts.get(definition.code) ?? 0) > 1 ? ` · ${(versionCounts.get(definition.code) ?? 1) - 1} oudere versie(s)` : ""}`}
              />
              <CardContent className="space-y-4">
                <div className="flex flex-wrap gap-2">
                  <StatusBadge tone={definition.availability === "available" ? "success" : "neutral"}>
                    {definition.availability}
                  </StatusBadge>
                  <StatusBadge tone={definition.risk === "high" ? "danger" : definition.risk === "medium" ? "attention" : "neutral"}>
                    risico {definition.risk}
                  </StatusBadge>
                </div>
                <p className="break-all font-mono text-xs text-muted">
                  definitie {definition.definitionHash.slice(0, 20)}…
                </p>
                {workflowRoutes[definition.code] && definition.availability === "available" && !isDemo ? (
                  <Link
                    className="inline-flex items-center gap-2 font-medium text-brand hover:underline"
                    href={workflowRoutes[definition.code]}
                  >
                    Workflow starten <ArrowRight size={16} aria-hidden="true" />
                  </Link>
                ) : <p className="text-sm text-muted">{isDemo ? "In de gastdemo is dit workflowcontract alleen ter inzage." : "Wordt in de bijbehorende milestone geactiveerd."}</p>}
              </CardContent>
            </Card>
          ))}
        </section>
        </InspectorLayout>
        </>
      ) : null}
    </div>
  );
}
