"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowRight, Search } from "lucide-react";
import Link from "next/link";
import { useRouter } from "next/navigation";
import { FormEvent, useMemo, useState } from "react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Card, CardContent } from "@/components/ui/card";
import { DataTable, DataTableCell, DataTableContainer, DataTableHead, DataTableHeaderCell, DataTableRow } from "@/components/ui/data-table";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { ApiError, apiFetch, type ObjectCollection } from "@/lib/api/client";
import { managedObjectPresentation } from "@/lib/managed-object-navigation";

function statusTone(status: string): "success" | "attention" | "danger" | "neutral" {
  if (["active", "healthy", "connected", "compliant"].includes(status)) return "success";
  if (["deleted", "disabled", "failed", "critical"].includes(status)) return "danger";
  if (["warning", "degraded", "stale", "noncompliant"].includes(status)) return "attention";
  return "neutral";
}

export function SearchExperience({ initialQuery }: { initialQuery: string }) {
  const router = useRouter();
  const [query, setQuery] = useState(initialQuery);
  const trimmed = initialQuery.trim();
  const results = useQuery({
    queryKey: ["search", trimmed],
    queryFn: () => apiFetch<ObjectCollection>(`/api/v1/search?q=${encodeURIComponent(trimmed)}&pageSize=50`),
    enabled: trimmed.length > 0,
  });
  const domainCounts = useMemo(() => {
    const counts = new Map<string, number>();
    for (const item of results.data?.items ?? []) {
      const domain = managedObjectPresentation(item).domain;
      counts.set(domain, (counts.get(domain) ?? 0) + 1);
    }
    return Array.from(counts.entries()).sort((left, right) => right[1] - left[1]);
  }, [results.data?.items]);

  function submit(event: FormEvent) {
    event.preventDefault();
    if (query.trim()) router.push(`/search?q=${encodeURIComponent(query.trim())}`);
  }

  return (
    <div className="space-y-6">
      <PageHeader
        eyebrow="Globaal zoeken · Actieve tenant"
        title="Zoeken in MCOP"
        description="Vind toegankelijke gebruikers, groepen, mailboxen, Azure-resources, toestellen en governance-objecten. Type, domein, bron en freshness blijven zichtbaar."
      />
      <form onSubmit={submit} role="search" className="flex max-w-4xl gap-2">
        <label htmlFor="global-search" className="sr-only">Zoek in de actieve tenant</label>
        <div className="relative flex-1">
          <Search className="absolute left-3 top-1/2 -translate-y-1/2 text-muted" size={18} aria-hidden="true" />
          <input id="global-search" autoFocus value={query} onChange={(event) => setQuery(event.target.value)} className="h-11 w-full rounded-control border bg-surface pl-10 pr-3" placeholder="Naam, e-mail, object-ID of resource" />
        </div>
        <button className="rounded-control bg-brand px-5 font-semibold text-on-brand hover:bg-brand-strong" type="submit">Zoeken</button>
      </form>
      {results.error instanceof ApiError ? <ProblemPanel problem={results.error.problem} actionLabel="Opnieuw zoeken" onAction={() => void results.refetch()} /> : null}
      {!trimmed ? (
        <Card><CardContent><p className="text-sm text-muted">Zoek op naam, e-mail, object-ID of resource. Alleen domeinen waarvoor uw actuele rol, tenantgrant en capability toegang geven worden getoond.</p></CardContent></Card>
      ) : null}
      {results.isLoading ? <div aria-live="polite" className="rounded-card border bg-surface p-6 text-muted">Toegankelijke tenantinventory doorzoeken…</div> : null}
      {results.data ? (
        <Card>
          <div className="flex flex-wrap items-center justify-between gap-3 border-b px-5 py-4">
            <div>
              <h2 className="font-semibold">{results.data.page.count} {results.data.page.count === 1 ? "resultaat" : "resultaten"}</h2>
              {domainCounts.length ? <p className="mt-1 text-xs text-muted">{domainCounts.map(([domain, count]) => `${domain} ${count}`).join(" · ")}</p> : null}
            </div>
            <StatusBadge tone={["live", "recent"].includes(results.data.freshness.state) ? "success" : "attention"}>{results.data.freshness.state}</StatusBadge>
          </div>
          {results.data.items.length === 0 ? (
            <CardContent><p className="text-sm text-muted">Geen toegankelijke objecten gevonden. Controleer de spelling of gebruik een object-ID.</p></CardContent>
          ) : (
            <DataTableContainer aria-label="Globale zoekresultaten" className="rounded-none border-x-0 border-b-0 shadow-none">
              <DataTable caption="Globale MCOP-zoekresultaten" className="min-w-[900px]">
                <DataTableHead>
                  <DataTableRow>
                    <DataTableHeaderCell>Object</DataTableHeaderCell>
                    <DataTableHeaderCell>Type en domein</DataTableHeaderCell>
                    <DataTableHeaderCell>Status</DataTableHeaderCell>
                    <DataTableHeaderCell>Bron</DataTableHeaderCell>
                    <DataTableHeaderCell>Freshness</DataTableHeaderCell>
                    <DataTableHeaderCell><span className="sr-only">Openen</span></DataTableHeaderCell>
                  </DataTableRow>
                </DataTableHead>
                <tbody>
                  {results.data.items.map((item) => {
                    const presentation = managedObjectPresentation(item);
                    return (
                      <DataTableRow key={item.id}>
                        <DataTableCell><p className="font-medium">{item.displayName}</p><p className="mt-1 max-w-md truncate text-muted">{item.canonicalName ?? item.externalId}</p></DataTableCell>
                        <DataTableCell><p>{presentation.typeLabel}</p><p className="mt-1 text-xs text-muted">{presentation.domain}</p></DataTableCell>
                        <DataTableCell><StatusBadge tone={statusTone(item.status)}>{item.status}</StatusBadge></DataTableCell>
                        <DataTableCell>{item.sourceOfAuthority}</DataTableCell>
                        <DataTableCell><span className="block">{item.freshness.state}</span><span className="text-xs text-muted">{item.freshness.collectedAt ? new Date(item.freshness.collectedAt).toLocaleString("nl-BE") : "Onbekend"}</span></DataTableCell>
                        <DataTableCell className="text-right"><Link aria-label={`Open ${item.displayName}`} className="inline-flex items-center gap-1 font-medium text-brand hover:underline" href={presentation.href}>Open <ArrowRight size={15} aria-hidden="true" /></Link></DataTableCell>
                      </DataTableRow>
                    );
                  })}
                </tbody>
              </DataTable>
            </DataTableContainer>
          )}
        </Card>
      ) : null}
    </div>
  );
}
