"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  BookOpenCheck,
  BrainCircuit,
  FileSearch,
  ListChecks,
  RefreshCw,
  ScanSearch,
  ShieldCheck,
} from "lucide-react";
import Link from "next/link";
import { FormEvent, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import {
  ApiError,
  apiFetch,
  type IntelligenceOverview,
  type IntelligenceRun,
  type IntelligenceSearchPlan,
} from "@/lib/api/client";
import { useSessionAccess } from "@/lib/session/use-session-access";

const queryKey = ["intelligence"] as const;

function tone(value: string): "success" | "attention" | "danger" | "neutral" {
  if (["available", "succeeded", "fresh", "low"].includes(value)) return "success";
  if (["readOnly", "medium", "stale", "degraded"].includes(value)) return "attention";
  if (["unavailable", "failed", "high", "externalProviderDisabled"].includes(value)) return "danger";
  return "neutral";
}

function date(value: string | null | undefined): string {
  return value
    ? new Intl.DateTimeFormat("nl-BE", {
        dateStyle: "medium",
        timeStyle: "short",
      }).format(new Date(value))
    : "—";
}

function shortHash(value: string): string {
  return `${value.slice(0, 12)}…`;
}

export function IntelligenceWorkbench() {
  const queryClient = useQueryClient();
  const { isDemo } = useSessionAccess();
  const [naturalQuery, setNaturalQuery] = useState(
    "Toon open kritieke findings",
  );
  const [searchPlan, setSearchPlan] = useState<IntelligenceSearchPlan | null>(
    null,
  );
  const [reviewAccepted, setReviewAccepted] = useState(false);
  const [selectedRun, setSelectedRun] = useState<IntelligenceRun | null>(null);
  const [summarySource, setSummarySource] = useState("findings");
  const [summaryWindow, setSummaryWindow] = useState(30);
  const [diagnosticScenario, setDiagnosticScenario] = useState("graph-token");
  const [diagnosticTarget, setDiagnosticTarget] = useState("");
  const [reportTemplate, setReportTemplate] = useState(
    "tenant-operations-brief",
  );
  const [reportAudience, setReportAudience] = useState("operations");
  const [reportWindow, setReportWindow] = useState(30);

  const overview = useQuery({
    queryKey,
    queryFn: () => apiFetch<IntelligenceOverview>("/api/v1/intelligence"),
    refetchInterval: 30_000,
  });
  const refresh = async () => queryClient.invalidateQueries({ queryKey });
  const complete = async (run: IntelligenceRun) => {
    setSelectedRun(run);
    await refresh();
  };
  const planSearch = useMutation({
    mutationFn: (query: string) =>
      apiFetch<IntelligenceSearchPlan>("/api/v1/intelligence/search/plan", {
        method: "POST",
        body: JSON.stringify({ query }),
      }),
    onSuccess: (plan) => {
      setSearchPlan(plan);
      setReviewAccepted(false);
      setSelectedRun(null);
    },
  });
  const executeSearch = useMutation({
    mutationFn: (plan: IntelligenceSearchPlan) =>
      apiFetch<IntelligenceRun>("/api/v1/intelligence/search/runs", {
        method: "POST",
        body: JSON.stringify({
          query: naturalQuery,
          planFingerprint: plan.fingerprint,
          reviewAccepted,
        }),
      }),
    onSuccess: complete,
  });
  const createSummary = useMutation({
    mutationFn: () =>
      apiFetch<IntelligenceRun>("/api/v1/intelligence/summaries", {
        method: "POST",
        body: JSON.stringify({
          sourceType: summarySource,
          windowDays: summaryWindow,
        }),
      }),
    onSuccess: complete,
  });
  const runDiagnostic = useMutation({
    mutationFn: () =>
      apiFetch<IntelligenceRun>("/api/v1/intelligence/diagnostics", {
        method: "POST",
        body: JSON.stringify({
          scenarioCode: diagnosticScenario,
          targetObjectId: diagnosticTarget || null,
        }),
      }),
    onSuccess: complete,
  });
  const createReport = useMutation({
    mutationFn: () =>
      apiFetch<IntelligenceRun>("/api/v1/intelligence/reports", {
        method: "POST",
        body: JSON.stringify({
          templateCode: reportTemplate,
          audience: reportAudience,
          windowDays: reportWindow,
        }),
      }),
    onSuccess: complete,
  });

  const errors = [
    overview.error,
    planSearch.error,
    executeSearch.error,
    createSummary.error,
    runDiagnostic.error,
    createReport.error,
  ].filter(Boolean) as ApiError[];
  const data = overview.data;
  const displayRun = selectedRun ?? data?.recentRuns[0] ?? null;

  function submitSearch(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isDemo) return;
    setSearchPlan(null);
    setReviewAccepted(false);
    planSearch.mutate(naturalQuery);
  }

  return (
    <main className="mx-auto flex w-full max-w-[1500px] flex-col gap-6 px-4 py-6 sm:px-6">
      <PageHeader
        eyebrow="Intelligence · lokaal en grounded"
        title="Zoek, diagnosticeer en rapporteer met zichtbare evidence"
        description="Natuurlijke taal wordt alleen vertaald naar een beoordeeld read-only plan. Elke uitkomst toont bronnen, freshness, onzekerheid en evidence gaps. Er wordt geen externe AI-provider aangeroepen en geen voorstel wordt automatisch uitgevoerd."
        actions={<Button
          aria-label="Intelligence-overzicht vernieuwen"
          loading={overview.isFetching}
          onClick={() => refresh()}
          type="button"
          variant="secondary"
        >
          <RefreshCw size={16} aria-hidden="true" />
          Vernieuwen
        </Button>}
      />

      {isDemo ? <DemoReadOnlyNotice description="De voorbeeldruns en hun evidence blijven beschikbaar; nieuwe zoekplannen, analyses en rapporten worden niet opgeslagen." /> : null}

      {errors[0] ? <ProblemPanel problem={errors[0].problem} /> : null}

      <SummaryStrip items={[
        { label: "Engine", value: data?.engineStatus ?? "laden", detail: data?.engineMode ?? "lokale verwerking", icon: BrainCircuit, tone: data?.engineStatus === "available" ? "success" : "warning" },
        { label: "Capabilities", value: data?.capabilities.filter((item) => item.availability === "available").length ?? 0, detail: `${data?.capabilities.length ?? 0} geëvalueerd`, icon: ShieldCheck, tone: "brand" },
        { label: "Recente runs", value: data?.recentRuns.length ?? 0, detail: "Tenantgebonden en immutable", icon: ListChecks, tone: "neutral" },
        { label: "Externe modellen", value: "uit", detail: "Geen prompt- of tenantdata-export", icon: BookOpenCheck, tone: "success" },
      ]} />

      <Card aria-label="Engine- en capabilitystatus">
        <CardHeader
          title="Privacy- en capabilitygrens"
          description={data?.privacyExplanation ?? "Engine- en capabilitystatus laden…"}
          icon={<ShieldCheck size={20} aria-hidden="true" />}
        />
        <CardContent className="grid gap-4 lg:grid-cols-[1fr_2fr]">
          <div className="rounded-control border bg-surface-raised p-4">
            <p className="text-xs font-medium uppercase tracking-wide text-muted">Engine</p>
            <div className="mt-2 flex flex-wrap gap-2">
              <StatusBadge tone={tone(data?.engineStatus ?? "unknown")}>
                {data?.engineStatus ?? "laden"}
              </StatusBadge>
              <StatusBadge tone="neutral">{data?.engineMode ?? "—"}</StatusBadge>
              <StatusBadge tone="success">extern model: uit</StatusBadge>
            </div>
          </div>
          <ul className="grid gap-3 sm:grid-cols-2">
            {data?.capabilities.map((capability) => (
              <li className="rounded-control border p-3" key={capability.code}>
                <div className="flex items-center justify-between gap-3">
                  <code className="text-xs">{capability.code}</code>
                  <StatusBadge tone={tone(capability.availability)}>
                    {capability.availability}
                  </StatusBadge>
                </div>
                <p className="mt-2 text-xs leading-5 text-muted">{capability.explanation}</p>
              </li>
            ))}
          </ul>
        </CardContent>
      </Card>

      <div className="grid gap-6 xl:grid-cols-2">
        <Card>
          <CardHeader
            title="Natuurlijke-taalzoekopdracht"
            description="Stap 1 maakt een allowlisted plan. Stap 2 vereist expliciete review van intent, filters en fingerprint."
            icon={<ScanSearch size={20} aria-hidden="true" />}
          />
          <CardContent>
            <form className="space-y-4" onSubmit={submitSearch}>
              <label className="block text-sm font-medium" htmlFor="intelligence-query">
                Zoekvraag
              </label>
              <textarea
                className="min-h-24 w-full rounded-control border bg-surface px-3 py-2 text-sm"
                id="intelligence-query"
                maxLength={240}
                minLength={3}
                onChange={(event) => {
                  setNaturalQuery(event.target.value);
                  setSearchPlan(null);
                  setReviewAccepted(false);
                }}
                required
                value={naturalQuery}
              />
              <Button disabled={isDemo} loading={planSearch.isPending} type="submit">
                <ListChecks size={16} aria-hidden="true" />
                Zoekplan maken
              </Button>
            </form>
            {searchPlan ? (
              <div className="mt-5 rounded-card border border-brand bg-brand-soft p-4" data-testid="intelligence-search-plan">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <h3 className="font-semibold">Te beoordelen zoekplan</h3>
                  <StatusBadge tone="attention">{searchPlan.intentCode}</StatusBadge>
                </div>
                <dl className="mt-3 grid gap-2 text-sm sm:grid-cols-2">
                  <div><dt className="text-muted">Zoektekst</dt><dd>{searchPlan.searchText || "geen"}</dd></div>
                  <div><dt className="text-muted">Maximum</dt><dd>{searchPlan.maxResults}</dd></div>
                  <div><dt className="text-muted">Objecttypen</dt><dd>{searchPlan.objectTypes.join(", ") || "alle"}</dd></div>
                  <div><dt className="text-muted">Status / ernst</dt><dd>{[...searchPlan.statuses, ...searchPlan.severities].join(", ") || "geen filter"}</dd></div>
                </dl>
                <p className="mt-3 font-mono text-xs text-muted">
                  fingerprint {shortHash(searchPlan.fingerprint)}
                </p>
                <label className="mt-4 flex items-start gap-2 text-sm">
                  <input
                    checked={reviewAccepted}
                    className="mt-1"
                    onChange={(event) => setReviewAccepted(event.target.checked)}
                    type="checkbox"
                  />
                  Ik heb intent, filters en resultaatslimiet beoordeeld. Dit is uitsluitend een read-only zoekactie.
                </label>
                <Button
                  className="mt-4"
                  disabled={isDemo || !reviewAccepted}
                  loading={executeSearch.isPending}
                  onClick={() => executeSearch.mutate(searchPlan)}
                  type="button"
                >
                  Plan uitvoeren
                </Button>
              </div>
            ) : null}
          </CardContent>
        </Card>

        <Card>
          <CardHeader
            title="Grounded samenvatting"
            description="Vat alleen allowlisted persistente bronmetadata binnen het gekozen venster samen."
            icon={<BookOpenCheck size={20} aria-hidden="true" />}
          />
          <CardContent className="space-y-4">
            <div className="grid gap-4 sm:grid-cols-2">
              <label className="text-sm font-medium" htmlFor="summary-source">
                Bron
                <select
                  className="mt-1 block w-full rounded-control border bg-surface px-3 py-2"
                  id="summary-source"
                  onChange={(event) => setSummarySource(event.target.value)}
                  value={summarySource}
                >
                  <option value="findings">Findings</option>
                  <option value="changes">Append-only changes</option>
                  <option value="operations">Operations</option>
                </select>
              </label>
              <label className="text-sm font-medium" htmlFor="summary-window">
                Venster in dagen
                <input
                  className="mt-1 block w-full rounded-control border bg-surface px-3 py-2"
                  id="summary-window"
                  max={90}
                  min={1}
                  onChange={(event) => setSummaryWindow(Number(event.target.value))}
                  type="number"
                  value={summaryWindow}
                />
              </label>
            </div>
            <Button disabled={isDemo} loading={createSummary.isPending} onClick={() => createSummary.mutate()} type="button">
              Samenvatting maken
            </Button>
          </CardContent>
        </Card>

        <Card>
          <CardHeader
            title="Guided diagnostics"
            description="Versioned controles met providerstatus, capabilities, objectfreshness en expliciete evidence gaps."
            icon={<FileSearch size={20} aria-hidden="true" />}
          />
          <CardContent className="space-y-4">
            <label className="block text-sm font-medium" htmlFor="diagnostic-scenario">
              Scenario
              <select
                className="mt-1 block w-full rounded-control border bg-surface px-3 py-2"
                id="diagnostic-scenario"
                onChange={(event) => setDiagnosticScenario(event.target.value)}
                value={diagnosticScenario}
              >
                {data?.diagnostics.map((diagnostic) => (
                  <option key={diagnostic.code} value={diagnostic.code}>
                    {diagnostic.displayName}
                  </option>
                ))}
              </select>
            </label>
            <label className="block text-sm font-medium" htmlFor="diagnostic-target">
              Tenantobject-ID {diagnosticScenario === "graph-token" ? "(niet vereist)" : "(vereist)"}
              <input
                className="mt-1 block w-full rounded-control border bg-surface px-3 py-2 font-mono text-sm"
                id="diagnostic-target"
                onChange={(event) => setDiagnosticTarget(event.target.value)}
                placeholder="00000000-0000-0000-0000-000000000000"
                value={diagnosticTarget}
              />
            </label>
            <Button
              disabled={isDemo || (diagnosticScenario !== "graph-token" && !diagnosticTarget)}
              loading={runDiagnostic.isPending}
              onClick={() => runDiagnostic.mutate()}
              type="button"
            >
              Diagnostiek uitvoeren
            </Button>
          </CardContent>
        </Card>

        <Card>
          <CardHeader
            title="Rapport genereren"
            description="Persistente, geclassificeerde uitvoer uit een versioned template; geen vrij exportformaat."
            icon={<BrainCircuit size={20} aria-hidden="true" />}
          />
          <CardContent className="space-y-4">
            <div className="grid gap-4 sm:grid-cols-2">
              <label className="text-sm font-medium" htmlFor="report-template">
                Template
                <select
                  className="mt-1 block w-full rounded-control border bg-surface px-3 py-2"
                  id="report-template"
                  onChange={(event) => {
                    const template = event.target.value;
                    setReportTemplate(template);
                    const firstAudience = data?.reportTemplates.find(
                      (item) => item.code === template,
                    )?.audiences[0];
                    if (firstAudience) setReportAudience(firstAudience);
                  }}
                  value={reportTemplate}
                >
                  {data?.reportTemplates.map((template) => (
                    <option key={template.code} value={template.code}>
                      {template.displayName}
                    </option>
                  ))}
                </select>
              </label>
              <label className="text-sm font-medium" htmlFor="report-audience">
                Doelgroep
                <select
                  className="mt-1 block w-full rounded-control border bg-surface px-3 py-2"
                  id="report-audience"
                  onChange={(event) => setReportAudience(event.target.value)}
                  value={reportAudience}
                >
                  {data?.reportTemplates.find((item) => item.code === reportTemplate)?.audiences.map((audience) => (
                    <option key={audience} value={audience}>{audience}</option>
                  ))}
                </select>
              </label>
            </div>
            <label className="block text-sm font-medium" htmlFor="report-window">
              Venster in dagen
              <input
                className="mt-1 block w-full rounded-control border bg-surface px-3 py-2"
                id="report-window"
                max={90}
                min={1}
                onChange={(event) => setReportWindow(Number(event.target.value))}
                type="number"
                value={reportWindow}
              />
            </label>
            <Button disabled={isDemo} loading={createReport.isPending} onClick={() => createReport.mutate()} type="button">
              Rapport genereren
            </Button>
          </CardContent>
        </Card>
      </div>

      <Card aria-live="polite" data-testid="intelligence-result">
        <CardHeader
          title="Grounded uitvoer"
          description={
            displayRun
              ? `${displayRun.kind} · ${date(displayRun.completedAt)} · ${displayRun.sourceCount} bron(nen)`
              : "Voer een zoekplan, samenvatting, diagnostiek of rapport uit."
          }
          icon={<ShieldCheck size={20} aria-hidden="true" />}
        />
        <CardContent>
          {displayRun ? (
            <div className="space-y-6">
              <div className="flex flex-wrap gap-2">
                <StatusBadge tone={tone(displayRun.status)}>{displayRun.status}</StatusBadge>
                <StatusBadge tone={tone(displayRun.uncertainty)}>
                  onzekerheid {displayRun.uncertainty}
                </StatusBadge>
                <StatusBadge tone="neutral">{displayRun.classification}</StatusBadge>
                <StatusBadge tone="neutral">{displayRun.engineMode}</StatusBadge>
              </div>
              {displayRun.evidenceGaps.length ? (
                <div className="rounded-control border border-warning bg-warning-soft p-4">
                  <h3 className="font-semibold">Evidence gaps</h3>
                  <ul className="mt-2 list-disc space-y-1 pl-5 text-sm">
                    {displayRun.evidenceGaps.map((gap) => <li key={gap}>{gap}</li>)}
                  </ul>
                </div>
              ) : (
                <p className="rounded-control border bg-success-soft p-3 text-sm">
                  Geen expliciete evidence gaps voor deze uitkomst.
                </p>
              )}
              <div className="grid gap-4 lg:grid-cols-2">
                {displayRun.sections.map((section) => (
                  <section className="rounded-card border p-4" key={section.code}>
                    <h3 className="font-semibold">{section.title}</h3>
                    <p className="mt-1 text-sm leading-6 text-muted">{section.summary}</p>
                    <dl className="mt-3 space-y-3">
                      {section.facts.map((fact) => (
                        <div className="border-t pt-2" key={`${fact.label}-${fact.reference ?? fact.value}`}>
                          <dt className="flex flex-wrap items-center justify-between gap-2 text-sm font-medium">
                            {fact.label}
                            {fact.severity ? <StatusBadge tone={tone(fact.severity)}>{fact.severity}</StatusBadge> : null}
                          </dt>
                          <dd className="mt-1 text-sm text-muted">{fact.value}</dd>
                          {fact.route ? (
                            <dd>
                              <Link className="mt-1 inline-block text-sm font-medium text-brand hover:underline" href={fact.route}>
                                Open bron
                              </Link>
                            </dd>
                          ) : null}
                        </div>
                      ))}
                    </dl>
                  </section>
                ))}
              </div>
              <div>
                <h3 className="font-semibold">Voorstellen — nooit automatisch uitgevoerd</h3>
                <ul className="mt-3 grid gap-3 md:grid-cols-2">
                  {displayRun.proposals.map((proposal) => (
                    <li className="rounded-control border p-3" key={proposal.code}>
                      <p className="font-medium">{proposal.title}</p>
                      <p className="mt-1 text-sm leading-5 text-muted">{proposal.rationale}</p>
                      <Link className="mt-2 inline-block text-sm font-medium text-brand hover:underline" href={proposal.route}>
                        Open bestaande route
                      </Link>
                    </li>
                  ))}
                </ul>
              </div>
              <details>
                <summary className="cursor-pointer text-sm font-medium">Grounding en integriteit</summary>
                <div className="mt-3 overflow-x-auto">
                  <table className="w-full text-left text-sm">
                    <thead><tr className="border-b text-muted"><th className="py-2 pr-4">Bron</th><th className="py-2 pr-4">Freshness</th><th className="py-2">Observed</th></tr></thead>
                    <tbody>
                      {displayRun.sources.map((source) => (
                        <tr className="border-b" key={source.code}>
                          <td className="py-2 pr-4"><span className="font-medium">{source.displayName}</span><br /><code className="text-xs text-muted">{source.reference}</code></td>
                          <td className="py-2 pr-4"><StatusBadge tone={tone(source.freshness)}>{source.freshness}</StatusBadge></td>
                          <td className="py-2">{date(source.observedAt)}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
                <p className="mt-3 font-mono text-xs text-muted">
                  content {shortHash(displayRun.contentHash)} · input {shortHash(displayRun.inputHash)} · correlatie {displayRun.correlationId}
                </p>
              </details>
            </div>
          ) : (
            <p className="text-sm text-muted">Nog geen uitvoer beschikbaar.</p>
          )}
        </CardContent>
      </Card>

      <Card>
        <CardHeader
          title="Persistente recente runs"
          description="Terminale runs zijn tenantgebonden en onveranderlijk; prompts worden niet opgeslagen."
          icon={<ListChecks size={20} aria-hidden="true" />}
        />
        <CardContent className="overflow-x-auto">
          <table className="w-full text-left text-sm">
            <thead><tr className="border-b text-muted"><th className="py-2 pr-4">Type</th><th className="py-2 pr-4">Status</th><th className="py-2 pr-4">Bronnen</th><th className="py-2 pr-4">Onzekerheid</th><th className="py-2">Voltooid</th></tr></thead>
            <tbody>
              {data?.recentRuns.map((run) => (
                <tr className="border-b" key={run.id}>
                  <td className="py-3 pr-4"><button className="font-medium text-brand hover:underline" onClick={() => setSelectedRun(run)} type="button">{run.kind}</button></td>
                  <td className="py-3 pr-4"><StatusBadge tone={tone(run.status)}>{run.status}</StatusBadge></td>
                  <td className="py-3 pr-4">{run.sourceCount}</td>
                  <td className="py-3 pr-4">{run.uncertainty}</td>
                  <td className="py-3">{date(run.completedAt)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </CardContent>
      </Card>
    </main>
  );
}
