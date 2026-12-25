"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowLeft, CircleAlert, Group, UserRound } from "lucide-react";
import Link from "next/link";
import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { ContextInspector, InspectorLayout } from "@/components/ui/context-inspector";
import { ObjectHeader } from "@/components/ui/object-header";
import { ObjectTabs } from "@/components/ui/object-tabs";
import { managedObjectPresentation } from "@/lib/managed-object-navigation";
import { RelationshipTree } from "@/components/ui/relationship-tree";
import { StatusBadge } from "@/components/ui/status-badge";
import { Timeline } from "@/components/ui/timeline";
import { DisableUserAction } from "@/features/actions/disable-user-action";
import { IdentityActionPanel } from "@/features/identity/identity-action-panel";
import { ObjectFindingPanel } from "@/features/governance/object-finding-panel";
import { UserLicensePanel } from "@/features/licensing/user-license-panel";
import { ApiError, apiFetch, type IdentityObjectDetail, type SessionContext } from "@/lib/api/client";
import { PanelLoading } from "@/components/ui/loading-indicators";

interface IdentityObjectDetailProps {
  id: string;
}

const tabs = ["overview", "access", "licenses", "configuration", "relationships", "activity", "findings", "changes", "notes"] as const;
type Tab = typeof tabs[number];

const tabLabels: Record<Tab, string> = {
  overview: "Overzicht",
  access: "Toegang",
  licenses: "Licenties",
  configuration: "Configuratie",
  relationships: "Relaties",
  activity: "Activiteit",
  findings: "Findings",
  changes: "Wijzigingen",
  notes: "Notities",
};

export function IdentityObjectDetailView({ id }: IdentityObjectDetailProps) {
  const pathname = usePathname();
  const router = useRouter();
  const searchParams = useSearchParams();
  const activeTab = tabs.includes(searchParams.get("tab") as Tab) ? searchParams.get("tab") as Tab : "overview";
  const detail = useQuery({
    queryKey: ["identity-object", id],
    queryFn: () => apiFetch<IdentityObjectDetail>(`/api/v1/identity/objects/${id}`),
  });
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  if (detail.error instanceof ApiError) return <ProblemPanel problem={detail.error.problem} actionLabel="Opnieuw proberen" onAction={() => detail.refetch()} />;
  if (!detail.data) return <PanelLoading label="Identityobject laden…" />;

  const data = detail.data;
  const object = data.object;
  const isGroup = object.objectType === "identity.group";
  const returnTo = safeReturnTo(searchParams.get("returnTo"), isGroup ? "/people/groups" : "/people/users");
  const partialCoverage = Object.values(data.relationCoverage).some((value) => value === "partial" || value === "unknown")
    || data.relationships.some((relationship) => relationship.coverage === "partial" || relationship.coverage === "unknown");
  const contextWarnings = [...(object.warnings ?? []), ...(partialCoverage ? ["Relaties hebben gedeeltelijke of onbekende dekking. Ontbrekende relaties worden niet als afwezig geïnterpreteerd."] : [])];

  function selectTab(tab: Tab) {
    const next = new URLSearchParams(searchParams.toString());
    next.set("tab", tab);
    router.replace(`${pathname}?${next.toString()}`, { scroll: false });
  }

  return (
    <div className="space-y-6">
      <Link href={returnTo} className="inline-flex items-center gap-2 text-sm font-medium text-brand hover:underline"><ArrowLeft size={16} aria-hidden="true" />Terug naar lijst</Link>
      <ObjectHeader
        title={object.displayName}
        subtitle={`${isGroup ? "Groep" : "Gebruiker"} · ${object.canonicalName ?? "Geen canonieke naam"}`}
        technicalId={object.externalId}
        icon={isGroup ? Group : UserRound}
        badges={<>
          <StatusBadge system="health" tone={object.status === "active" ? "success" : object.status === "deleted" ? "danger" : "attention"}>{object.status}</StatusBadge>
          <StatusBadge system="source" tone="neutral">{sourceLabel(object.sourceOfAuthority ?? "unknown")}</StatusBadge>
          <StatusBadge system="freshness" tone={["live", "recent"].includes(object.freshness.state) ? "success" : "attention"}>{object.freshness.state}</StatusBadge>
          <StatusBadge system="capability" tone="neutral">Directoryprovider</StatusBadge>
        </>}
        actions={<div className="rounded-control border bg-surface-raised px-3 py-2 text-xs text-muted"><span className="font-semibold text-ink">Verzameld</span> {object.freshness.collectedAt ? new Date(object.freshness.collectedAt).toLocaleString("nl-BE") : "onbekend"}</div>}
      />

      {contextWarnings.length ? <div className="flex gap-3 rounded-card border border-warning/40 bg-warning-soft/60 p-4 text-sm"><CircleAlert className="mt-0.5 shrink-0 text-warning" size={18} aria-hidden="true" /><div><p className="font-semibold text-warning">Context vraagt aandacht</p><ul className="mt-1 space-y-1 text-muted">{contextWarnings.map((warning) => <li key={warning}>{warning}</li>)}</ul></div></div> : null}

      <ObjectTabs
        label="Objectonderdelen"
        mode="tabs"
        activeTab={activeTab}
        onChange={(tab) => selectTab(tab as Tab)}
        tabs={tabs.filter((tab) => tab !== "licenses" || !isGroup).map((tab) => ({ id: tab, label: tabLabels[tab] }))}
      />

      <section role="tabpanel" aria-label={tabLabels[activeTab]}>
        {activeTab === "overview" ? <OverviewTab demo={session.data?.demo ?? false} detail={data} /> : null}
        {activeTab === "access" ? <AccessTab detail={data} /> : null}
        {activeTab === "licenses" && !isGroup ? <UserLicensePanel userId={object.id} /> : null}
        {activeTab === "configuration" ? <ConfigurationTab detail={data} /> : null}
        {activeTab === "relationships" ? <RelationshipsTab detail={data} /> : null}
        {activeTab === "activity" ? <ActivityTab detail={data} /> : null}
        {activeTab === "findings" ? <ObjectFindingPanel objectId={object.id} /> : null}
        {activeTab === "changes" ? <ChangesTab detail={data} /> : null}
        {activeTab === "notes" ? <EmptyTab title="Notities" message="Er zijn nog geen notities aan dit object gekoppeld." /> : null}
      </section>
    </div>
  );
}

