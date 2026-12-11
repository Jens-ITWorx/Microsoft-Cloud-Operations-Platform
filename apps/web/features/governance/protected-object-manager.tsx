"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { LockKeyhole, Plus, Search, Trash2 } from "lucide-react";
import { FormEvent, useMemo, useState } from "react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { CapabilityNotice } from "@/components/ui/capability-notice";
import { StatusBadge } from "@/components/ui/status-badge";
import {
  ApiError,
  apiFetch,
  type ObjectCollection,
  type ProtectedObject,
  type ProtectedObjectCreate,
  type SessionContext,
} from "@/lib/api/client";
import { InlineLoading } from "@/components/ui/loading-indicators";

const actionChoices = [
  ["ACT-USER-001", "Gebruiker blokkeren"],
  ["ACT-USER-003", "Sessies intrekken"],
  ["ACT-GROUP-002", "Groepslid verwijderen"],
  ["ACT-LIC-002", "Licentie verwijderen"],
  ["ACT-MBX-011", "Mailboxforwarding wijzigen"],
  ["ACT-AZVM-002", "VM dealloceren"],
  ["ACT-AZVM-003", "VM herstarten"],
] as const;

export function ProtectedObjectManager() {
  const queryClient = useQueryClient();
  const [objectId, setObjectId] = useState("");
  const [objectQuery, setObjectQuery] = useState("");
  const [selectedObjectLabel, setSelectedObjectLabel] = useState("");
  const [protectionLevel, setProtectionLevel] = useState<ProtectedObjectCreate["protectionLevel"]>("blockWrite");
  const [reason, setReason] = useState("");
  const [blockedActions, setBlockedActions] = useState<string[]>(["ACT-USER-001", "ACT-USER-003"]);
  const [removeReason, setRemoveReason] = useState("Bescherming gecontroleerd vervangen");
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const isDemo = session.data?.demo === true;
  const rules = useQuery({
    queryKey: ["protected-objects"],
    queryFn: () => apiFetch<ProtectedObject[]>("/api/v1/protected-objects"),
  });
  const objects = useQuery({
    queryKey: ["protected-object-targets", objectQuery.trim()],
    queryFn: () => apiFetch<ObjectCollection>(`/api/v1/search?q=${encodeURIComponent(objectQuery.trim())}&pageSize=20`),
    enabled: objectQuery.trim().length >= 2,
  });
  const protectedIds = useMemo(
    () => new Set(rules.data?.map((item) => item.objectId) ?? []),
    [rules.data],
  );
  const candidates = objects.data?.items.filter((item) => !protectedIds.has(item.id)) ?? [];
  const create = useMutation({
    mutationFn: (request: ProtectedObjectCreate) =>
      apiFetch<ProtectedObject>("/api/v1/protected-objects", {
        method: "POST",
        body: JSON.stringify(request),
      }),
    onSuccess: async () => {
      setObjectId("");
      setObjectQuery("");
      setSelectedObjectLabel("");
      setReason("");
      await queryClient.invalidateQueries({ queryKey: ["protected-objects"] });
    },
  });
  const remove = useMutation({
    mutationFn: (id: string) =>
      apiFetch<void>(`/api/v1/protected-objects/${id}`, {
        method: "DELETE",
        headers: { "X-Reason": removeReason },
      }),
    onSuccess: async () => queryClient.invalidateQueries({ queryKey: ["protected-objects"] }),
  });

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    create.mutate({ objectId, protectionLevel, blockedActions, reason });
  }

  function toggleAction(code: string) {
    setBlockedActions((current) =>
      current.includes(code) ? current.filter((item) => item !== code) : [...current, code]);
  }

  const error = [rules.error, objects.error, create.error, remove.error]
    .find((value): value is ApiError => value instanceof ApiError);

  return (
    <div className="space-y-7">
      <header className="max-w-4xl border-b pb-6">
        <p className="text-sm font-semibold uppercase tracking-[0.12em] text-brand">Governance guardrails</p>
        <h1 className="mt-1 text-3xl font-semibold tracking-tight sm:text-4xl">Beschermde objecten</h1>
        <p className="mt-3 leading-7 text-muted">
          Bescherming wordt bij selectie, preview en uitvoering opnieuw door de backend beoordeeld.
          Immutable regels zijn niet via de normale API of UI verwijderbaar.
        </p>
      </header>

      {error ? <ProblemPanel problem={error.problem} actionLabel="Opnieuw laden" onAction={() => void rules.refetch()} /> : null}
      {isDemo ? <CapabilityNotice availability="Read-only" reason="De gastdemo toont de guardrails, maar kan geen beschermingsregels toevoegen, wijzigen of verwijderen." /> : null}

      <Card>
        <CardHeader icon={<Plus aria-hidden="true" />} title="Beschermingsregel toevoegen" description="Alleen geregistreerde actioncodes kunnen worden afgeschermd." />
        <CardContent>
          <form onSubmit={submit} className="grid gap-4 lg:grid-cols-2">
            <div className="text-sm font-medium">Object
              <div className="relative mt-1">
                <Search className="absolute left-3 top-3 text-muted" size={16} aria-hidden="true" />
                <input aria-label="Zoek een tenantobject" disabled={isDemo} className="h-11 w-full rounded-control border bg-surface pl-9 pr-3" onChange={(event) => { setObjectQuery(event.target.value); setObjectId(""); setSelectedObjectLabel(""); }} placeholder="Zoek op naam, e-mail of object-id" value={selectedObjectLabel || objectQuery} />
              </div>
              {objectQuery.trim().length >= 2 && !selectedObjectLabel ? (
                <div className="mt-2 max-h-56 overflow-y-auto rounded-control border bg-surface p-1" role="listbox" aria-label="Gevonden tenantobjecten">
                  {objects.isFetching ? <p className="px-3 py-2 text-xs text-muted" role="status">Objecten zoeken…</p> : null}
                  {candidates.map((item) => <button aria-selected={false} className="flex w-full items-center justify-between gap-3 rounded-control px-3 py-2 text-left hover:bg-surface-raised" key={item.id} onClick={() => { setObjectId(item.id); setSelectedObjectLabel(item.displayName); }} role="option" type="button"><span className="truncate">{item.displayName}</span><span className="shrink-0 font-mono text-[10px] text-muted">{item.objectType}</span></button>)}
                  {!objects.isFetching && candidates.length === 0 ? <p className="px-3 py-2 text-xs text-muted">Geen beschikbare objecten gevonden.</p> : null}
                </div>
              ) : null}
              {selectedObjectLabel ? <p className="mt-2 text-xs text-success">Geselecteerd: {selectedObjectLabel}</p> : <p className="mt-2 text-xs font-normal text-muted">Zoekt server-side in de volledige actieve tenant; minimaal twee tekens.</p>}
            </div>
            <label className="text-sm font-medium">Beschermingsniveau
              <select disabled={isDemo} value={protectionLevel} onChange={(event) => setProtectionLevel(event.target.value as ProtectedObjectCreate["protectionLevel"])} className="mt-1 block h-11 w-full rounded-control border bg-surface px-3">
                <option value="observe">Observeren</option>
                <option value="strongConfirm">Sterke bevestiging</option>
                <option value="blockBulk">Bulkacties blokkeren</option>
                <option value="blockWrite">Alle wijzigingen blokkeren</option>
                <option value="immutable">Onveranderlijk</option>
              </select>
            </label>
            <fieldset className="lg:col-span-2">
              <legend className="text-sm font-medium">Geblokkeerde acties</legend>
              <div className="mt-2 grid gap-2 sm:grid-cols-2 xl:grid-cols-3">
                {actionChoices.map(([code, label]) => (
                  <label key={code} className="flex items-center gap-2 rounded-control border p-3 text-sm">
                    <input type="checkbox" disabled={isDemo} checked={blockedActions.includes(code)} onChange={() => toggleAction(code)} />
                    <span>{label}<br /><span className="font-mono text-[10px] text-muted">{code}</span></span>
                  </label>
                ))}
              </div>
            </fieldset>
            <label className="text-sm font-medium lg:col-span-2">Reden
              <input disabled={isDemo} required minLength={5} maxLength={1000} value={reason} onChange={(event) => setReason(event.target.value)} className="mt-1 block h-11 w-full rounded-control border bg-surface px-3" />
            </label>
            <div className="lg:col-span-2">
              <Button type="submit" loading={create.isPending} disabled={isDemo || !objectId || blockedActions.length === 0}>Regel toevoegen</Button>
            </div>
          </form>
        </CardContent>
      </Card>

      <Card>
        <CardHeader icon={<LockKeyhole aria-hidden="true" />} title="Actieve beschermingsregels" description="Tenantgescopet, server-side afgedwongen en auditbaar." />
        <CardContent className="space-y-4">
          <label className="block max-w-lg text-sm font-medium">Reden bij verwijderen
            <input disabled={isDemo} minLength={5} maxLength={1000} value={removeReason} onChange={(event) => setRemoveReason(event.target.value)} className="mt-1 block h-11 w-full rounded-control border bg-surface px-3" />
          </label>
          {rules.isPending ? <InlineLoading label="Beschermingsregels laden…" /> : null}
          {rules.data?.map((rule) => (
            <article key={rule.id} className="flex flex-col gap-3 rounded-control border bg-surface-raised p-4 lg:flex-row lg:items-center">
              <div className="min-w-0 flex-1">
                <div className="flex flex-wrap items-center gap-2">
                  <h2 className="font-medium">{rule.displayName}</h2>
                  <StatusBadge tone={rule.immutable ? "danger" : "attention"}>{rule.protectionLevel}</StatusBadge>
                </div>
                <p className="mt-1 text-sm text-muted">{rule.objectType} · {rule.reason}</p>
                <p className="mt-2 break-words font-mono text-xs">{rule.blockedActions.join(", ")}</p>
              </div>
              <Button
                variant="danger"
                size="sm"
                disabled={isDemo || rule.immutable || removeReason.trim().length < 5}
                loading={remove.isPending && remove.variables === rule.id}
                onClick={() => remove.mutate(rule.id)}
              >
                <Trash2 size={16} aria-hidden="true" /> Verwijderen
              </Button>
            </article>
          ))}
        </CardContent>
      </Card>
    </div>
  );
}
