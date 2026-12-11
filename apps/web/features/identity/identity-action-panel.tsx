"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { CircleAlert, Play, RefreshCcw, Search, ShieldCheck } from "lucide-react";
import { FormEvent, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { ActionPreview as ActionPreviewPanel, BeforeAfterDiff, ImpactSummary, TypedConfirmation } from "@/components/ui/action-preview";
import { Button } from "@/components/ui/button";
import { CapabilityNotice } from "@/components/ui/capability-notice";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { StatusBadge } from "@/components/ui/status-badge";
import {
  ApiError,
  apiFetch,
  type ActionDefinitionSummary,
  type ActionPreview,
  type ActionRun,
  type ManagedObjectDetail,
  type ObjectCollection,
} from "@/lib/api/client";
import { useSessionAccess } from "@/lib/session/use-session-access";

interface IdentityActionPanelProps {
  object: ManagedObjectDetail;
  actions: ActionDefinitionSummary[];
}

export function IdentityActionPanel({ object, actions }: IdentityActionPanelProps) {
  const queryClient = useQueryClient();
  const { isDemo } = useSessionAccess();
  const [actionCode, setActionCode] = useState(actions[0]?.code ?? "ACT-SYNC-001");
  const [reason, setReason] = useState("");
  const [usageLocation, setUsageLocation] = useState("BE");
  const [department, setDepartment] = useState("");
  const [jobTitle, setJobTitle] = useState("");
  const [officeLocation, setOfficeLocation] = useState("");
  const [managerObjectId, setManagerObjectId] = useState("__unchanged");
  const [memberObjectId, setMemberObjectId] = useState("");
  const [directorySearch, setDirectorySearch] = useState("");
  const [appliedDirectorySearch, setAppliedDirectorySearch] = useState("");
  const [preview, setPreview] = useState<ActionPreview | null>(null);
  const [confirmationText, setConfirmationText] = useState("");
  const [runId, setRunId] = useState<string | null>(null);
  const selected = actions.find((action) => action.code === actionCode) ?? actions[0];
  const isGroupMembership = ["ACT-GROUP-001", "ACT-GROUP-002"].includes(actionCode);
  const directoryUsers = useQuery({
    queryKey: ["identity-action-members", appliedDirectorySearch],
    queryFn: ({ signal }) => {
      const parameters = new URLSearchParams({ pageSize: "50", sort: "name" });
      if (appliedDirectorySearch) parameters.set("q", appliedDirectorySearch);
      return apiFetch<ObjectCollection>(`/api/v1/users?${parameters.toString()}`, { signal });
    },
    enabled: object.objectType === "identity.group" || actionCode === "ACT-USER-005",
  });
  const previewMutation = useMutation({
    mutationFn: (parameters: Record<string, unknown>) =>
      apiFetch<ActionPreview>("/api/v1/actions/preview", {
        method: "POST",
        body: JSON.stringify({ actionCode, actionVersion: 1, targetIds: [object.id], parameters }),
      }),
    onSuccess: (value) => {
      setPreview(value);
      setRunId(null);
      setConfirmationText("");
    },
  });
  const executeMutation = useMutation({
    mutationFn: () => apiFetch<ActionRun>("/api/v1/action-runs", {
      method: "POST",
      headers: { "Idempotency-Key": crypto.randomUUID().replaceAll("-", "") },
      body: JSON.stringify({
        previewId: preview?.id,
        fingerprint: preview?.fingerprint,
        confirmation: confirmationLevel(preview) === "none"
          ? {}
          : { confirmed: true, confirmationText: confirmationLevel(preview) === "strong" ? confirmationText : null },
      }),
    }),
    onSuccess: (run) => setRunId(run.id),
  });
  const run = useQuery({
    queryKey: ["identity-action-run", runId],
    queryFn: () => apiFetch<ActionRun>(`/api/v1/action-runs/${runId}`),
    enabled: Boolean(runId),
    refetchInterval: (query) => {
      const status = query.state.data?.status;
      return status && ["succeeded", "pendingExternal", "failed"].includes(status) ? false : 700;
    },
  });

  function invalidatePreparedAction() {
    setPreview(null);
    setConfirmationText("");
    setRunId(null);
  }

  async function submitPreview(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isDemo) return;
    const parameters: Record<string, unknown> = actionCode === "ACT-SYNC-001" ? {} : { reason };
    if (actionCode === "ACT-USER-004") parameters.usageLocation = usageLocation;
    if (actionCode === "ACT-USER-005") {
      if (department) parameters.department = department;
      if (jobTitle) parameters.jobTitle = jobTitle;
      if (officeLocation) parameters.officeLocation = officeLocation;
      if (managerObjectId !== "__unchanged") parameters.managerObjectId = managerObjectId === "" ? null : managerObjectId;
    }
    if (isGroupMembership) parameters.memberObjectId = memberObjectId;
    await previewMutation.mutateAsync(parameters);
  }

  async function execute() {
    if (isDemo) return;
    await executeMutation.mutateAsync();
    await queryClient.invalidateQueries({ queryKey: ["identity-object", object.id] });
  }

  function applyDirectorySearch() {
    setAppliedDirectorySearch(directorySearch.trim());
    setMemberObjectId("");
    setManagerObjectId("__unchanged");
    invalidatePreparedAction();
  }

  if (!selected) return null;
  const level = confirmationLevel(preview);
  const strongText = preview?.confirmation.confirmationText;
  const strongMatches = level !== "strong" || confirmationText === strongText;

  return (
    <Card aria-label="Beschikbare acties">
      <CardHeader icon={<ShieldCheck aria-hidden="true" />} title="Veilige acties" description="Elke actie doorloopt live refresh, capability, impact, preview, bevestiging, typed uitvoering, validatie en audit." />
      <CardContent className="space-y-5">
        {isDemo ? <DemoReadOnlyNotice description="Actiecatalogus en guardrails zijn zichtbaar; previews en uitvoeringen blijven geblokkeerd." /> : null}
        <label className="block">
          <span className="text-sm font-medium">Actie</span>
          <select
            value={actionCode}
            onChange={(event) => {
              setActionCode(event.target.value);
              invalidatePreparedAction();
            }}
            className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm"
          >
            {actions.map((action) => <option key={action.code} value={action.code}>{action.name}</option>)}
          </select>
        </label>

        <CapabilityNotice availability={selected.availability} reason={selected.unavailableReason ?? "Alle server-side voorwaarden zijn aanwezig."} />

        <form className="space-y-4" onSubmit={submitPreview}>
          {actionCode !== "ACT-SYNC-001" ? (
            <label className="block"><span className="text-sm font-medium">Reden voor geselecteerde actie</span><textarea required minLength={5} maxLength={500} value={reason} onChange={(event) => { setReason(event.target.value); invalidatePreparedAction(); }} className="mt-1 min-h-20 w-full rounded-control border bg-surface p-3 text-sm" placeholder="Verwijs naar een goedgekeurd verzoek of incident." /></label>
          ) : null}
          {actionCode === "ACT-USER-004" ? (
            <label className="block"><span className="text-sm font-medium">Gebruikslocatie</span><input required pattern="[A-Za-z]{2}" maxLength={2} value={usageLocation} onChange={(event) => { setUsageLocation(event.target.value.toUpperCase()); invalidatePreparedAction(); }} className="mt-1 h-10 w-28 rounded-control border bg-surface px-3 text-sm uppercase" /></label>
          ) : null}
          {actionCode === "ACT-USER-005" || isGroupMembership ? (
            <div className="rounded-card border bg-surface-raised p-3">
              <label className="block" htmlFor="identity-directory-search">
                <span className="text-sm font-medium">Gebruiker zoeken</span>
                <span className="mt-0.5 block text-xs text-muted" id="identity-directory-search-help">Zoek op naam, e-mailadres of object-ID. Zonder zoekterm worden de eerste 50 gebruikers getoond.</span>
              </label>
              <div className="mt-2 flex flex-col gap-2 sm:flex-row">
                <input
                  aria-describedby="identity-directory-search-help"
                  className="h-10 min-w-0 flex-1 rounded-control border bg-surface px-3 text-sm"
                  id="identity-directory-search"
                  onChange={(event) => setDirectorySearch(event.target.value)}
                  onKeyDown={(event) => {
                    if (event.key === "Enter") {
                      event.preventDefault();
                      applyDirectorySearch();
                    }
                  }}
                  placeholder="Bijvoorbeeld Mila Jansen"
                  type="search"
                  value={directorySearch}
                />
                <Button disabled={directoryUsers.isFetching} onClick={applyDirectorySearch} type="button" variant="secondary">
                  <Search aria-hidden="true" size={16} />Zoeken
                </Button>
              </div>
              <p aria-live="polite" className="mt-2 text-xs text-muted">
                {directoryUsers.isFetching
                  ? "Gebruikers zoeken…"
                  : directoryUsers.data
                    ? `${directoryUsers.data.items.length} van ${directoryUsers.data.page.count} gebruikers beschikbaar${appliedDirectorySearch ? ` voor “${appliedDirectorySearch}”` : ""}.`
                    : "Gebruikers worden geladen…"}
              </p>
              {directoryUsers.error instanceof ApiError ? <ProblemPanel className="mt-3" problem={directoryUsers.error.problem} /> : null}
            </div>
          ) : null}
          {actionCode === "ACT-USER-005" ? (
            <div className="grid gap-3 sm:grid-cols-2">
              <label><span className="text-sm font-medium">Afdeling</span><input value={department} onChange={(event) => { setDepartment(event.target.value); invalidatePreparedAction(); }} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm" /></label>
              <label><span className="text-sm font-medium">Functietitel</span><input value={jobTitle} onChange={(event) => { setJobTitle(event.target.value); invalidatePreparedAction(); }} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm" /></label>
              <label><span className="text-sm font-medium">Kantoor</span><input value={officeLocation} onChange={(event) => { setOfficeLocation(event.target.value); invalidatePreparedAction(); }} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm" /></label>
              <label><span className="text-sm font-medium">Manager</span><select value={managerObjectId} onChange={(event) => { setManagerObjectId(event.target.value); invalidatePreparedAction(); }} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm"><option value="__unchanged">Niet wijzigen</option><option value="">Manager verwijderen</option>{directoryUsers.data?.items.filter((user) => user.id !== object.id).map((user) => <option key={user.id} value={user.id}>{user.displayName} — {user.canonicalName}</option>)}</select></label>
            </div>
          ) : null}
          {isGroupMembership ? (
            <label className="block"><span className="text-sm font-medium">Lid</span><select required value={memberObjectId} onChange={(event) => { setMemberObjectId(event.target.value); invalidatePreparedAction(); }} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm"><option value="">Selecteer een gebruiker</option>{directoryUsers.data?.items.map((member) => <option key={member.id} value={member.id}>{member.displayName} — {member.canonicalName}</option>)}</select></label>
          ) : null}
          <Button type="submit" loading={previewMutation.isPending} disabled={isDemo || selected.availability === "unavailable"} variant="secondary">
            {actionCode === "ACT-SYNC-001" ? <RefreshCcw size={16} aria-hidden="true" /> : <Play size={16} aria-hidden="true" />}Preview maken
          </Button>
        </form>

        {previewMutation.error instanceof ApiError ? <ProblemPanel problem={previewMutation.error.problem} /> : null}
        {preview ? (
          <ActionPreviewPanel
            title="Actiepreview"
            status={preview.status}
            summary={<><p>{String(preview.impact.summary ?? "Impactanalyse voltooid.")}</p><p className="mt-1 break-all font-mono text-xs">beforeStateHash {preview.beforeStateHash}</p></>}
            beforeAfter={<BeforeAfterDiff before="Live toestand vastgelegd" after={selected.name} />}
            impact={<ImpactSummary items={[{ label: "Doelobject", value: object.displayName }, { label: "Actie", value: actionCode }, { label: "Risico", value: selected.risk }, { label: "Bevestiging", value: level }]} />}
            checks={[
              { label: "Capability", value: selected.availability, passed: selected.availability === "available" },
              { label: "Previewbinding", value: preview.fingerprint ? "fingerprint aanwezig" : "ontbreekt", passed: Boolean(preview.fingerprint) },
              { label: "Guardrails", value: preview.status, passed: preview.status === "ready" },
              { label: "Before-state", value: preview.beforeStateHash ? "hash aanwezig" : "ontbreekt", passed: Boolean(preview.beforeStateHash) },
            ]}
          >
            {preview.impact.validationModel === "eventualPending" ? <p className="mt-2 text-sm text-warning">De provideracceptatie is direct, maar sessie-intrekking is eventual. MCOP toont de uitvoering daarom als pendingExternal totdat propagatie buiten het directe validatievenster valt.</p> : null}
            {preview.impact.impactMayBeIncomplete === true ? <p className="mt-2 flex gap-2 text-sm text-warning"><CircleAlert size={16} aria-hidden="true" />Impact kan onvolledig zijn door partial relationshipdekking.</p> : null}
            {preview.impact.groupBasedLicensingImpact ? <p className="mt-2 text-sm text-warning">Mogelijke indirecte toegangs- en licentie-impact; M3 voert geen licentieremediation uit.</p> : null}
            {level === "strong" ? <TypedConfirmation expected={String(strongText)} value={confirmationText} onChange={setConfirmationText} /> : null}
            <div className="mt-4 flex flex-wrap gap-2">
              {preview.status === "ready" ? <Button type="button" loading={executeMutation.isPending} disabled={isDemo || !strongMatches} onClick={execute}>{level === "none" ? "Vernieuwen" : "Bevestigen en uitvoeren"}</Button> : null}
              <Button type="button" variant="secondary" onClick={() => { setPreview(null); setRunId(null); setConfirmationText(""); }}>Preview annuleren</Button>
            </div>
          </ActionPreviewPanel>
        ) : null}
        {executeMutation.error instanceof ApiError ? <ProblemPanel problem={executeMutation.error.problem} /> : null}
        {run.data ? (
          <section aria-live="polite" className="rounded-card border bg-surface-raised p-4">
            <div className="flex items-center justify-between gap-3"><h3 className="font-semibold">Uitvoering</h3><StatusBadge tone={run.data.status === "failed" ? "danger" : run.data.status === "pendingExternal" ? "attention" : run.data.status === "succeeded" ? "success" : "neutral"}>{run.data.status}</StatusBadge></div>
            <p className="mt-2 text-sm text-muted">{run.data.targetResults[0]?.message ?? "De operation wordt verwerkt."}</p>
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}

function confirmationLevel(preview: ActionPreview | null): string {
  return typeof preview?.confirmation.level === "string" ? preview.confirmation.level : "standard";
}