function OverviewTab({ demo, detail }: { demo: boolean; detail: IdentityObjectDetail }) {
  const isUser = detail.object.objectType === "identity.user";
  const foundationActions = isUser ? detail.actions.filter((action) => action.code !== "ACT-USER-001") : detail.actions;
  return (
    <InspectorLayout
      inspector={<ContextInspector title={demo ? "Acties in de demo" : "Veilige acties"} description={demo ? "Bekijk hoe een actie veilig zou verlopen, zonder echte gegevens of diensten te wijzigen." : "Start met de meest gebruikte actie of kies een andere actie in hetzelfde beveiligde paneel."}>{demo ? <ol className="space-y-3 text-sm"><li className="rounded-control border bg-surface-raised p-3"><strong className="block">1. Actuele context</strong><span className="text-muted">Object, relaties en bescherming worden opnieuw gecontroleerd.</span></li><li className="rounded-control border bg-surface-raised p-3"><strong className="block">2. Impactpreview</strong><span className="text-muted">Gevolgen, waarschuwingen en verwachte validatie worden zichtbaar.</span></li><li className="rounded-control border bg-surface-raised p-3"><strong className="block">3. Controleerbaar bewijs</strong><span className="text-muted">Een echte sessie vereist bevestiging en schrijft daarna auditbewijs.</span></li></ol> : <div className="space-y-5">{isUser ? <DisableUserAction user={detail.object} /> : null}{foundationActions.length > 0 ? <IdentityActionPanel object={detail.object} actions={foundationActions} /> : null}</div>}</ContextInspector>}
    >
      <Card><CardHeader title="Kerngegevens" description="Gegevens uit de laatst opgehaalde inventaris." /><CardContent><PropertyGrid properties={detail.object.properties} /></CardContent></Card>
    </InspectorLayout>
  );
}

function AccessTab({ detail }: { detail: IdentityObjectDetail }) {
  const accessRelations = detail.relationships.filter((item) => ["MEMBER_OF", "HAS_MEMBER", "OWNED_BY", "MANAGED_BY"].includes(item.relationshipType));
  return <RelationshipTable title="Toegangsrelaties" relationships={accessRelations} />;
}

function ConfigurationTab({ detail }: { detail: IdentityObjectDetail }) {
  return <Card><CardHeader title="Configuratie" description="Goedgekeurde, genormaliseerde velden met zichtbare bron van waarheid." /><CardContent><PropertyGrid properties={detail.object.properties} /></CardContent></Card>;
}

function RelationshipsTab({ detail }: { detail: IdentityObjectDetail }) {
  const grouped = Object.entries(Object.groupBy(detail.relationships, (relationship) => relationship.relationshipType));
  return <div className="space-y-5"><RelationshipTree nodes={grouped.map(([type, relationships]) => ({ id: type, label: relationshipLabel(type), type, meta: `${relationships?.length ?? 0} relaties`, children: (relationships ?? []).map((relationship) => ({ id: relationship.id, href: managedObjectPresentation({ id: relationship.targetObjectId, objectType: relationship.targetObjectType }).href, label: relationship.targetDisplayName, type: `${relationship.targetObjectType} · ${relationship.projectionType}`, meta: relationship.coverage })) }))} /><RelationshipTable title="Alle relaties" relationships={detail.relationships} /></div>;
}

function ActivityTab({ detail }: { detail: IdentityObjectDetail }) {
  return <Card><CardHeader title="Activiteit" description="Gebeurtenissen voor dit object in de actieve tenant." /><CardContent>{detail.activity.length === 0 ? <p className="text-sm text-muted">Nog geen activiteit.</p> : <Timeline label="Objectactiviteit" items={detail.activity.map((event) => ({ id: event.id, title: event.summary, timestamp: new Date(event.occurredAt).toLocaleString("nl-BE"), description: event.eventType, tone: "brand" }))} />}</CardContent></Card>;
}

