"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowLeft, CircleAlert, Mail } from "lucide-react";
import Link from "next/link";
import { useSearchParams } from "next/navigation";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { StatusBadge } from "@/components/ui/status-badge";
import { MailboxActionPanel } from "@/features/mailboxes/mailbox-action-panel";
import { ApiError, apiFetch, type MailboxDetail } from "@/lib/api/client";
import { PanelLoading } from "@/components/ui/loading-indicators";

interface MailboxDetailViewProps {
  id: string;
}

export function MailboxDetailView({ id }: MailboxDetailViewProps) {
  const searchParams = useSearchParams();
  const detail = useQuery({
    queryKey: ["mailbox", id],
    queryFn: () => apiFetch<MailboxDetail>(`/api/v1/mailboxes/${id}`),
  });
  if (detail.error instanceof ApiError) return <ProblemPanel problem={detail.error.problem} actionLabel="Opnieuw proberen" onAction={() => detail.refetch()} />;
  if (!detail.data) return <PanelLoading label="Mailbox laden…" />;

  const data = detail.data;
  const mailbox = data.mailbox;
  return (
    <div className="space-y-6">
      <Link href={safeReturnTo(searchParams.get("returnTo"))} className="inline-flex items-center gap-2 text-sm font-medium text-brand hover:underline"><ArrowLeft size={16} aria-hidden="true" />Terug naar mailboxlijst</Link>
      <header className="space-y-4 border-b pb-6">
        <div className="flex flex-col gap-4 sm:flex-row sm:items-start sm:justify-between">
          <div className="flex gap-4">
            <span className="grid size-12 shrink-0 place-items-center rounded-card bg-surface-raised text-brand"><Mail aria-hidden="true" /></span>
            <div><p className="text-sm text-muted">{mailbox.mailboxType} · Exchange Online</p><h1 className="mt-1 text-3xl font-semibold tracking-tight">{mailbox.displayName}</h1><p className="mt-2 text-muted">{mailbox.primarySmtpAddress}</p></div>
          </div>
          <div className="flex flex-wrap gap-2">
            <StatusBadge tone={mailbox.externalForwardingEnabled ? "danger" : "success"}>{mailbox.externalForwardingEnabled ? "Externe forwarding" : "Geen externe forwarding"}</StatusBadge>
            <StatusBadge tone={["live", "recent"].includes(mailbox.freshness.state) ? "success" : "attention"}>{mailbox.freshness.state}</StatusBadge>
          </div>
        </div>
      </header>

      {data.warnings.map((warning) => <div key={warning} className="flex gap-2 rounded-card border border-warning bg-warning-soft p-4 text-sm text-warning"><CircleAlert className="mt-0.5 shrink-0" size={17} aria-hidden="true" />{warning}</div>)}

      <div className="grid gap-6 xl:grid-cols-[minmax(0,1.35fr)_minmax(380px,0.75fr)]">
        <div className="space-y-6">
          <Card><CardHeader title="Adressen" description="Primary SMTP is afzonderlijk beschermd; aliassen zijn expliciet beheerbaar." /><CardContent><dl className="grid gap-4 sm:grid-cols-2"><Property label="Primary SMTP" value={mailbox.primarySmtpAddress} /><Property label="Aliassen" value={data.aliases.length ? data.aliases.join(", ") : "Geen"} /></dl></CardContent></Card>
          <div className="grid gap-6 md:grid-cols-2">
            <Card><CardHeader title="Quota en gebruik" /><CardContent><PropertyList values={{ "Gebruikt": formatBytes(numberValue(data.quota.totalItemSizeBytes)), "Verzendlimiet": formatBytes(numberValue(data.quota.prohibitSendQuotaBytes)), "Percentage": percentageValue(data.quota.percentageUsed) }} /></CardContent></Card>
            <Card><CardHeader title="Archief en holds" /><CardContent><PropertyList values={{ "Archiefstatus": textValue(data.archive.status), "Archiefgebruik": formatBytes(numberValue(data.archive.totalItemSizeBytes)), "Litigation hold": yesNo(data.archive.litigationHoldEnabled), "In-place holds": textValue(data.archive.inPlaceHoldsCount), "Retention hold": yesNo(data.archive.retentionHoldEnabled) }} /></CardContent></Card>
          </div>
          <div className="grid gap-6 md:grid-cols-2">
            <Card><CardHeader title="Forwarding" /><CardContent><PropertyList values={{ "Ingeschakeld": yesNo(data.forwarding.enabled), "Extern": yesNo(data.forwarding.external), "Mailboxdoel": textValue(data.forwarding.forwardingAddress), "SMTP-doel": textValue(data.forwarding.forwardingSmtpAddress), "Ook bezorgen": yesNo(data.forwarding.deliverToMailboxAndForward) }} /></CardContent></Card>
            <Card><CardHeader title="Automatisch antwoord" description="Alleen samenvatting; berichtteksten worden niet opgeslagen of aan de browser geleverd." /><CardContent><PropertyList values={{ "Status": textValue(data.automaticReply.state), "Doelgroep": textValue(data.automaticReply.audience), "Interne tekst aanwezig": yesNo(data.automaticReply.hasInternalMessage), "Externe tekst aanwezig": yesNo(data.automaticReply.hasExternalMessage), "Inhoud opgeslagen": yesNo(data.automaticReply.messageContentStored) }} /></CardContent></Card>
          </div>
          <Card>
            <CardHeader title="Delegaties" description="Full Access, Send As en Send on Behalf blijven distinct; directe en groepsprojecties worden apart getoond." />
            {data.delegations.length === 0 ? <CardContent><p className="text-sm text-muted">Geen bekende delegaties.</p></CardContent> : <div className="overflow-x-auto"><table className="w-full min-w-[700px] text-left text-sm"><thead className="bg-surface-raised text-xs uppercase tracking-wide text-muted"><tr><th className="px-5 py-3">Recht</th><th className="px-5 py-3">Trustee</th><th className="px-5 py-3">Projectie</th><th className="px-5 py-3">Freshness</th></tr></thead><tbody className="divide-y">{data.delegations.map((item) => <tr key={item.relationshipId}><td className="px-5 py-4 font-medium">{item.permissionType}</td><td className="px-5 py-4"><p>{item.trusteeDisplayName}</p><p className="mt-1 text-xs text-muted">{item.trusteeObjectType}</p></td><td className="px-5 py-4"><StatusBadge tone={item.projectionType === "direct" ? "success" : "neutral"}>{item.projectionType}</StatusBadge></td><td className="px-5 py-4">{item.freshness.state}</td></tr>)}</tbody></table></div>}
          </Card>
        </div>
        <MailboxActionPanel detail={data} />
      </div>
    </div>
  );
}

