"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowRight, Database, Filter, Forward, Mail, ShieldAlert } from "lucide-react";
import Link from "next/link";
import { usePathname, useSearchParams } from "next/navigation";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { DataTable, DataTableCell, DataTableContainer, DataTableHead, DataTableHeaderCell, DataTableRow } from "@/components/ui/data-table";
import { FilterBar } from "@/components/ui/filter-bar";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import { ApiError, apiFetch, type MailboxCollection } from "@/lib/api/client";
import { PanelLoading } from "@/components/ui/loading-indicators";

export function MailboxList() {
  const pathname = usePathname();
  const searchParams = useSearchParams();
  const queryString = searchParams.toString();
  const results = useQuery({
    queryKey: ["mailboxes", queryString],
    queryFn: () => apiFetch<MailboxCollection>(`/api/v1/mailboxes${queryString ? `?${queryString}` : ""}`),
  });
  const returnTo = `${pathname}${queryString ? `?${queryString}` : ""}`;

  return (
    <div className="space-y-6">
      <PageHeader eyebrow="Collaboration & Messaging · Exchange Online" title="Mailboxinventaris" description="Mailboxtype, adressen, quota, forwarding en delegaties zonder berichtinhoud of automatische-antwoordteksten op te slaan." actions={<Link className="rounded-control border bg-surface px-4 py-2 text-sm font-semibold hover:border-brand/40 hover:bg-surface-raised" href="/settings/providers">Provider en synchronisatie beheren</Link>} />

      <FilterBar result={queryString ? "Server-side filters actief" : "Alle mailboxen"}>
          <form action={pathname} className="grid w-full gap-3 md:grid-cols-[minmax(240px,1fr)_minmax(180px,auto)_minmax(180px,auto)_auto]">
            <label>
              <span className="sr-only">Mailbox zoeken</span>
              <input name="q" defaultValue={searchParams.get("q") ?? ""} className="h-10 w-full rounded-control border bg-surface px-3 text-sm" placeholder="Naam, SMTP-adres of object-id" />
            </label>
            <label>
              <span className="sr-only">Mailboxtype</span>
              <select name="mailboxType" defaultValue={searchParams.get("mailboxType") ?? ""} className="h-10 w-full rounded-control border bg-surface px-3 text-sm">
                <option value="">Alle typen</option>
                <option value="UserMailbox">User mailbox</option>
                <option value="SharedMailbox">Shared mailbox</option>
                <option value="RoomMailbox">Room mailbox</option>
                <option value="EquipmentMailbox">Equipment mailbox</option>
              </select>
            </label>
            <label>
              <span className="sr-only">Forwardingstatus</span>
              <select name="externalForwarding" defaultValue={searchParams.get("externalForwarding") ?? ""} className="h-10 w-full rounded-control border bg-surface px-3 text-sm">
                <option value="">Alle forwardingstates</option>
                <option value="true">Externe forwarding actief</option>
                <option value="false">Geen externe forwarding</option>
              </select>
            </label>
            <Button type="submit"><Filter size={16} aria-hidden="true" />Toepassen</Button>
          </form>
      </FilterBar>

      {results.error instanceof ApiError ? (
        <ProblemPanel problem={results.error.problem} actionLabel="Opnieuw proberen" onAction={() => results.refetch()} />
      ) : null}
      {results.isLoading ? <PanelLoading label="Mailboxes laden…" /> : null}
      {results.data ? (
        <>
          {results.data.diagnostics.map((diagnostic) => (
            <div key={diagnostic} className="flex gap-2 rounded-card border border-warning bg-warning-soft p-4 text-sm text-warning">
              <ShieldAlert className="mt-0.5 shrink-0" size={17} aria-hidden="true" />{diagnostic}
            </div>
          ))}
          <SummaryStrip items={[
            { label: "Resultaten", value: results.data.page.count, detail: "Huidige serverpagina", icon: Mail, tone: "brand" },
            { label: "Shared mailboxes", value: results.data.items.filter((item) => item.mailboxType === "SharedMailbox").length, detail: "Zonder berichtinhoud", icon: Database, tone: "neutral" },
            { label: "Externe forwarding", value: results.data.items.filter((item) => item.externalForwardingEnabled).length, detail: "Aandacht binnen huidige pagina", icon: Forward, tone: results.data.items.some((item) => item.externalForwardingEnabled) ? "danger" : "success" },
            { label: "Freshness", value: results.data.freshness.state, detail: capabilityLabel(results.data.readCapability?.availability), icon: ShieldAlert, tone: ["live", "recent"].includes(results.data.freshness.state) ? "success" : "warning" },
          ]} />
          <Card>
            <div className="flex flex-wrap items-center justify-between gap-3 border-b px-5 py-4">
              <div className="flex items-center gap-2"><Mail size={18} aria-hidden="true" /><h2 className="font-semibold">{results.data.page.count} resultaten</h2></div>
              <div className="flex flex-wrap gap-2">
                <StatusBadge system="capability" tone={results.data.readCapability?.availability === "available" ? "success" : "attention"}>
                  {results.data.readCapability?.availability ?? "unavailable"}
                </StatusBadge>
                <StatusBadge system="freshness" tone={["live", "recent"].includes(results.data.freshness.state) ? "success" : "attention"}>
                  {results.data.freshness.state}
                </StatusBadge>
              </div>
            </div>
            {results.data.items.length === 0 ? (
              <CardContent><p className="text-sm text-muted">Geen mailboxes voor deze server-side filters.</p></CardContent>
            ) : (
              <DataTableContainer className="rounded-none border-x-0 shadow-none">
                <DataTable className="min-w-[920px]">
                  <DataTableHead>
                    <DataTableRow><DataTableHeaderCell>Mailbox</DataTableHeaderCell><DataTableHeaderCell>Type</DataTableHeaderCell><DataTableHeaderCell>Gebruik / quota</DataTableHeaderCell><DataTableHeaderCell>Forwarding</DataTableHeaderCell><DataTableHeaderCell>Freshness</DataTableHeaderCell><DataTableHeaderCell><span className="sr-only">Openen</span></DataTableHeaderCell></DataTableRow>
                  </DataTableHead>
                  <tbody className="divide-y">
                    {results.data.items.map((mailbox) => (
                      <DataTableRow key={mailbox.id}>
                        <DataTableCell><p className="font-medium">{mailbox.displayName}</p><p className="mt-1 text-muted">{mailbox.primarySmtpAddress}</p></DataTableCell>
                        <DataTableCell>{mailbox.mailboxType}</DataTableCell>
                        <DataTableCell>{formatBytes(mailbox.totalItemSizeBytes)} / {formatBytes(mailbox.prohibitSendQuotaBytes)}</DataTableCell>
                        <DataTableCell><StatusBadge tone={mailbox.externalForwardingEnabled ? "danger" : "success"}>{mailbox.externalForwardingEnabled ? "Extern actief" : "Niet extern"}</StatusBadge></DataTableCell>
                        <DataTableCell><span className="block">{mailbox.freshness.state}</span><span className="text-xs text-muted">{formatDate(mailbox.freshness.collectedAt)}</span></DataTableCell>
                        <DataTableCell className="text-right"><Link aria-label={`Open ${mailbox.displayName}`} className="inline-flex items-center gap-1 font-medium text-brand hover:underline" href={`/mailboxes/${mailbox.id}?returnTo=${encodeURIComponent(returnTo)}`}>Open <ArrowRight size={15} aria-hidden="true" /></Link></DataTableCell>
                      </DataTableRow>
                    ))}
                  </tbody>
                </DataTable>
              </DataTableContainer>
            )}
            <div className="flex justify-end border-t px-5 py-4">
              {results.data.page.nextCursor ? (
                <Link className="rounded-control border bg-surface px-4 py-2 text-sm font-medium hover:bg-surface-raised" href={`${pathname}?${nextQuery(searchParams, results.data.page.nextCursor)}`}>Volgende pagina</Link>
              ) : <span className="text-sm text-muted">Einde van de resultaten</span>}
            </div>
          </Card>
        </>
      ) : null}
    </div>
  );
}

function formatBytes(value?: number | null): string {
  if (value === null || value === undefined) return "Onbekend";
  return new Intl.NumberFormat("nl-BE", { style: "unit", unit: "gigabyte", maximumFractionDigits: 1 }).format(value / 1_073_741_824);
}

function formatDate(value?: string | null): string {
  return value ? new Date(value).toLocaleString("nl-BE") : "Onbekend";
}

function capabilityLabel(value?: string): string {
  if (value === "readOnly") return "Alleen-lezen capability";
  if (value === "available") return "Beschikbare capability";
  if (value === "unavailable") return "Niet-beschikbare capability";
  return "Capability onbekend";
}

function nextQuery(searchParams: URLSearchParams, cursor: string): string {
  const next = new URLSearchParams(searchParams);
  next.set("cursor", cursor);
  return next.toString();
}
