"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowLeft, Database, ExternalLink } from "lucide-react";
import Link from "next/link";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { PageHeader } from "@/components/ui/page-header";
import { PropertyGrid } from "@/components/ui/property-grid";
import { StatePanel } from "@/components/ui/state-panel";
import { StatusBadge } from "@/components/ui/status-badge";
import { ApiError, apiFetch, type ManagedObjectDetail } from "@/lib/api/client";
import { managedObjectPresentation } from "@/lib/managed-object-navigation";

function formatProperty(value: unknown): string {
  if (value === null || value === undefined || value === "") return "—";
  if (typeof value === "string") return value;
  if (typeof value === "number" || typeof value === "boolean") return String(value);
  try {
    return JSON.stringify(value);
  } catch {
    return "Niet weer te geven";
  }
}

export function GenericObjectDetail({ id }: { id: string }) {
  const detail = useQuery({
    queryKey: ["generic-object", id],
    queryFn: () => apiFetch<ManagedObjectDetail>(`/api/v1/objects/${id}`),
  });

  if (detail.isLoading) return <StatePanel kind="loading" title="Object laden" description="De actuele, toegankelijke tenantprojectie wordt opgehaald." />;
  if (detail.error instanceof ApiError) return <ProblemPanel problem={detail.error.problem} actionLabel="Opnieuw proberen" onAction={() => void detail.refetch()} />;
  if (!detail.data) return <StatePanel kind="empty" title="Geen objectgegevens" description="Dit object is niet beschikbaar in de actieve tenantcontext." />;

  const object = detail.data;
  const presentation = managedObjectPresentation(object);
  const properties = Object.entries(object.properties).sort(([left], [right]) => left.localeCompare(right, "nl-BE"));

  return (
    <div className="space-y-6">
      <Link href="/search" className="inline-flex items-center gap-2 text-sm font-medium text-brand hover:underline"><ArrowLeft size={16} aria-hidden="true" />Terug naar zoeken</Link>
      <PageHeader
        eyebrow={`${presentation.domain} · ${presentation.typeLabel}`}
        title={object.displayName}
        description="Geautoriseerde generieke inventorydetail. Domeinspecifieke bewerkingen blijven uitsluitend beschikbaar in hun eigen gecontroleerde scherm."
        metadata={<><StatusBadge tone={object.status === "active" ? "success" : "attention"}>{object.status}</StatusBadge><span>{object.sourceOfAuthority}</span><span>{object.freshness.state}</span></>}
        actions={presentation.href !== `/search/${object.id}` ? <Link className="inline-flex h-10 items-center gap-2 rounded-control border bg-surface px-4 text-sm font-semibold hover:bg-surface-raised" href={presentation.href}>Open domeinscherm <ExternalLink size={15} aria-hidden="true" /></Link> : undefined}
      />
      {object.warnings?.length ? <StatePanel kind="partial" title="Context vraagt aandacht" description={object.warnings.join(" ")} compact /> : null}
      <Card>
        <CardHeader icon={<Database aria-hidden="true" />} title="Objectidentiteit" description="Bronidentifiers en tenantgescopeerde projectiestatus." />
        <CardContent>
          <PropertyGrid items={[
            { label: "Type", value: presentation.typeLabel },
            { label: "Domein", value: presentation.domain },
            { label: "Externe ID", value: object.externalId, technical: true },
            { label: "Canonieke naam", value: object.canonicalName ?? "—" },
            { label: "Risico", value: object.risk ?? "Niet geclassificeerd" },
            { label: "Health", value: object.health ?? "Onbekend" },
            { label: "Verzameld", value: object.freshness.collectedAt ? new Date(object.freshness.collectedAt).toLocaleString("nl-BE") : "Onbekend" },
            { label: "Geldig tot", value: object.freshness.freshUntil ? new Date(object.freshness.freshUntil).toLocaleString("nl-BE") : "Onbekend" },
          ]} />
        </CardContent>
      </Card>
      <Card>
        <CardHeader title="Toegankelijke eigenschappen" description="Alleen velden die de backend voor uw actuele objecttype, rol en tenantgrant heeft vrijgegeven." />
        <CardContent>
          {properties.length ? <PropertyGrid items={properties.map(([key, value]) => ({ label: key, value: formatProperty(value), technical: typeof value === "object" }))} /> : <p className="text-sm text-muted">Geen aanvullende eigenschappen beschikbaar.</p>}
        </CardContent>
      </Card>
    </div>
  );
}
