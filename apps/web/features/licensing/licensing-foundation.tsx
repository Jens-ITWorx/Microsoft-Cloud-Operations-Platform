"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { BadgeCheck, CircleAlert, CircleGauge, Layers3, RefreshCw, ShieldAlert, Upload } from "lucide-react";
import Link from "next/link";
import { useEffect, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { CapabilityNotice } from "@/components/ui/capability-notice";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { DataTable, DataTableCell, DataTableContainer, DataTableHead, DataTableHeaderCell, DataTableRow } from "@/components/ui/data-table";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import { CapacityBar, DistributionBar } from "@/components/ui/visual-metrics";
import { ApiError, apiFetch, type LicenseInventory, type OperationReference, type SyncRun } from "@/lib/api/client";
import { useSessionAccess } from "@/lib/session/use-session-access";
import { PanelLoading } from "@/components/ui/loading-indicators";

const finalSyncStates = new Set(["succeeded", "partiallySucceeded", "failed", "cancelled"]);

export function LicensingFoundation() {
  const queryClient = useQueryClient();
  const { isDemo } = useSessionAccess();
  const [skuFilter, setSkuFilter] = useState("all");
  const inventory = useQuery({
    queryKey: ["licenses"],
    queryFn: ({ signal }) => apiFetch<LicenseInventory>("/api/v1/licenses", { signal }),
  });
  const sync = useMutation({
    mutationFn: () =>
      apiFetch<OperationReference>("/api/v1/sync-runs", {
        method: "POST",
        body: JSON.stringify({ provider: "graph", mode: "full", scope: "licenses" }),
      }),
  });
  const syncId = sync.data?.id;
  const run = useQuery({
    queryKey: ["license-sync", syncId],
    queryFn: ({ signal }) => apiFetch<SyncRun>(`/api/v1/sync-runs/${syncId}`, { signal }),
    enabled: !!syncId,
    refetchInterval: ({ state }) => state.error || finalSyncStates.has(state.data?.status ?? "") ? false : 1000,
  });
  const syncStatus = run.data?.status;
  const syncFinished = finalSyncStates.has(syncStatus ?? "");
  useEffect(() => {
    if (!syncId || !syncFinished) return;
    for (const key of ["licenses", "user-licensing", "operations", "audit", "providers"]) {
      void queryClient.invalidateQueries({ queryKey: [key] });
    }
  }, [queryClient, syncId, syncFinished]);

  if (!inventory.data && inventory.error instanceof ApiError) {
    return <ProblemPanel problem={inventory.error.problem} actionLabel="Opnieuw proberen" onAction={() => inventory.refetch()} />;
  }
  if (!inventory.data) return <PanelLoading label="Licenties laden…" />;

  const data = inventory.data;
  const capacity = data.skus.reduce(
    (total, sku) => ({
      enabled: total.enabled + sku.enabledUnits,
      consumed: total.consumed + sku.consumedUnits,
      available: total.available + sku.availableUnits,
    }),
    { enabled: 0, consumed: 0, available: 0 },
  );
  const failedAssignments = data.assignments.filter((item) => item.assignmentError || /error/i.test(item.assignmentState));
  const errors = failedAssignments.length;
  const affectedSkus = new Set(failedAssignments.map((item) => item.skuId));
  const directAssigned = data.assignments.filter((item) => item.source === "direct").length;
  const groupAssigned = data.assignments.filter((item) => item.source === "group").length;
  const otherAssigned = data.assignments.length - directAssigned - groupAssigned;
  const visibleSkus = data.skus.filter((sku) => {
    if (skuFilter === "full") return sku.availableUnits <= 0;
    if (skuFilter === "errors") return affectedSkus.has(sku.skuId);
    return true;
  });

  return (
    <div className="space-y-6">
      <PageHeader eyebrow="People & Access" title="Licenties en serviceplannen" description="Capaciteit en toewijzingen in de actieve tenant." actions={<>
          <Button variant="secondary" loading={sync.isPending || (!!syncId && !syncFinished && !run.error)} disabled={isDemo || !!run.error} onClick={() => sync.mutate()}>
            <RefreshCw size={16} aria-hidden="true" />Volledige sync
          </Button>
          {isDemo ? (
            <span aria-disabled="true" className="inline-flex h-10 cursor-not-allowed items-center justify-center gap-2 rounded-control bg-brand/45 px-4 text-sm font-semibold text-on-brand"><Upload size={16} aria-hidden="true" />Bulk importeren</span>
          ) : (
            <Link href="/licensing/bulk" className="inline-flex h-10 items-center justify-center gap-2 rounded-control bg-brand px-4 text-sm font-semibold text-on-brand hover:bg-brand-strong"><Upload size={16} aria-hidden="true" />Bulk importeren</Link>
          )}
      </>} />

      {isDemo ? <DemoReadOnlyNotice description="Bekijk de capaciteit en toewijzingen. Synchronisatie en bulkimport zijn uitgeschakeld." /> : null}

      {sync.error instanceof ApiError ? <ProblemPanel problem={sync.error.problem} /> : null}
      {run.error instanceof ApiError ? <ProblemPanel problem={run.error.problem} actionLabel="Status opnieuw ophalen" onAction={() => run.refetch()} /> : null}
      {inventory.error instanceof ApiError ? <ProblemPanel problem={inventory.error.problem} actionLabel="Inventaris vernieuwen" onAction={() => inventory.refetch()} /> : null}
      {syncId && !run.error ? (
        <p role="status" className="flex flex-wrap items-center gap-3 text-sm">
          Synchronisatie
          <StatusBadge tone={syncStatus === "succeeded" ? "success" : syncStatus === "failed" ? "danger" : syncStatus === "partiallySucceeded" ? "warning" : "neutral"}>
            {syncStatus ?? "Status ophalen…"}
          </StatusBadge>
          {syncFinished && syncStatus !== "succeeded" ? <Link className="text-brand hover:underline" href="/operations/jobs?sourceType=inventory">Uitvoering controleren</Link> : null}
        </p>
      ) : null}
      {data.diagnostics.map((message) => (
        <div key={message} className="flex gap-2 rounded-card border bg-surface-raised p-4 text-sm text-muted">
          <CircleAlert className="mt-0.5 shrink-0 text-brand" size={17} aria-hidden="true" />{message}
        </div>
      ))}

      <SummaryStrip label="Licentiesamenvatting" className="xl:grid-cols-5" items={[
        { label: "SKU's", value: data.skus.length, detail: `${data.assignments.length} toewijzingen`, icon: Layers3, tone: "brand" },
        { label: "Ingeschakeld", value: data.skus.length ? capacity.enabled : "—", detail: "Tenantbrede capaciteit", icon: CircleGauge, tone: "neutral" },
        { label: "Verbruikt", value: data.skus.length ? capacity.consumed : "—", detail: "Gebruikte licenties", icon: BadgeCheck, tone: "brand" },
        { label: "Beschikbaar", value: data.skus.length ? capacity.available : "—", detail: "Vrije licenties", icon: RefreshCw, tone: !data.skus.length ? "neutral" : capacity.available > 0 ? "success" : "warning" },
        { label: "Toewijzingsfouten", value: errors, detail: "Binnen de toewijzingen", icon: ShieldAlert, tone: errors ? "danger" : "neutral" },
      ]} />

      <section aria-label="Capaciteitsbeeld" className="grid gap-5 md:grid-cols-2">
        {data.skus.length ? (
          <CapacityBar label="Totale seatconsumptie" value={capacity.consumed} max={capacity.enabled} tone={capacity.available === 0 ? "warning" : "brand"} />
        ) : <p className="text-sm text-muted">Capaciteit onbekend. Er zijn geen SKU-gegevens ontvangen.</p>}
        <DistributionBar
          label="Assignmentbron"
          segments={[
            { label: "direct", value: directAssigned, tone: "brand" },
            { label: "groep", value: groupAssigned, tone: "success" },
            ...(otherAssigned ? [{ label: "overig", value: otherAssigned }] : []),
          ]}
        />
      </section>

      <Card>
        <CardHeader
          title="SKU-capaciteit"
          description={`${data.assignments.length} effectieve assignmentrecords; ${groupAssigned} groepsgeërfd.`}
        />
        <div className="flex flex-wrap items-center justify-between gap-3 px-4 py-2 text-sm">
          <label className="flex flex-wrap items-center gap-2">SKU-filter
            <select className="h-9 rounded-control border bg-surface px-2" value={skuFilter} onChange={(event) => setSkuFilter(event.target.value)}>
              <option value="all">Alle SKU’s</option>
              <option value="full">Geen vrije licenties</option>
              <option value="errors">Met toewijzingsfouten</option>
            </select>
          </label>
          <span role="status" className="tabular-nums text-muted">{visibleSkus.length} van {data.skus.length} SKU’s</span>
        </div>
        <DataTableContainer className="rounded-none border-x-0 border-b-0 shadow-none">
          <DataTable caption="Capaciteit per SKU" className="min-w-[760px]">
            <DataTableHead>
              <DataTableRow>
                <DataTableHeaderCell>SKU</DataTableHeaderCell>
                <DataTableHeaderCell>Status</DataTableHeaderCell>
                <DataTableHeaderCell>Capaciteit</DataTableHeaderCell>
                <DataTableHeaderCell>Beschikbaar</DataTableHeaderCell>
                <DataTableHeaderCell>Serviceplannen</DataTableHeaderCell>
                <DataTableHeaderCell>Actualiteit</DataTableHeaderCell>
              </DataTableRow>
            </DataTableHead>
            <tbody className="divide-y">
              {visibleSkus.length === 0 ? (
                <DataTableRow><DataTableCell colSpan={6}>
                  {data.skus.length ? <button className="text-brand hover:underline" type="button" onClick={() => setSkuFilter("all")}>Geen resultaat. Wis het SKU-filter</button> : "Geen SKU’s in deze inventaris."}
                </DataTableCell></DataTableRow>
              ) : null}
              {visibleSkus.map((sku) => (
                <DataTableRow key={sku.skuId}>
                  <DataTableCell className="max-w-52 [overflow-wrap:anywhere]">
                    <details>
                      <summary className="cursor-pointer font-medium text-brand">{sku.skuPartNumber}</summary>
                      <p className="mt-1 font-mono text-xs text-muted">{sku.skuId}</p>
                      <p className="mt-1 text-xs text-muted">{sku.freshness.source}{sku.freshness.collectedAt ? ` · ${new Date(sku.freshness.collectedAt).toLocaleString("nl-BE")}` : ""}</p>
                    </details>
                    {affectedSkus.has(sku.skuId) ? <span className="text-xs text-danger">Toewijzingsfout</span> : null}
                  </DataTableCell>
                  <DataTableCell><StatusBadge tone={sku.capabilityStatus === "Enabled" ? "success" : "attention"}>{sku.capabilityStatus}</StatusBadge></DataTableCell>
                  <DataTableCell><CapacityBar label={`${sku.skuPartNumber} capaciteit`} value={sku.consumedUnits} max={sku.enabledUnits} tone={sku.availableUnits === 0 ? "warning" : "brand"} /></DataTableCell>
                  <DataTableCell><span className={sku.availableUnits === 0 ? "font-semibold text-danger" : "font-semibold text-success"}>{sku.availableUnits}</span></DataTableCell>
                  <DataTableCell className="max-w-52 [overflow-wrap:anywhere]">
                    {sku.servicePlans.length ? (
                      <details>
                        <summary className="cursor-pointer text-brand">{sku.servicePlans.length} plannen</summary>
                        <ul className="divide-y text-xs">{sku.servicePlans.map((plan) =>
                          <li key={plan.servicePlanId} className="py-2">{plan.servicePlanName} · {plan.provisioningStatus}</li>
                        )}</ul>
                      </details>
                    ) : "Geen"}
                  </DataTableCell>
                  <DataTableCell><StatusBadge tone={sku.freshness.state === "recent" ? "success" : "attention"}>{sku.freshness.state}</StatusBadge></DataTableCell>
                </DataTableRow>
              ))}
            </tbody>
          </DataTable>
        </DataTableContainer>
      </Card>

      <Card>
        <CardHeader title="Capabilitydiagnose" description="Toegang tot de inventaris en het recht om licenties te wijzigen." />
        <CardContent className="grid gap-4 text-sm md:grid-cols-2">
          <CapabilityLine label="Inventory lezen" capability={data.readCapability} />
          <CapabilityLine label="Direct toewijzen of verwijderen" capability={data.writeCapability} />
        </CardContent>
      </Card>
    </div>
  );
}

function CapabilityLine({ label, capability }: { label: string; capability?: LicenseInventory["readCapability"] }) {
  return <CapabilityNotice availability={capability?.availability ?? "unavailable"} reason={capability?.explanation ?? "Capabilitybewijs ontbreekt."}><p className="text-xs font-semibold">{label}</p>{capability?.reasonCode ? <p className="mt-1 font-mono text-xs text-muted">{capability.reasonCode}</p> : null}</CapabilityNotice>;
}
