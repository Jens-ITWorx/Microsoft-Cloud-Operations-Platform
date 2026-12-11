"use client";

import { useQuery } from "@tanstack/react-query";
import { FileCheck2, Filter, Link2, ShieldAlert } from "lucide-react";
import Link from "next/link";
import { FormEvent, useState } from "react";
import { useSearchParams } from "next/navigation";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import { Timeline } from "@/components/ui/timeline";
import {
  ApiError,
  apiFetch,
  type AuditEventCollection,
  type AuditIntegrity,
  type ChangeRecordCollection,
} from "@/lib/api/client";
import { InlineLoading } from "@/components/ui/loading-indicators";

const RESULT_PAGE_SIZE = 25;

interface ResultPage {
  page: number;
  pageCount: number;
  start: number;
  end: number;
}

function getResultPage(total: number, requestedPage: number): ResultPage {
  const pageCount = Math.max(1, Math.ceil(total / RESULT_PAGE_SIZE));
  const page = Math.min(requestedPage, pageCount - 1);
  const start = page * RESULT_PAGE_SIZE;
  return { page, pageCount, start, end: Math.min(start + RESULT_PAGE_SIZE, total) };
}

function Pagination({
  label,
  page,
  pageCount,
  start,
  end,
  total,
  onPageChange,
}: ResultPage & {
  label: string;
  total: number;
  onPageChange: (page: number) => void;
}) {
  if (total <= RESULT_PAGE_SIZE) return null;

  return (
    <nav aria-label={label} className="mt-2 flex flex-wrap items-center justify-between gap-3 border-t pt-4">
      <Button
        type="button"
        size="sm"
        variant="secondary"
        aria-label={`${label}: vorige pagina`}
        disabled={page === 0}
        onClick={() => onPageChange(page - 1)}
      >
        Vorige
      </Button>
      <p className="text-center text-xs text-muted" aria-live="polite">
        Pagina {page + 1} van {pageCount} · {start + 1}–{end} van {total}
      </p>
      <Button
        type="button"
        size="sm"
        variant="secondary"
        aria-label={`${label}: volgende pagina`}
        disabled={page === pageCount - 1}
        onClick={() => onPageChange(page + 1)}
      >
        Volgende
      </Button>
    </nav>
  );
}

function formatTimestamp(value: string): string {
  return new Intl.DateTimeFormat("nl-BE", { dateStyle: "short", timeStyle: "medium" }).format(new Date(value));
}

