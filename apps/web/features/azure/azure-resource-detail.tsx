"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowLeft, CircleAlert, CloudCog } from "lucide-react";
import Link from "next/link";
import { useSearchParams } from "next/navigation";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { StatusBadge } from "@/components/ui/status-badge";
import { AzureVmActionPanel } from "@/features/azure/azure-vm-action-panel";
import { ApiError, apiFetch, type AzureResourceDetail } from "@/lib/api/client";
import { PanelLoading } from "@/components/ui/loading-indicators";

interface AzureResourceDetailViewProps {
  id: string;
}

export function AzureResourceDetailView({ id }: AzureResourceDetailViewProps) {
  const searchParams = useSearchParams();
  const detail = useQuery({
    queryKey: ["azure-resource", id],
    queryFn: () => apiFetch<AzureResourceDetail>(`/api/v1/azure/resources/${id}`),
  });
  if (detail.error instanceof ApiError) return <ProblemPanel problem={detail.error.problem} actionLabel="Opnieuw proberen" onAction={() => detail.refetch()} />;
  if (!detail.data) return <PanelLoading label="Azure-resource laden…" />;

  const data = detail.data;
  const resource = data.resource;
  const isVirtualMachine = resource.objectType === "azure.virtualMachine";
  return (
    <div className="space-y-6">
      <Link href={safeReturnTo(searchParams.get("returnTo"))} className="inline-flex items-center gap-2 text-sm font-medium text-brand hover:underline"><ArrowLeft size={16} aria-hidden="true" />Terug naar Azure-resources</Link>
      <header className="space-y-4 border-b pb-6">
        <div className="flex flex-col gap-4 sm:flex-row sm:items-start sm:justify-between">
          <div className="flex gap-4">
            <span className="grid size-12 shrink-0 place-items-center rounded-card bg-surface-raised text-brand"><CloudCog aria-hidden="true" /></span>
            <div>
              <p className="text-sm text-muted">{resource.resourceType} · {resource.subscriptionDisplayName}</p>
              <h1 className="mt-1 text-3xl font-semibold tracking-tight">{resource.displayName}</h1>
              <p className="mt-2 break-all font-mono text-xs text-muted">{resource.externalId}</p>
            </div>
          </div>
          <div className="flex flex-wrap gap-2">
            <StatusBadge tone={environmentTone(resource.environment)}>{environmentLabel(resource.environment)}</StatusBadge>
            <StatusBadge tone={resource.freshness.state === "recent" ? "success" : "attention"}>{resource.freshness.state}</StatusBadge>
            {isVirtualMachine ? <StatusBadge tone={resource.powerState === "running" ? "success" : "neutral"}>{resource.powerState}</StatusBadge> : null}
          </div>
        </div>
      </header>

      {data.warnings.map((warning) => <div key={warning} className="flex gap-2 rounded-card border border-warning bg-warning-soft p-4 text-sm text-warning"><CircleAlert className="mt-0.5 shrink-0" size={17} aria-hidden="true" />{warning}</div>)}

      <div className={isVirtualMachine ? "grid gap-6 xl:grid-cols-[minmax(0,1.35fr)_minmax(380px,0.75fr)]" : "space-y-6"}>
        <div className="space-y-6">
          <Card>
            <CardHeader title="Azure-context" description="De subscription en het ARM resource-id worden server-side samen gevalideerd." />
            <CardContent>
              <dl className="grid gap-4 sm:grid-cols-2">
                <Property label="Subscription" value={`${resource.subscriptionDisplayName} (${resource.subscriptionId})`} />
                <Property label="Resourcegroep" value={resource.resourceGroup || "subscriptionniveau"} />
                <Property label="Locatie" value={resource.location} />
                <Property label="Provisioning" value={resource.provisioningState} />
                <Property label="Power state" value={resource.powerState} />
                <Property label="Fresh until" value={formatDate(resource.freshness.freshUntil)} />
              </dl>
            </CardContent>
          </Card>
          <Card>
            <CardHeader title="Tags" description="Omgevingsclassificatie blijft expliciet zichtbaar; onbekend wordt conservatief behandeld." />
            <CardContent>
              {Object.keys(resource.tags).length === 0 ? <p className="text-sm text-muted">Geen tags aanwezig.</p> : (
                <dl className="grid gap-4 sm:grid-cols-2">
                  {Object.entries(resource.tags).map(([key, value]) => <Property key={key} label={key} value={value} />)}
                </dl>
              )}
            </CardContent>
          </Card>
          <Card>
            <CardHeader title="Afhankelijkheden en scope" description="Relaties zijn inventorybewijs; onvolledige of lege dekking wordt nooit als veilige isolatie beschouwd." />
            {data.relationships.length === 0 ? <CardContent><p className="text-sm text-muted">Geen betrouwbare relaties bekend.</p></CardContent> : (
              <div className="overflow-x-auto">
                <table className="w-full min-w-[760px] text-left text-sm">
                  <thead className="bg-surface-raised text-xs uppercase tracking-wide text-muted"><tr><th className="px-5 py-3">Relatie</th><th className="px-5 py-3">Doel</th><th className="px-5 py-3">Type</th><th className="px-5 py-3">Dekking</th></tr></thead>
                  <tbody className="divide-y">
                    {data.relationships.map((relationship) => (
                      <tr key={relationship.relationshipId}>
                        <td className="px-5 py-4 font-medium">{relationship.relationshipType}</td>
                        <td className="px-5 py-4"><p>{relationship.targetDisplayName}</p><p className="mt-1 max-w-md truncate font-mono text-xs text-muted">{relationship.targetExternalId}</p></td>
                        <td className="px-5 py-4">{relationship.targetObjectType}</td>
                        <td className="px-5 py-4"><StatusBadge tone={relationship.coverage === "complete" ? "success" : "attention"}>{relationship.coverage}</StatusBadge>{relationship.coverageReason ? <p className="mt-1 text-xs text-muted">{relationship.coverageReason}</p> : null}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </Card>
        </div>
        {isVirtualMachine ? <AzureVmActionPanel detail={data} /> : null}
      </div>
    </div>
  );
}

function Property({ label, value }: { label: string; value: string }) {
  return <div><dt className="text-xs font-medium uppercase tracking-wide text-muted">{label}</dt><dd className="mt-1 break-words text-sm">{value || "—"}</dd></div>;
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

function safeReturnTo(value: string | null): string {
  return value?.startsWith("/azure") ? value : "/azure";
}
