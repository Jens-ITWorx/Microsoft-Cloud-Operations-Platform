"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowRight, Boxes, Check, Cloud, Copy, Filter, Layers3, Server, ShieldAlert } from "lucide-react";
import Link from "next/link";
import { usePathname, useSearchParams } from "next/navigation";
import { useState } from "react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { DataTable, DataTableCell, DataTableContainer, DataTableHead, DataTableHeaderCell, DataTableRow } from "@/components/ui/data-table";
import { FilterBar } from "@/components/ui/filter-bar";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import { TopologyView } from "@/components/ui/topology-view";
import { DistributionBar, ProgressRing } from "@/components/ui/visual-metrics";
import {
  ApiError,
  apiFetch,
  type AzureResourceCollection,
  type AzureSubscription,
} from "@/lib/api/client";
import { PanelLoading } from "@/components/ui/loading-indicators";

export function AzureResourceList() {
  const pathname = usePathname();
  const searchParams = useSearchParams();
  const queryString = searchParams.toString();
  const subscriptions = useQuery({
    queryKey: ["azure-subscriptions"],
    queryFn: () => apiFetch<AzureSubscription[]>("/api/v1/azure/subscriptions"),
  });
  const resources = useQuery({
    queryKey: ["azure-resources", queryString],
    queryFn: () => {
      const parameters = new URLSearchParams(queryString);
      if (!parameters.has("pageSize")) parameters.set("pageSize", "25");
      return apiFetch<AzureResourceCollection>(`/api/v1/azure/resources?${parameters}`);
    },
  });
  const returnTo = `${pathname}${queryString ? `?${queryString}` : ""}`;
  const error = [resources.error, subscriptions.error]
    .find((candidate): candidate is ApiError => candidate instanceof ApiError);

  return (
    <div className="space-y-6">
      <PageHeader eyebrow="Azure · Resource Graph + ARM" title="Azure-resource-inventaris" description="Resource Graph levert brede discovery. VM-status en acties worden vóór iedere write via ARM live herlezen." actions={<Link className="rounded-control border bg-surface px-4 py-2 text-sm font-semibold hover:border-brand/40 hover:bg-surface-raised" href="/settings/providers">Azureprovider en synchronisatie beheren</Link>} />

      <FilterBar result={queryString ? "Resource Graph-filters actief" : "Alle resources"}>
          <form action={pathname} className="grid w-full gap-3 lg:grid-cols-[minmax(220px,1.3fr)_repeat(3,minmax(170px,1fr))_auto]">
            <label>
              <span className="sr-only">Azure-resource zoeken</span>
              <input name="q" defaultValue={searchParams.get("q") ?? ""} className="h-10 w-full rounded-control border bg-surface px-3 text-sm" placeholder="Naam of resource-id" />
            </label>
            <label>
              <span className="sr-only">Subscription</span>
              <select name="subscriptionId" defaultValue={searchParams.get("subscriptionId") ?? ""} className="h-10 w-full rounded-control border bg-surface px-3 text-sm">
                <option value="">Alle subscriptions</option>
                {subscriptions.data?.map((subscription) => (
                  <option key={subscription.id} value={subscription.subscriptionId}>{subscription.displayName}</option>
                ))}
              </select>
            </label>
            <label>
              <span className="sr-only">Resourcetype</span>
              <select name="resourceType" defaultValue={searchParams.get("resourceType") ?? ""} className="h-10 w-full rounded-control border bg-surface px-3 text-sm">
                <option value="">Alle resourcetypen</option>
                <option value="microsoft.compute/virtualmachines">Virtual machines</option>
                <option value="microsoft.storage/storageaccounts">Storage accounts</option>
                <option value="microsoft.network/virtualnetworks">Virtual networks</option>
                <option value="microsoft.keyvault/vaults">Key Vaults</option>
              </select>
            </label>
            <label>
              <span className="sr-only">Omgeving</span>
              <select name="environment" defaultValue={searchParams.get("environment") ?? ""} className="h-10 w-full rounded-control border bg-surface px-3 text-sm">
                <option value="">Alle omgevingen</option>
                <option value="production">Productie</option>
                <option value="nonProduction">Niet-productie</option>
                <option value="unknown">Onbekend</option>
              </select>
            </label>
            <Button type="submit"><Filter size={16} aria-hidden="true" />Toepassen</Button>
          </form>
      </FilterBar>

      {error ? <ProblemPanel problem={error.problem} actionLabel="Opnieuw proberen" onAction={() => void Promise.all([resources.refetch(), subscriptions.refetch()])} /> : null}
      {resources.isLoading ? <PanelLoading label="Azure-resources laden…" /> : null}
      {resources.data ? (
        <>
          {resources.data.diagnostics.map((diagnostic) => (
            <div key={diagnostic} className="flex gap-2 rounded-card border border-warning bg-warning-soft p-4 text-sm text-warning">
              <ShieldAlert className="mt-0.5 shrink-0" size={17} aria-hidden="true" />{diagnostic}
            </div>
          ))}
          <SummaryStrip items={[
            { label: "Resources", value: resources.data.page.count, detail: "Huidige Resource Graph-pagina", icon: Boxes, tone: "brand" },
            { label: "Subscriptions", value: subscriptions.data?.length ?? 0, detail: "Expliciete Azure-context", icon: Cloud, tone: "neutral" },
            { label: "Productie", value: resources.data.items.filter((item) => item.environment === "production").length, detail: "Beschermde omgevingscontext", icon: Server, tone: resources.data.items.some((item) => item.environment === "production") ? "warning" : "neutral" },
            { label: "Resourcegroepen", value: new Set(resources.data.items.map((item) => `${item.subscriptionId}:${item.resourceGroup}`)).size, detail: resources.data.freshness.state, icon: Layers3, tone: resources.data.freshness.state === "recent" ? "success" : "warning" },
          ]} />
          <Card>
            <CardHeader title="Resource Graph-beeld" description="Verdeling binnen de huidige server-side pagina; geen cross-subscription extrapolatie." />
            <CardContent className="grid gap-6 lg:grid-cols-[minmax(220px,0.4fr)_minmax(0,1fr)]">
              <ProgressRing
                label="Productieaandeel"
                value={resources.data.items.length > 0 ? (resources.data.items.filter((item) => item.environment === "production").length / resources.data.items.length) * 100 : 0}
                tone={resources.data.items.some((item) => item.environment === "production") ? "warning" : "success"}
                size="lg"
                detail={`${resources.data.items.filter((item) => item.environment === "production").length}/${resources.data.items.length} resources in deze pagina zijn als productie geclassificeerd.`}
              />
              <div className="space-y-4">
                <DistributionBar
                  label="Omgevingsverdeling"
                  segments={[
                    { label: "productie", value: resources.data.items.filter((item) => item.environment === "production").length, tone: "warning" },
                    { label: "niet-productie", value: resources.data.items.filter((item) => item.environment === "nonProduction").length, tone: "success" },
                    { label: "onbekend", value: resources.data.items.filter((item) => item.environment === "unknown").length, tone: "neutral" },
                  ]}
                />
                <DistributionBar
                  label="VM versus overige resources"
                  segments={[
                    { label: "VM", value: resources.data.items.filter((item) => item.resourceType === "microsoft.compute/virtualmachines").length, tone: "brand" },
                    { label: "overig", value: resources.data.items.filter((item) => item.resourceType !== "microsoft.compute/virtualmachines").length, tone: "neutral" },
                  ]}
                />
              </div>
            </CardContent>
          </Card>
          {subscriptions.data?.length ? <TopologyView label="Abonnementshiërarchie" nodes={subscriptions.data.map((subscription) => ({ id: subscription.id, label: subscription.displayName, detail: subscription.subscriptionId, status: <StatusBadge tone={subscription.state === "Enabled" ? "success" : "attention"}>{subscription.state}</StatusBadge> }))} /> : null}
          <Card>
            <div className="flex flex-wrap items-center justify-between gap-3 border-b px-5 py-4">
              <div className="flex items-center gap-2"><Boxes size={18} aria-hidden="true" /><h2 className="font-semibold">{resources.data.page.count} resultaten op deze pagina</h2></div>
              <div className="flex gap-2">
                <StatusBadge tone={resources.data.readCapability?.availability === "available" ? "success" : "attention"}>
                  {resources.data.readCapability?.availability ?? "unavailable"}
                </StatusBadge>
                <StatusBadge tone={resources.data.freshness.state === "recent" ? "success" : "attention"}>
                  {resources.data.freshness.state}
                </StatusBadge>
              </div>
            </div>
            {resources.data.items.length === 0 ? (
              <CardContent><p className="text-sm text-muted">Geen resources voor deze server-side filters.</p></CardContent>
            ) : (
              <DataTableContainer className="rounded-none border-x-0 shadow-none">
                <DataTable className="min-w-[1020px] table-fixed">
                  <colgroup>
                    <col className="w-[21%]" />
                    <col className="w-[17%]" />
                    <col className="w-[16%]" />
                    <col className="w-[13%]" />
                    <col className="w-[11%]" />
                    <col className="w-[13%]" />
                    <col className="w-[9%]" />
                  </colgroup>
                  <DataTableHead className="z-[3]">
                    <DataTableRow><DataTableHeaderCell>Resource</DataTableHeaderCell><DataTableHeaderCell>Subscription / groep</DataTableHeaderCell><DataTableHeaderCell>Type</DataTableHeaderCell><DataTableHeaderCell>Omgeving</DataTableHeaderCell><DataTableHeaderCell>Status</DataTableHeaderCell><DataTableHeaderCell>Freshness</DataTableHeaderCell><DataTableHeaderCell className="sticky right-0 z-[4] bg-surface-subtle text-right shadow-[-10px_0_16px_-16px_var(--ink)]"><span className="sr-only">Openen</span></DataTableHeaderCell></DataTableRow>
                  </DataTableHead>
                  <tbody className="divide-y">
                    {resources.data.items.map((resource) => (
                      <DataTableRow className="group/resource" key={resource.id}>
                        <DataTableCell><p className="truncate font-medium" title={resource.displayName}>{resource.displayName}</p><AzureResourceIdentifier value={resource.externalId} /></DataTableCell>
                        <DataTableCell><p className="truncate" title={resource.subscriptionDisplayName}>{resource.subscriptionDisplayName}</p><p className="mt-1 truncate text-xs text-muted" title={resource.resourceGroup || "subscriptionniveau"}>{resource.resourceGroup || "subscriptionniveau"}</p></DataTableCell>
                        <DataTableCell className="break-all font-mono text-xs leading-5">{resource.resourceType}</DataTableCell>
                        <DataTableCell><StatusBadge tone={environmentTone(resource.environment)}>{environmentLabel(resource.environment)}</StatusBadge></DataTableCell>
                        <DataTableCell><p>{resource.powerState === "notApplicable" ? resource.provisioningState : resource.powerState}</p><p className="mt-1 text-xs text-muted">{resource.location}</p></DataTableCell>
                        <DataTableCell><span className="block">{resource.freshness.state}</span><span className="text-xs text-muted">{formatDate(resource.freshness.collectedAt)}</span></DataTableCell>
                        <DataTableCell className="sticky right-0 z-[2] bg-surface text-right shadow-[-10px_0_16px_-16px_var(--ink)] transition-colors group-hover/resource:bg-surface-raised"><Link aria-label={`Open ${resource.displayName}`} className="inline-flex min-h-8 items-center gap-1 rounded-control px-2 font-semibold text-brand hover:bg-brand/10" href={`/azure/${resource.id}?returnTo=${encodeURIComponent(returnTo)}`}>Open <ArrowRight className="shrink-0" size={15} aria-hidden="true" /></Link></DataTableCell>
                      </DataTableRow>
                    ))}
                  </tbody>
                </DataTable>
              </DataTableContainer>
            )}
            <div className="flex justify-end border-t px-5 py-4">
              {resources.data.page.nextCursor ? (
                <Link className="rounded-control border bg-surface px-4 py-2 text-sm font-medium hover:bg-surface-raised" href={`${pathname}?${nextQuery(searchParams, resources.data.page.nextCursor)}`}>Volgende pagina</Link>
              ) : <span className="text-sm text-muted">Einde van de resultaten</span>}
            </div>
          </Card>
        </>
      ) : null}
    </div>
  );
}

