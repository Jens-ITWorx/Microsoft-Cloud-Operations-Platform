"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowRight, Filter, Search, UsersRound } from "lucide-react";
import Link from "next/link";
import { usePathname, useSearchParams } from "next/navigation";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { DataTable, DataTableCell, DataTableContainer, DataTableHead, DataTableHeaderCell, DataTableRow } from "@/components/ui/data-table";
import { FilterBar } from "@/components/ui/filter-bar";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { ApiError, apiFetch, type ObjectCollection } from "@/lib/api/client";
import { PanelLoading } from "@/components/ui/loading-indicators";

interface IdentityListProps {
  kind: "users" | "groups";
}

const sourceLabels: Record<string, string> = {
  cloud: "Cloud beheerd",
  hybridOnPremises: "Lokaal beheerd",
  external: "Extern",
  unknown: "Onbekend",
};
const statusLabels: Record<string, string> = { active: "Actief", disabled: "Geblokkeerd", deleted: "Verwijderd" };
const freshnessLabels: Record<string, string> = { live: "Live", recent: "Recent", stale: "Verouderd", unknown: "Onbekend" };

export function IdentityList({ kind }: IdentityListProps) {
  const pathname = usePathname();
  const searchParams = useSearchParams();
  const queryString = searchParams.toString();
  const title = kind === "users" ? "Gebruikers" : "Groepen";
  const results = useQuery({
    queryKey: ["identity-list", kind, queryString],
    queryFn: () => {
      const parameters = new URLSearchParams(queryString);
      if (!parameters.has("pageSize")) parameters.set("pageSize", "25");
      return apiFetch<ObjectCollection>(`/api/v1/${kind}?${parameters}`);
    },
  });
  const returnTo = `${pathname}${queryString ? `?${queryString}` : ""}`;

  return (
    <div className="space-y-6">
      <PageHeader
        eyebrow="People & Access · Identiteitsinventaris"
        title={title}
        description="Server-side zoeken, filters en paging met zichtbare bron-, source-of-authority- en freshnesscontext."
        actions={<nav aria-label="Identiteitscollecties" className="flex rounded-control border bg-surface p-1 text-sm">
          <Link className={`rounded-control px-3 py-2 ${kind === "users" ? "bg-brand text-on-brand" : "hover:bg-surface-raised"}`} href="/people/users">Gebruikers</Link>
          <Link className={`rounded-control px-3 py-2 ${kind === "groups" ? "bg-brand text-on-brand" : "hover:bg-surface-raised"}`} href="/people/groups">Groepen</Link>
        </nav>}
      />

      <FilterBar result={queryString ? "Server-side filters actief" : "Alle objecten"}>
          <form action={pathname} className="grid w-full gap-3 sm:grid-cols-2 xl:grid-cols-3 2xl:grid-cols-[minmax(260px,1fr)_repeat(4,minmax(140px,auto))_auto]">
            <label className="relative sm:col-span-2 xl:col-span-1">
              <span className="sr-only">Zoeken</span>
              <Search className="absolute left-3 top-1/2 -translate-y-1/2 text-muted" size={17} aria-hidden="true" />
              <input name="q" defaultValue={searchParams.get("q") ?? ""} className="h-10 w-full rounded-control border bg-surface pl-9 pr-3 text-sm" placeholder={kind === "users" ? "Naam, e-mail of object-id" : "Groepsnaam of object-id"} />
            </label>
            <label>
              <span className="sr-only">Status</span>
              <select name="status" defaultValue={searchParams.get("status") ?? ""} className="h-10 w-full rounded-control border bg-surface px-3 text-sm">
                <option value="">Alle statussen</option>
                <option value="active">Actief</option>
                <option value="disabled">Geblokkeerd</option>
                <option value="deleted">Verwijderd</option>
              </select>
            </label>
            <label>
              <span className="sr-only">Bron van waarheid</span>
              <select name="sourceOfAuthority" defaultValue={searchParams.get("sourceOfAuthority") ?? ""} className="h-10 w-full rounded-control border bg-surface px-3 text-sm">
                <option value="">Alle bronnen</option>
                {Object.entries(sourceLabels).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
              </select>
            </label>
            {kind === "groups" ? (
              <label>
                <span className="sr-only">Groeptype</span>
                <select name="groupKind" defaultValue={searchParams.get("groupKind") ?? ""} className="h-10 w-full rounded-control border bg-surface px-3 text-sm">
                  <option value="">Alle groeptypen</option>
                  <option value="security">Beveiligingsgroep</option>
                  <option value="microsoft365">Samenwerkingsgroep</option>
                  <option value="mailEnabledSecurity">Mail-beveiligingsgroep</option>
                  <option value="distribution">Distributiegroep</option>
                </select>
              </label>
            ) : <span aria-hidden="true" className="hidden 2xl:block" />}
            <label>
              <span className="sr-only">Sortering</span>
              <select name="sort" defaultValue={searchParams.get("sort") ?? "name"} className="h-10 w-full rounded-control border bg-surface px-3 text-sm">
                <option value="name">Naam A–Z</option>
                <option value="name-desc">Naam Z–A</option>
                <option value="freshness">Meest recent</option>
                <option value="status">Status</option>
              </select>
            </label>
            <Button type="submit"><Filter size={16} aria-hidden="true" />Toepassen</Button>
          </form>
      </FilterBar>

      {results.error instanceof ApiError ? <ProblemPanel problem={results.error.problem} actionLabel="Opnieuw proberen" onAction={() => results.refetch()} /> : null}
      {results.isLoading ? <PanelLoading label={`${title} laden…`} /> : null}
      {results.data ? (
        <Card>
          <div className="flex flex-wrap items-center justify-between gap-3 border-b px-5 py-4">
            <div className="flex items-center gap-2"><UsersRound size={18} aria-hidden="true" /><h2 className="font-semibold">{results.data.page.count} resultaten</h2></div>
            <StatusBadge system="freshness" tone={["live", "recent"].includes(results.data.freshness.state) ? "success" : "attention"}>{results.data.freshness.state}</StatusBadge>
          </div>
          {results.data.items.length === 0 ? (
            <CardContent><p className="text-sm text-muted">Geen objecten voor deze server-side filters.</p></CardContent>
          ) : (
            <>
            <div className="divide-y md:hidden">
              {results.data.items.map((item) => {
                const detailPath = item.objectType === "identity.group" ? `/people/groups/${item.id}` : `/people/users/${item.id}`;
                return <Link className="block px-4 py-4 hover:bg-surface-raised" href={`${detailPath}?returnTo=${encodeURIComponent(returnTo)}`} key={item.id}><div className="flex items-start justify-between gap-3"><div className="min-w-0"><p className="truncate font-semibold">{item.displayName}</p><p className="mt-1 truncate text-xs text-muted">{item.canonicalName ?? item.externalId}</p></div><StatusBadge system="health" tone={item.status === "active" ? "success" : item.status === "deleted" ? "danger" : "attention"}>{statusLabels[item.status] ?? item.status}</StatusBadge></div><div className="mt-3 flex flex-wrap items-center gap-2 text-xs text-muted"><StatusBadge system="source" tone="neutral">{sourceLabels[item.sourceOfAuthority ?? "unknown"] ?? "Onbekend"}</StatusBadge><span>{freshnessLabels[item.freshness.state] ?? item.freshness.state}</span><ArrowRight className="ml-auto text-brand" size={15} aria-hidden="true" /></div></Link>;
              })}
            </div>
            <DataTableContainer className="hidden rounded-none border-x-0 shadow-none md:block">
              <DataTable className="min-w-[840px]">
                <DataTableHead>
                  <DataTableRow><DataTableHeaderCell>Object</DataTableHeaderCell><DataTableHeaderCell>Status</DataTableHeaderCell><DataTableHeaderCell>Bron</DataTableHeaderCell><DataTableHeaderCell>Freshness</DataTableHeaderCell><DataTableHeaderCell><span className="sr-only">Openen</span></DataTableHeaderCell></DataTableRow>
                </DataTableHead>
                <tbody className="divide-y">
                  {results.data.items.map((item) => {
                    const detailPath = item.objectType === "identity.group" ? `/people/groups/${item.id}` : `/people/users/${item.id}`;
                    return (
                      <DataTableRow key={item.id}>
                        <DataTableCell><p className="font-medium">{item.displayName}</p><p className="mt-1 text-muted">{item.canonicalName ?? item.externalId}</p></DataTableCell>
                        <DataTableCell><StatusBadge system="health" tone={item.status === "active" ? "success" : item.status === "deleted" ? "danger" : "attention"}>{statusLabels[item.status] ?? item.status}</StatusBadge></DataTableCell>
                        <DataTableCell><StatusBadge system="source" tone="neutral">{sourceLabels[item.sourceOfAuthority ?? "unknown"] ?? item.sourceOfAuthority ?? "Onbekend"}</StatusBadge></DataTableCell>
                        <DataTableCell><span className="block">{freshnessLabels[item.freshness.state] ?? item.freshness.state}</span><span className="text-xs text-muted">{item.freshness.collectedAt ? new Date(item.freshness.collectedAt).toLocaleString("nl-BE") : "Onbekend"}</span></DataTableCell>
                        <DataTableCell className="text-right"><Link aria-label={`Open ${item.displayName}`} className="inline-flex items-center gap-1 font-medium text-brand hover:underline" href={`${detailPath}?returnTo=${encodeURIComponent(returnTo)}`}>Open <ArrowRight size={15} aria-hidden="true" /></Link></DataTableCell>
                      </DataTableRow>
                    );
                  })}
                </tbody>
              </DataTable>
            </DataTableContainer>
            </>
          )}
          <div className="flex justify-end border-t px-5 py-4">
            {results.data.page.nextCursor ? (
              <Link className="rounded-control border bg-surface px-4 py-2 text-sm font-medium hover:bg-surface-raised" href={`${pathname}?${nextQuery(searchParams, results.data.page.nextCursor)}`}>Volgende pagina</Link>
            ) : <span className="text-sm text-muted">Einde van de resultaten</span>}
          </div>
        </Card>
      ) : null}
    </div>
  );
}

function nextQuery(searchParams: URLSearchParams, cursor: string): string {
  const next = new URLSearchParams(searchParams);
  next.set("cursor", cursor);
  return next.toString();
}
