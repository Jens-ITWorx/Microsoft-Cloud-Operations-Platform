"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { BadgeCheck, CircleAlert, CircleGauge, Layers3, RefreshCw, ShieldAlert, Upload } from "lucide-react";
import Link from "next/link";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { CapabilityNotice } from "@/components/ui/capability-notice";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { DataTable, DataTableCell, DataTableContainer, DataTableHead, DataTableHeaderCell, DataTableRow } from "@/components/ui/data-table";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import { CapacityBar, DistributionBar, ProgressRing } from "@/components/ui/visual-metrics";
import { ApiError, apiFetch, type LicenseInventory, type OperationReference, type SyncRun } from "@/lib/api/client";
import { useSessionAccess } from "@/lib/session/use-session-access";
import { PanelLoading } from "@/components/ui/loading-indicators";

export function LicensingFoundation() {
  const queryClient = useQueryClient();
  const { isDemo } = useSessionAccess();
  const inventory = useQuery({
    queryKey: ["licenses"],
    queryFn: () => apiFetch<LicenseInventory>("/api/v1/licenses"),
  });
  const sync = useMutation({
    mutationFn: () =>
      apiFetch<OperationReference>("/api/v1/sync-runs", {
        method: "POST",
        body: JSON.stringify({ provider: "graph", mode: "full", scope: "licenses" }),
      }),
    onSuccess: async (reference) => {
      for (let attempt = 0; attempt < 100; attempt += 1) {
        const run = await apiFetch<SyncRun>(`/api/v1/sync-runs/${reference.id}`);
        if (["succeeded", "partiallySucceeded", "failed", "cancelled"].includes(run.status)) break;
        await new Promise((resolve) => window.setTimeout(resolve, 150));
      }
      await queryClient.invalidateQueries({ queryKey: ["licenses"] });
    },
  });

  if (inventory.error instanceof ApiError) {
    return <ProblemPanel problem={inventory.error.problem} actionLabel="Opnieuw proberen" onAction={() => inventory.refetch()} />;
  }
  if (!inventory.data) return <PanelLoading label="Licentie-inventory laden…" />;

  const data = inventory.data;
  const capacity = data.skus.reduce(
    (total, sku) => ({
      enabled: total.enabled + sku.enabledUnits,
      consumed: total.consumed + sku.consumedUnits,
      available: total.available + sku.availableUnits,
    }),
    { enabled: 0, consumed: 0, available: 0 },
  );
  const errors = data.assignments.filter((item) => item.assignmentError || item.assignmentState.includes("Error")).length;
  const groupAssigned = data.assignments.filter((item) => item.source === "group").length;
  const consumedPercent = capacity.enabled > 0 ? (capacity.consumed / capacity.enabled) * 100 : 0;

  return (
    <div className="space-y-6">
      <PageHeader eyebrow="People & Access · Licensing" title="Licenties en serviceplannen" description="Tenantbrede capaciteit, directe en groepsgeërfde assignments en verklaarbare provisioningstates. Writes blijven achter live refresh, preview en bevestiging." actions={<>
          <Button variant="secondary" loading={sync.isPending} disabled={isDemo} onClick={() => sync.mutate()}>
            <RefreshCw size={16} aria-hidden="true" />Volledige sync
          </Button>
          {isDemo ? (
            <span aria-disabled="true" className="inline-flex h-10 cursor-not-allowed items-center justify-center gap-2 rounded-control bg-brand/45 px-4 text-sm font-semibold text-on-brand"><Upload size={16} aria-hidden="true" />Bulk importeren</span>
          ) : (
            <Link href="/licensing/bulk" className="inline-flex h-10 items-center justify-center gap-2 rounded-control bg-brand px-4 text-sm font-semibold text-on-brand hover:bg-brand-strong"><Upload size={16} aria-hidden="true" />Bulk importeren</Link>
          )}
      </>} />

      {isDemo ? <DemoReadOnlyNotice description="Capaciteit en fictieve assignments blijven volledig verkenbaar; synchronisatie en bulkimport zijn uitgeschakeld." /> : null}

      {sync.error instanceof ApiError ? <ProblemPanel problem={sync.error.problem} /> : null}
      {data.diagnostics.map((message) => (
        <div key={message} className="flex gap-2 rounded-card border bg-surface-raised p-4 text-sm text-muted">
          <CircleAlert className="mt-0.5 shrink-0 text-brand" size={17} aria-hidden="true" />{message}
        </div>
      ))}

      <SummaryStrip label="Licentiesamenvatting" className="xl:grid-cols-5" items={[
        { label: "SKU's", value: data.skus.length, detail: `${data.assignments.length} assignments`, icon: Layers3, tone: "brand" },
        { label: "Ingeschakeld", value: capacity.enabled, detail: "Tenantbrede capaciteit", icon: CircleGauge, tone: "neutral" },
        { label: "Verbruikt", value: capacity.consumed, detail: `${groupAssigned} groepsgeërfd`, icon: BadgeCheck, tone: "brand" },
        { label: "Beschikbaar", value: capacity.available, detail: "Vrije seats", icon: RefreshCw, tone: capacity.available ? "success" : "warning" },
        { label: "Assignmentfouten", value: errors, detail: "Provisioningdiagnostiek", icon: ShieldAlert, tone: errors ? "danger" : "success" },
      ]} />

      <Card>
        <CardHeader title="Capaciteitsbeeld" description="Visuele capaciteit uit Microsoft SKU-tellingen; geen voorspelling en geen automatische write." />
        <CardContent className="grid gap-6 lg:grid-cols-[minmax(220px,0.45fr)_minmax(0,1fr)]">
          <ProgressRing label="Tenantcapaciteit verbruikt" value={consumedPercent} tone={errors ? "warning" : "brand"} size="lg" detail={`${capacity.consumed} van ${capacity.enabled} seats zijn toegewezen; ${capacity.available} seats blijven beschikbaar.`} />
          <div className="space-y-4">
            <CapacityBar label="Totale seatconsumptie" value={capacity.consumed} max={capacity.enabled} tone={capacity.available === 0 ? "warning" : "brand"} detail="Gebaseerd op enabled/consumed units uit de SKU-inventory." />
            <DistributionBar
              label="Assignmentbron"
              segments={[
                { label: "direct", value: data.assignments.filter((item) => item.source === "direct").length, tone: "brand" },
                { label: "groep", value: groupAssigned, tone: "governance" },
                { label: "fout", value: errors, tone: "danger" },
              ]}
            />
          </div>
        </CardContent>
      </Card>

      <Card>
        <CardHeader
          title="Capabilitydiagnose"
          description="Geldige providerlogin en writebevoegdheid worden afzonderlijk beoordeeld."
        />
        <CardContent>
          <div className="grid gap-4 text-sm md:grid-cols-2">
            <CapabilityLine label="Inventory lezen" capability={data.readCapability} />
            <CapabilityLine label="Direct toewijzen of verwijderen" capability={data.writeCapability} />
          </div>
        </CardContent>
      </Card>

      <Card>
        <CardHeader
          title="SKU-capaciteit"
          description={`${data.assignments.length} effectieve assignmentrecords; ${groupAssigned} groepsgeërfd.`}
        />
        <DataTableContainer className="rounded-none border-x-0 border-b-0 shadow-none">
          <DataTable className="min-w-[900px]">
            <DataTableHead>
              <DataTableRow>
                <DataTableHeaderCell>SKU</DataTableHeaderCell>
                <DataTableHeaderCell>Status</DataTableHeaderCell>
                <DataTableHeaderCell>Capaciteit</DataTableHeaderCell>
                <DataTableHeaderCell>Beschikbaar</DataTableHeaderCell>
                <DataTableHeaderCell>Serviceplannen</DataTableHeaderCell>
                <DataTableHeaderCell>Freshness</DataTableHeaderCell>
              </DataTableRow>
            </DataTableHead>
            <tbody className="divide-y">
              {data.skus.map((sku) => (
                <DataTableRow key={sku.skuId}>
                  <DataTableCell><p className="font-medium">{sku.skuPartNumber}</p><p className="mt-1 font-mono text-xs text-muted">{sku.skuId}</p></DataTableCell>
                  <DataTableCell><StatusBadge tone={sku.capabilityStatus === "Enabled" ? "success" : "attention"}>{sku.capabilityStatus}</StatusBadge></DataTableCell>
                  <DataTableCell><CapacityBar label={`${sku.skuPartNumber} capaciteit`} value={sku.consumedUnits} max={sku.enabledUnits} tone={sku.availableUnits === 0 ? "warning" : "brand"} /></DataTableCell>
                  <DataTableCell><span className={sku.availableUnits === 0 ? "font-semibold text-danger" : "font-semibold text-success"}>{sku.availableUnits}</span></DataTableCell>
                  <DataTableCell>{sku.servicePlans.map((plan) => plan.servicePlanName).join(", ") || "Geen"}</DataTableCell>
                  <DataTableCell><StatusBadge tone={sku.freshness.state === "recent" ? "success" : "attention"}>{sku.freshness.state}</StatusBadge></DataTableCell>
                </DataTableRow>
              ))}
            </tbody>
          </DataTable>
        </DataTableContainer>
      </Card>
    </div>
  );
}

function CapabilityLine({ label, capability }: { label: string; capability?: LicenseInventory["readCapability"] }) {
  return <CapabilityNotice availability={capability?.availability ?? "unavailable"} reason={capability?.explanation ?? "Capabilitybewijs ontbreekt."}><p className="text-xs font-semibold">{label}</p>{capability?.reasonCode ? <p className="mt-1 font-mono text-xs text-muted">{capability.reasonCode}</p> : null}</CapabilityNotice>;
}