function AzureResourceIdentifier({ value }: { value: string }) {
  const [copied, setCopied] = useState(false);
  const segments = value.split("/").filter(Boolean);
  const compactValue = segments.length >= 2 ? `…/${segments.slice(-2).join("/")}` : value;

  async function copyIdentifier() {
    try {
      await navigator.clipboard.writeText(value);
      setCopied(true);
      window.setTimeout(() => setCopied(false), 1_800);
    } catch {
      setCopied(false);
    }
  }

  return (
    <div className="mt-1 flex min-w-0 items-center gap-1.5">
      <span className="sr-only">Volledig resource-ID: {value}</span>
      <code aria-hidden="true" className="min-w-0 flex-1 truncate text-[11px] text-muted" title={value}>{compactValue}</code>
      <button
        aria-label={copied ? "Resource-ID gekopieerd" : `Volledig resource-ID van ${segments.at(-1) ?? "resource"} kopiëren`}
        className="grid size-7 shrink-0 place-items-center rounded-control text-muted hover:bg-surface-raised hover:text-brand"
        onClick={() => void copyIdentifier()}
        title={copied ? "Gekopieerd" : "Volledig resource-ID kopiëren"}
        type="button"
      >
        {copied ? <Check size={13} aria-hidden="true" /> : <Copy size={13} aria-hidden="true" />}
      </button>
      <span aria-live="polite" className="sr-only">{copied ? "Resource-ID gekopieerd" : ""}</span>
    </div>
  );
}

function environmentTone(environment: string): "danger" | "success" | "attention" {
  return environment === "production" ? "danger" : environment === "nonProduction" ? "success" : "attention";
}

function environmentLabel(environment: string): string {
  return environment === "production" ? "Productie" : environment === "nonProduction" ? "Niet-productie" : "Onbekend";
}

function formatDate(value?: string | null): string {
  return value ? new Date(value).toLocaleString("nl-BE") : "Onbekend";
}

function nextQuery(searchParams: URLSearchParams, cursor: string): string {
  const next = new URLSearchParams(searchParams);
  next.set("cursor", cursor);
  return next.toString();
}
