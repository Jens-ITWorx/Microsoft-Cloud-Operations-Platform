"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowLeft, Copy, UserRound } from "lucide-react";
import Link from "next/link";
import { DisableUserAction } from "@/features/actions/disable-user-action";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { StatusBadge } from "@/components/ui/status-badge";
import { ApiError, apiFetch, type ManagedObjectDetail } from "@/lib/api/client";
import { PanelLoading } from "@/components/ui/loading-indicators";

function valueText(value: unknown): string {
  if (typeof value === "boolean") return value ? "Ja" : "Nee";
  if (value === null || value === undefined) return "—";
  return String(value);
}

export function UserDetail({ id }: { id: string }) {
  const user = useQuery({ queryKey: ["object", id], queryFn: () => apiFetch<ManagedObjectDetail>(`/api/v1/objects/${id}`) });
  if (user.error instanceof ApiError) return <ProblemPanel problem={user.error.problem} actionLabel="Opnieuw proberen" onAction={() => user.refetch()} />;
  if (!user.data) return <PanelLoading label="Gebruikersdetail laden…" />;
  const accountEnabled = user.data.properties.accountEnabled === true;
  return (
    <div className="space-y-6">
      <Link href="/search" className="inline-flex items-center gap-2 text-sm font-medium text-brand hover:underline"><ArrowLeft size={16} aria-hidden="true" />Terug naar zoeken</Link>
      <section className="flex flex-col gap-4 border-b pb-6 sm:flex-row sm:items-start sm:justify-between">
        <div className="flex gap-4">
          <span className="grid size-12 shrink-0 place-items-center rounded-card bg-surface-raised text-brand"><UserRound aria-hidden="true" /></span>
          <div><p className="text-sm text-muted">Microsoft Entra-gebruiker · {user.data.sourceOfAuthority}</p><h1 className="mt-1 text-3xl font-semibold tracking-tight">{user.data.displayName}</h1><p className="mt-2 text-muted">{user.data.canonicalName}</p></div>
        </div>
        <div className="flex gap-2"><StatusBadge tone={accountEnabled ? "success" : "attention"}>{accountEnabled ? "Aanmelding toegestaan" : "Aanmelding geblokkeerd"}</StatusBadge><StatusBadge tone={["live", "recent"].includes(user.data.freshness.state) ? "success" : "attention"}>{user.data.freshness.state}</StatusBadge></div>
      </section>
      {user.data.warnings?.map((warning) => <div key={warning} className="rounded-card border border-warning bg-warning-soft p-4 text-sm text-warning">{warning}</div>)}
      <div className="grid gap-6 xl:grid-cols-[minmax(0,1fr)_minmax(360px,0.8fr)]">
        <Card>
          <CardHeader title="Eigenschappen" description="Inventorywaarden na de laatst bekende mockprovidersync." />
          <CardContent>
            <dl className="grid gap-x-8 gap-y-5 sm:grid-cols-2">
              {Object.entries(user.data.properties).map(([key, value]) => <div key={key}><dt className="text-xs font-medium uppercase tracking-wide text-muted">{key}</dt><dd className="mt-1 break-words text-sm">{valueText(value)}</dd></div>)}
              <div><dt className="text-xs font-medium uppercase tracking-wide text-muted">Object-ID</dt><dd className="mt-1 flex items-center gap-2 break-all font-mono text-xs">{user.data.id}<button aria-label="Kopieer object-ID" onClick={() => navigator.clipboard.writeText(user.data.id)} className="text-brand"><Copy size={14} aria-hidden="true" /></button></dd></div>
            </dl>
          </CardContent>
        </Card>
        <DisableUserAction user={user.data} />
      </div>
    </div>
  );
}