function ChangesTab({ detail }: { detail: IdentityObjectDetail }) {
  return <Card><CardHeader title="Wijzigingen" description="Per wijziging zie je het resultaat van de controle." /><CardContent>{detail.changes.length === 0 ? <p className="text-sm text-muted">Nog geen wijzigingen.</p> : <div className="space-y-3">{detail.changes.map((change) => <article key={change.id} className="rounded-control border bg-surface-raised p-4"><div className="flex items-center justify-between gap-3"><p className="font-medium">{change.actionCode}</p><StatusBadge tone={change.validationResult === "succeeded" ? "success" : "attention"}>{change.validationResult}</StatusBadge></div><p className="mt-2 text-xs text-muted">Correlation {change.correlationId}</p></article>)}</div>}</CardContent></Card>;
}

function EmptyTab({ title, message }: { title: string; message: string }) {
  return <Card><CardHeader title={title} /><CardContent><p className="text-sm text-muted">{message}</p></CardContent></Card>;
}

function RelationshipTable({ title, relationships }: { title: string; relationships: IdentityObjectDetail["relationships"] }) {
  return (
    <Card>
      <CardHeader title={title} description="Bekijk welke toegang rechtstreeks of via een andere relatie tot stand komt." />
      {relationships.length === 0 ? <CardContent><p className="text-sm text-muted">Geen bekende relaties binnen de huidige dekking.</p></CardContent> : <div className="overflow-x-auto"><table className="w-full min-w-[720px] text-left text-sm"><thead className="bg-surface-raised text-xs uppercase tracking-wide text-muted"><tr><th className="px-5 py-3">Relatie</th><th className="px-5 py-3">Doel</th><th className="px-5 py-3">Projectie</th><th className="px-5 py-3">Dekking</th></tr></thead><tbody className="divide-y">{relationships.map((relationship) => <tr key={relationship.id}><td className="px-5 py-4 font-medium">{relationshipLabel(relationship.relationshipType)}</td><td className="px-5 py-4"><Link className="text-brand hover:underline" href={managedObjectPresentation({ id: relationship.targetObjectId, objectType: relationship.targetObjectType }).href}>{relationship.targetDisplayName}</Link><p className="mt-1 text-xs text-muted">{relationship.targetObjectType}</p></td><td className="px-5 py-4"><StatusBadge tone={relationship.projectionType === "direct" ? "success" : "neutral"}>{relationship.projectionType === "direct" ? "Direct" : "Transitief"}</StatusBadge></td><td className="px-5 py-4"><StatusBadge tone={relationship.coverage === "complete" ? "success" : "attention"}>{relationship.coverage}</StatusBadge>{relationship.coverageReason ? <p className="mt-1 text-xs text-muted">{coverageReasonLabel(relationship.coverageReason)}</p> : null}</td></tr>)}</tbody></table></div>}
    </Card>
  );
}

function PropertyGrid({ properties }: { properties: Record<string, unknown> }) {
  return <dl className="grid gap-x-8 gap-y-5 sm:grid-cols-2">{Object.entries(properties).map(([key, value]) => <div key={key}><dt className="text-xs font-medium uppercase tracking-wide text-muted">{propertyLabel(key)}</dt><dd className="mt-1 break-words text-sm">{valueText(value)}</dd></div>)}</dl>;
}

function valueText(value: unknown): string {
  if (typeof value === "boolean") return value ? "Ja" : "Nee";
  if (Array.isArray(value)) return value.length ? value.join(", ") : "Geen";
  if (value === null || value === undefined || value === "") return "—";
  return String(value);
}

function sourceLabel(source: string): string {
  return ({ cloud: "Cloud beheerd", hybridOnPremises: "Lokaal beheerd", external: "Extern", unknown: "Onbekend" } as Record<string, string>)[source] ?? source;
}

function propertyLabel(property: string): string {
  return ({ userPrincipalName: "Aanmeldnaam", usageLocation: "Gebruikslocatie", department: "Afdeling", jobTitle: "Functietitel", officeLocation: "Kantoor", userType: "Gebruikerstype", groupKind: "Groeptype", membershipType: "Lidmaatschapstype", mailEnabled: "E-mail ingeschakeld", securityEnabled: "Beveiliging ingeschakeld", readOnly: "Alleen-lezen" } as Record<string, string>)[property] ?? property;
}

function relationshipLabel(type: string): string {
  return ({ MEMBER_OF: "Lid van", HAS_MEMBER: "Heeft lid", OWNED_BY: "Eigenaar", MANAGED_BY: "Manager" } as Record<string, string>)[type] ?? type;
}

function coverageReasonLabel(reason: string): string {
  return reason === "servicePrincipalOwnerNotReturnedByV1" ? "Sommige technische eigenaars zijn niet beschikbaar via deze providerweergave." : reason;
}

function safeReturnTo(value: string | null, fallback: string): string {
  return value?.startsWith("/people/") || value?.startsWith("/search") ? value : fallback;
}