export function AuditConsole() {
  const searchParams = useSearchParams();
  const initialCorrelation = searchParams.get("correlationId") ?? "";
  const [draftCorrelationOverride, setDraftCorrelationOverride] = useState<string | null>(null);
  const [correlationOverride, setCorrelationOverride] = useState<string | null>(null);
  const [draftEventType, setDraftEventType] = useState("");
  const [draftClassification, setDraftClassification] = useState("");
  const [eventType, setEventType] = useState("");
  const [classification, setClassification] = useState("");
  const [auditPage, setAuditPage] = useState(0);
  const [changePage, setChangePage] = useState(0);
  const draftCorrelation = draftCorrelationOverride ?? initialCorrelation;
  const correlationId = correlationOverride ?? initialCorrelation;

  const audit = useQuery({
    queryKey: ["audit-console", correlationId, eventType, classification],
    queryFn: ({ signal }) => {
      const parameters = new URLSearchParams({ pageSize: "200" });
      if (correlationId) parameters.set("filter", `correlationId:${correlationId}`);
      if (eventType) parameters.set("eventType", eventType);
      if (classification) parameters.set("classification", classification);
      return apiFetch<AuditEventCollection>(`/api/v1/audit/events?${parameters}`, { signal });
    },
  });
  const changes = useQuery({
    queryKey: ["change-console", correlationId],
    queryFn: ({ signal }) => {
      const parameters = new URLSearchParams({ pageSize: "200" });
      if (correlationId) parameters.set("filter", `correlationId:${correlationId}`);
      return apiFetch<ChangeRecordCollection>(`/api/v1/change-records?${parameters}`, { signal });
    },
  });
  const integrity = useQuery({
    queryKey: ["audit-integrity"],
    queryFn: ({ signal }) => apiFetch<AuditIntegrity>("/api/v1/audit/integrity", { signal }),
    refetchInterval: 15_000,
  });
  const errors = [audit.error, changes.error, integrity.error]
    .filter((error): error is ApiError => error instanceof ApiError);
  const auditResultPage = getResultPage(audit.data?.items.length ?? 0, auditPage);
  const changeResultPage = getResultPage(changes.data?.items.length ?? 0, changePage);
  const visibleAuditEvents = audit.data?.items.slice(auditResultPage.start, auditResultPage.end) ?? [];
  const visibleChanges = changes.data?.items.slice(changeResultPage.start, changeResultPage.end) ?? [];

  function applyFilters(event: FormEvent) {
    event.preventDefault();
    setCorrelationOverride(draftCorrelation.trim());
    setEventType(draftEventType.trim());
    setClassification(draftClassification);
    setAuditPage(0);
    setChangePage(0);
  }

  return (
    <div className="space-y-7">
      <PageHeader eyebrow="Audit en bewijs" title="Onveranderbare audit" description="Volg wie wat deed, met welk resultaat en binnen welke correlatie. De tijdlijn toont maximaal de 200 meest recente treffers; gebruik de filters om specifieke oudere evidence gericht terug te vinden." />

      {errors.map((error) => (
        <ProblemPanel key={`${error.problem.code}-${error.problem.detail}`} problem={error.problem} />
      ))}

      <SummaryStrip items={[
        { label: "Auditevents", value: audit.data?.items.length ?? 0, detail: "Tenant- en correlatiegescopet", icon: FileCheck2, tone: "brand" },
        { label: "Wijzigingsrecords", value: changes.data?.items.length ?? 0, detail: "Uitvoering en validatie", icon: Link2, tone: "neutral" },
        { label: "Geldige hashes", value: `${integrity.data?.validCount ?? 0}/${integrity.data?.checkedCount ?? 0}`, detail: "SHA-256 payloadintegriteit", icon: ShieldAlert, tone: integrity.data?.status === "healthy" ? "success" : "danger" },
        { label: "Dubbele sequences", value: integrity.data?.duplicateSequenceCount ?? 0, detail: "Append-only volgordecontrole", icon: Filter, tone: integrity.data?.duplicateSequenceCount ? "danger" : "success" },
      ]} />

      <section className="grid gap-5 lg:grid-cols-[minmax(0,1fr)_minmax(320px,0.45fr)]">
        <Card>
          <CardHeader icon={<Filter aria-hidden="true" />} title="Auditfilters" description="Exacte tenant- en correlatiescope" />
          <CardContent>
            <form onSubmit={applyFilters} className="grid gap-4 md:grid-cols-3">
              <label className="text-sm">
                <span className="mb-1 block font-medium">Correlatie-ID</span>
                <input value={draftCorrelation} onChange={(event) => setDraftCorrelationOverride(event.target.value)} maxLength={200} className="h-10 w-full rounded-control border bg-surface px-3 font-mono text-sm" />
              </label>
              <label className="text-sm">
                <span className="mb-1 block font-medium">Eventtype</span>
                <input value={draftEventType} onChange={(event) => setDraftEventType(event.target.value)} className="h-10 w-full rounded-control border bg-surface px-3" placeholder="Bijv. ActionValidated" />
              </label>
              <label className="text-sm">
                <span className="mb-1 block font-medium">Classificatie</span>
                <select value={draftClassification} onChange={(event) => setDraftClassification(event.target.value)} className="h-10 w-full rounded-control border bg-surface px-3">
                  <option value="">Alle classificaties</option>
                  <option value="internal">internal</option>
                  <option value="confidential">confidential</option>
                  <option value="restricted">restricted</option>
                </select>
              </label>
              <div className="md:col-span-3">
                <Button type="submit">Filters toepassen</Button>
              </div>
            </form>
          </CardContent>
        </Card>
        <Card>
          <CardHeader icon={<ShieldAlert aria-hidden="true" />} title="Integriteitscontrole" description="Volledige tenantscope" />
          <CardContent>
            {integrity.isLoading ? <p className="text-sm text-muted">Integriteit controleren…</p> : null}
            {integrity.data ? (
              <>
                <StatusBadge tone={integrity.data.status === "healthy" ? "success" : "danger"}>
                  {integrity.data.status}
                </StatusBadge>
                <p className="mt-3 text-sm text-muted">
                  {integrity.data.validCount}/{integrity.data.checkedCount} hashes geldig · {integrity.data.duplicateSequenceCount} dubbele sequences
                </p>
              </>
            ) : null}
          </CardContent>
        </Card>
      </section>

      <section className="grid gap-6 xl:grid-cols-[minmax(0,1.25fr)_minmax(0,0.75fr)]">
        <Card>
          <CardHeader
            icon={<FileCheck2 aria-hidden="true" />}
            title="Events"
            description={audit.data?.items.length
              ? `${auditResultPage.start + 1}–${auditResultPage.end} van ${audit.data.items.length} geladen · maximaal 200 recente treffers`
              : "0 zichtbaar"}
          />
          <CardContent>
            {audit.isLoading ? <InlineLoading label="Auditevents laden…" /> : null}
            {audit.data?.items.length === 0 ? (
              <p className="rounded-control bg-surface-raised p-4 text-sm text-muted">Geen auditevents voor deze filters.</p>
            ) : null}
            <Timeline label="Audittijdlijn" items={visibleAuditEvents.map((event) => ({
              id: event.id,
              title: event.eventType,
              timestamp: formatTimestamp(event.occurredAt),
              description: (
                <>
                  <p>{event.summary}</p>
                  <details className="mt-3 rounded-control border bg-surface-raised px-3 py-2 text-xs">
                    <summary className="min-h-11 cursor-pointer content-center font-semibold text-ink">
                      Technisch integriteitsbewijs
                    </summary>
                    <dl className="mt-2 grid gap-2 border-t pt-3">
                      <div>
                        <dt className="text-muted">Sequence</dt>
                        <dd className="font-mono text-ink">#{event.sequence}</dd>
                      </div>
                      <div>
                        <dt className="text-muted">Correlatie-ID</dt>
                        <dd className="break-all font-mono text-ink">{event.correlationId}</dd>
                      </div>
                      <div>
                        <dt className="text-muted">Payloadhash (SHA-256)</dt>
                        <dd className="break-all font-mono text-ink">{event.payloadHash}</dd>
                      </div>
                    </dl>
                  </details>
                </>
              ),
              meta: <div className="flex flex-wrap gap-2"><StatusBadge tone={event.integrity === "valid" ? "success" : "danger"}>{event.integrity}</StatusBadge><StatusBadge tone="neutral">{event.classification}</StatusBadge></div>,
              tone: event.integrity === "valid" ? "success" : "danger",
            }))} />
            <Pagination
              label="Paginering auditevents"
              {...auditResultPage}
              total={audit.data?.items.length ?? 0}
              onPageChange={setAuditPage}
            />
          </CardContent>
        </Card>

        <Card>
          <CardHeader
            icon={<Link2 aria-hidden="true" />}
            title="Wijzigingsrecords"
            description={changes.data?.items.length
              ? `${changeResultPage.start + 1}–${changeResultPage.end} van ${changes.data.items.length} geladen · maximaal 200 recente treffers`
              : "0 zichtbaar"}
          />
          <CardContent>
            {changes.isLoading ? <InlineLoading label="Change records laden…" /> : null}
            {changes.data?.items.length === 0 ? (
              <p className="rounded-control bg-surface-raised p-4 text-sm text-muted">Geen change records voor deze filters.</p>
            ) : null}
            <ul className="divide-y">
              {visibleChanges.map((change) => (
                <li key={change.id} className="py-4">
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <p className="font-medium">{change.actionCode}</p>
                    <StatusBadge tone={change.validationResult === "succeeded" ? "success" : "attention"}>
                      {change.validationResult}
                    </StatusBadge>
                  </div>
                  <p className="mt-2 text-sm text-muted">
                    {change.executionResult} · risico {change.risk}
                  </p>
                  <p className="mt-2 font-mono text-xs text-muted">{change.correlationId}</p>
                </li>
              ))}
            </ul>
            <Pagination
              label="Paginering wijzigingsrecords"
              {...changeResultPage}
              total={changes.data?.items.length ?? 0}
              onPageChange={setChangePage}
            />
          </CardContent>
        </Card>
      </section>

      <p className="text-sm text-muted">
        Gecontroleerde exports en supportbundels staan in de{" "}
        <Link className="font-medium text-brand hover:underline" href="/operations/jobs">
          operationele werkruimte
        </Link>.
      </p>
    </div>
  );
}