function PropertyList({ values }: { values: Record<string, string> }) {
  return <dl className="space-y-3">{Object.entries(values).map(([label, value]) => <Property key={label} label={label} value={value} />)}</dl>;
}

function Property({ label, value }: { label: string; value: string }) {
  return <div><dt className="text-xs font-medium uppercase tracking-wide text-muted">{label}</dt><dd className="mt-1 break-words text-sm">{value}</dd></div>;
}

function numberValue(value: unknown): number | null {
  return typeof value === "number" ? value : null;
}

function percentageValue(value: unknown): string {
  return typeof value === "number" ? `${new Intl.NumberFormat("nl-BE", { maximumFractionDigits: 1 }).format(value)}%` : "Onbekend";
}

function textValue(value: unknown): string {
  return value === null || value === undefined || value === "" ? "—" : String(value);
}

function yesNo(value: unknown): string {
  return value === true ? "Ja" : value === false ? "Nee" : "Onbekend";
}

function formatBytes(value: number | null): string {
  if (value === null) return "Onbekend";
  return new Intl.NumberFormat("nl-BE", { style: "unit", unit: "gigabyte", maximumFractionDigits: 1 }).format(value / 1_073_741_824);
}

function safeReturnTo(value: string | null): string {
  return value?.startsWith("/mailboxes") ? value : "/mailboxes";
}
