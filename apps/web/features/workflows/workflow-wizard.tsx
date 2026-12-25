"use client";

import { useMutation, useQuery } from "@tanstack/react-query";
import { ArrowLeft, CheckCircle2, ShieldAlert } from "lucide-react";
import Link from "next/link";
import { useRouter } from "next/navigation";
import { FormEvent, useDeferredValue, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { ImpactSummary, TypedConfirmation } from "@/components/ui/action-preview";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { WorkflowProgress } from "@/components/ui/workflow-progress";
import {
  ApiError,
  apiFetch,
  type LicenseInventory,
  type ObjectCollection,
  type SessionContext,
  type WorkflowPreview,
  type WorkflowRun,
} from "@/lib/api/client";

interface WorkflowWizardProps {
  kind: "onboarding" | "offboarding";
}

export function WorkflowWizard({ kind }: WorkflowWizardProps) {
  const router = useRouter();
  const onboarding = kind === "onboarding";
  const workflowCode = onboarding ? "WF-ONB-001" : "WF-OFF-001";
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const [userQuery, setUserQuery] = useState("");
  const deferredUserQuery = useDeferredValue(userQuery.trim());
  const users = useQuery({
    queryKey: ["workflow-users", deferredUserQuery],
    queryFn: () => apiFetch<ObjectCollection>(`/api/v1/users?pageSize=25&sort=name${deferredUserQuery ? `&q=${encodeURIComponent(deferredUserQuery)}` : ""}`),
    enabled: !onboarding,
  });
  const groups = useQuery({
    queryKey: ["workflow-groups"],
    queryFn: () => apiFetch<ObjectCollection>("/api/v1/groups?pageSize=100&sort=name"),
    enabled: onboarding,
  });
  const licenses = useQuery({
    queryKey: ["workflow-licenses"],
    queryFn: () => apiFetch<LicenseInventory>("/api/v1/licenses"),
    enabled: onboarding,
  });
  const [displayName, setDisplayName] = useState("");
  const [upn, setUpn] = useState("");
  const [usageLocation, setUsageLocation] = useState("BE");
  const [selectedGroups, setSelectedGroups] = useState<string[]>([]);
  const [selectedLicenses, setSelectedLicenses] = useState<string[]>([]);
  const [userObjectId, setUserObjectId] = useState("");
  const [selectedUser, setSelectedUser] = useState<{
    id: string;
    displayName: string;
    canonicalName: string;
  } | null>(null);
  const [activeUserIndex, setActiveUserIndex] = useState(-1);
  const [convertMailbox, setConvertMailbox] = useState(true);
  const [configureForwarding, setConfigureForwarding] = useState(false);
  const [forwardingTarget, setForwardingTarget] = useState("");
  const [configureAutoReply, setConfigureAutoReply] = useState(true);
  const [reason, setReason] = useState("");
  const [confirmationText, setConfirmationText] = useState("");
  const [preview, setPreview] = useState<WorkflowPreview | null>(null);
  const isDemo = session.data?.demo === true;
  const input = onboarding
    ? {
        displayName,
        userPrincipalName: upn,
        mailNickname: upn.split("@")[0] || "",
        usageLocation,
        groupObjectIds: selectedGroups,
        licenseSkuIds: selectedLicenses,
        provisionMailbox: true,
        reason,
      }
    : {
        userObjectId,
        convertMailbox,
        configureForwarding,
        forwardingTarget: configureForwarding ? forwardingTarget : undefined,
        deliverToMailboxAndForward: false,
        configureAutoReply,
        autoReplyTemplateId: configureAutoReply ? "offboarding-standard-v1" : undefined,
        reason,
      };
  const expectedConfirmation = onboarding ? displayName : `OFFBOARD ${userObjectId}`;
  const previewMutation = useMutation({
    mutationFn: () => apiFetch<WorkflowPreview>(`/api/v1/workflows/${workflowCode}/preview`, {
      method: "POST",
      body: JSON.stringify({ version: 1, input }),
    }),
    onSuccess: (value) => {
      setPreview(value);
      setConfirmationText("");
    },
  });
  const startMutation = useMutation({
    mutationFn: () => apiFetch<WorkflowRun>("/api/v1/workflow-runs", {
      method: "POST",
      headers: { "Idempotency-Key": `ui-${crypto.randomUUID()}` },
      body: JSON.stringify({
        workflowCode,
        workflowVersion: 1,
        input,
        previewId: preview?.id,
        fingerprint: preview?.fingerprint,
        confirmation: { confirmed: true, confirmationText },
      }),
    }),
    onSuccess: (run) => router.push(`/operations/workflows/${run.id}`),
  });
  const error = [session.error, previewMutation.error, startMutation.error, users.error, groups.error, licenses.error]
    .find((candidate): candidate is ApiError => candidate instanceof ApiError);
  const blockers = readWorkflowBlockers(preview?.guardrails);
  const userOptions = users.data?.items ?? [];

  function selectUser(index: number) {
    const user = userOptions[index];
    if (!user) return;
    setUserObjectId(user.id);
    setUserQuery(user.displayName);
    setSelectedUser({
      id: user.id,
      displayName: user.displayName,
      canonicalName: user.canonicalName ?? user.externalId,
    });
    setActiveUserIndex(index);
    setPreview(null);
  }

  function submitPreview(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isDemo) return;
    previewMutation.mutate();
  }

  return (
    <div className="space-y-6">
      <Link href="/operations/workflows" className="inline-flex items-center gap-2 text-sm font-medium text-brand hover:underline">
        <ArrowLeft size={16} aria-hidden="true" />Terug naar workflows
      </Link>
      <PageHeader eyebrow={`${workflowCode} · immutable v1`} title={onboarding ? "Gebruiker onboarden" : "Gebruiker offboarden"} description="Controleer de gekozen gebruiker en de gevolgen van iedere stap vóór je bevestigt." />

      {isDemo ? <DemoReadOnlyNotice description="Deze workflow blijft zichtbaar als producttour, maar alle invoer, previews en starts zijn uitgeschakeld. Meld aan in uw beheerde tenant om een echte gecontroleerde run te maken." /> : null}

      <WorkflowProgress steps={[
        { id: "input", label: "Workflowinput", detail: "Doel, relaties en operationele reden", status: preview || previewMutation.isPending ? "succeeded" : isDemo ? "pending" : "waiting" },
        { id: "preview", label: "Live preflight", detail: "Rechten, bescherming en verbindingen", status: previewMutation.isPending ? "running" : previewMutation.isError ? "failed" : preview ? preview.status === "ready" ? "succeeded" : "failed" : "pending" },
        { id: "confirm", label: "Bevestiging", detail: "Controleer de impact en bevestig", status: startMutation.isPending ? "succeeded" : preview?.status === "ready" ? "waiting" : "pending" },
        { id: "run", label: "Persistente run", detail: "Validatie, audit en herstelbare stappen", status: startMutation.isPending ? "running" : startMutation.isError ? "failed" : "pending" },
      ]} />

      {error ? <ProblemPanel problem={error.problem} /> : null}
      <form className="space-y-6" onSubmit={submitPreview}>
        <Card>
          <CardHeader title="Workflowinput" description="Secrets, tokens, wachtwoorden en vrije mailboxberichtinhoud worden server-side geweigerd." />
          <CardContent>
            <fieldset aria-describedby={isDemo ? "demo-workflow-readonly" : undefined} className="grid gap-4 disabled:opacity-70 md:grid-cols-2" disabled={isDemo}>
              {isDemo ? <span className="sr-only" id="demo-workflow-readonly">Workflowinput is uitgeschakeld in de gastdemo.</span> : null}
            {onboarding ? (
              <>
                <Field label="Weergavenaam" value={displayName} onChange={setDisplayName} required />
                <Field label="User principal name" value={upn} onChange={setUpn} type="email" required />
                <Field label="Gebruikslocatie" value={usageLocation} onChange={setUsageLocation} minLength={2} maxLength={2} required />
                <MultiSelect
                  label="Directe groepen"
                  values={selectedGroups}
                  setValues={setSelectedGroups}
                  options={(groups.data?.items ?? []).map((item) => ({ value: item.id, label: item.displayName }))}
                />
                <MultiSelect
                  label="Directe licenties"
                  values={selectedLicenses}
                  setValues={setSelectedLicenses}
                  options={(licenses.data?.skus ?? []).map((sku) => ({
                    value: sku.skuId,
                    label: `${sku.skuPartNumber} (${sku.availableUnits} vrij)`,
                  }))}
                />
              </>
            ) : (
              <>
                <div className="md:col-span-2">
                  <label htmlFor="workflow-user-search" className="text-sm font-medium">Gebruiker zoeken</label>
                  <input
                    aria-activedescendant={userOptions[activeUserIndex] ? `workflow-user-option-${userOptions[activeUserIndex].id}` : undefined}
                    aria-autocomplete="list"
                    aria-controls="workflow-user-results"
                    aria-expanded="true"
                    autoComplete="off"
                    className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm"
                    id="workflow-user-search"
                    onChange={(event) => {
                      setUserQuery(event.target.value);
                      setUserObjectId("");
                      setSelectedUser(null);
                      setActiveUserIndex(-1);
                      setPreview(null);
                    }}
                    onKeyDown={(event) => {
                      if (event.key === "ArrowDown" && userOptions.length > 0) {
                        event.preventDefault();
                        setActiveUserIndex((current) => Math.min(current + 1, userOptions.length - 1));
                      } else if (event.key === "ArrowUp" && userOptions.length > 0) {
                        event.preventDefault();
                        setActiveUserIndex((current) => current <= 0 ? userOptions.length - 1 : current - 1);
                      } else if (event.key === "Enter" && activeUserIndex >= 0) {
                        event.preventDefault();
                        selectUser(activeUserIndex);
                      } else if (event.key === "Escape") {
                        setActiveUserIndex(-1);
                      }
                    }}
                    placeholder="Naam, e-mail of object-ID"
                    role="combobox"
                    value={userQuery}
                  />
                  <div aria-label="Gevonden gebruikers" className="mt-2 max-h-64 space-y-1 overflow-y-auto rounded-control border bg-surface p-1" id="workflow-user-results" role="listbox">
                    {users.isFetching ? <p className="px-3 py-2 text-xs text-muted" role="status">Gebruikers zoeken…</p> : null}
                    {userOptions.map((user, index) => (
                      <button aria-selected={userObjectId === user.id} className="block w-full rounded-control px-3 py-2 text-left text-sm hover:bg-surface-raised aria-selected:bg-brand/10 aria-selected:text-brand" id={`workflow-user-option-${user.id}`} key={user.id} onClick={() => selectUser(index)} onMouseEnter={() => setActiveUserIndex(index)} role="option" type="button">
                        <strong className="block font-medium">{user.displayName}</strong>
                        <span className="block truncate text-xs text-muted">{user.canonicalName ?? user.externalId}</span>
                        <span className="block truncate font-mono text-[11px] text-muted">{user.id}</span>
                      </button>
                    ))}
                    {users.data && users.data.items.length === 0 ? <p className="px-3 py-3 text-sm text-muted">Geen gebruiker gevonden.</p> : null}
                  </div>
                  {selectedUser ? (
                    <div className="mt-2 flex flex-wrap items-start justify-between gap-3 rounded-control border border-success/35 bg-success-soft p-3" role="status">
                      <div className="min-w-0 text-xs">
                        <strong className="block text-sm text-ink">Geselecteerd doel: {selectedUser.displayName}</strong>
                        <span className="mt-0.5 block break-all text-muted">{selectedUser.canonicalName}</span>
                        <span className="mt-0.5 block break-all font-mono text-muted">{selectedUser.id}</span>
                      </div>
                      <Button
                        onClick={() => {
                          setSelectedUser(null);
                          setUserObjectId("");
                          setUserQuery("");
                          setActiveUserIndex(-1);
                          setPreview(null);
                        }}
                        size="sm"
                        type="button"
                        variant="ghost"
                      >
                        Selectie wissen
                      </Button>
                    </div>
                  ) : <p className="mt-2 text-xs text-muted">Selecteer één gebruiker uit de gefilterde lijst.</p>}
                </div>
                <Checkbox label="Omzetten naar shared mailbox" checked={convertMailbox} setChecked={setConvertMailbox} />
                <Checkbox label="Intern automatisch antwoord toepassen" checked={configureAutoReply} setChecked={setConfigureAutoReply} />
                <Checkbox label="Intern doorsturen configureren" checked={configureForwarding} setChecked={setConfigureForwarding} />
                {configureForwarding ? <Field label="Intern target (external ID of UPN)" value={forwardingTarget} onChange={setForwardingTarget} required /> : null}
              </>
            )}
            <label className="md:col-span-2">
              <span className="text-sm font-medium">Operationele reden</span>
              <textarea required minLength={5} maxLength={500} value={reason} onChange={(event) => setReason(event.target.value)} className="mt-1 min-h-24 w-full rounded-control border bg-surface p-3 text-sm" />
            </label>
            <div className="md:col-span-2">
              <Button disabled={!onboarding && selectedUser === null} type="submit" loading={previewMutation.isPending}>Preflight en preview uitvoeren</Button>
            </div>
            </fieldset>
          </CardContent>
        </Card>
      </form>

      {preview ? (
        <Card>
          <CardHeader
            icon={preview.status === "ready" ? <CheckCircle2 aria-hidden="true" /> : <ShieldAlert aria-hidden="true" />}
            title="Impact en stappen"
            description={`Preview verloopt ${new Date(preview.expiresAt).toLocaleString("nl-BE")}.`}
          />
          <CardContent className="space-y-5">
            <StatusBadge tone={preview.status === "ready" ? "success" : "danger"}>{preview.status}</StatusBadge>
            <ImpactSummary items={[
              { label: "Workflow", value: `${workflowCode} v1` },
              ...(!onboarding && selectedUser ? [
                { label: "Exact doel", value: `${selectedUser.displayName} · ${selectedUser.canonicalName}` },
                { label: "Doel-ID", value: selectedUser.id },
              ] : []),
              { label: "Stappen", value: String(preview.stepPlan.length) },
              { label: "Warnings", value: String(preview.warnings.length) },
              { label: "Guardrailblockers", value: String(blockers.length) },
            ]} />
            <ol aria-label="Workflowstappen" className="grid gap-2 sm:grid-cols-2">
              {preview.stepPlan.map((step) => (
                <li key={String(step.id)} className="rounded-control border bg-surface-raised p-3 text-sm">
                  <span className="font-mono text-xs text-muted">{String(step.type)}</span>
                  <p className="font-medium">{String(step.id)}</p>
                  {step.actionCode ? <p className="font-mono text-xs text-brand">{String(step.actionCode)}</p> : null}
                </li>
              ))}
            </ol>
            {preview.warnings.length ? (
              <ul className="list-disc space-y-1 pl-5 text-sm text-warning">
                {preview.warnings.map((warning) => <li key={warning}>{warning}</li>)}
              </ul>
            ) : null}
            {blockers.length ? (
              <ul aria-label="Blokkerende guardrails" className="list-disc space-y-1 pl-5 text-sm text-danger">
                {blockers.map((blocker) => (
                  <li key={`${blocker.code}-${blocker.explanation}`}>
                    <span className="font-mono">{blocker.code}</span>: {blocker.explanation}
                  </li>
                ))}
              </ul>
            ) : null}
            {preview.status === "ready" ? (
              <div className="rounded-card border border-warning bg-warning-soft p-4">
                <TypedConfirmation expected={expectedConfirmation} value={confirmationText} onChange={setConfirmationText} label={`Typ exact ${expectedConfirmation}`} />
                <Button className="mt-4" disabled={isDemo || confirmationText !== expectedConfirmation} loading={startMutation.isPending} onClick={() => { if (!isDemo) startMutation.mutate(); }}>
                  Workflow persistent starten
                </Button>
              </div>
            ) : null}
          </CardContent>
        </Card>
      ) : null}
    </div>
  );
}

function Field({ label, value, onChange, type = "text", ...constraints }: {
  label: string;
  value: string;
  onChange: (value: string) => void;
  type?: string;
  required?: boolean;
  minLength?: number;
  maxLength?: number;
}) {
  return (
    <label>
      <span className="text-sm font-medium">{label}</span>
      <input type={type} value={value} onChange={(event) => onChange(event.target.value)} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm" {...constraints} />
    </label>
  );
}

function Checkbox({ label, checked, setChecked }: { label: string; checked: boolean; setChecked: (value: boolean) => void }) {
  return (
    <label className="flex items-center gap-3 rounded-control border p-3 text-sm">
      <input type="checkbox" checked={checked} onChange={(event) => setChecked(event.target.checked)} />
      <span>{label}</span>
    </label>
  );
}

function MultiSelect({ label, values, setValues, options }: {
  label: string;
  values: string[];
  setValues: (values: string[]) => void;
  options: Array<{ value: string; label: string }>;
}) {
  return (
    <label>
      <span className="text-sm font-medium">{label}</span>
      <select
        multiple
        value={values}
        onChange={(event) => setValues(Array.from(event.target.selectedOptions, (option) => option.value))}
        className="mt-1 min-h-28 w-full rounded-control border bg-surface p-2 text-sm"
      >
        {options.map((option) => <option key={option.value} value={option.value}>{option.label}</option>)}
      </select>
    </label>
  );
}

function readWorkflowBlockers(
  guardrails: Record<string, unknown> | undefined,
): Array<{ code: string; explanation: string }> {
  if (!Array.isArray(guardrails?.blockers)) return [];
  return guardrails.blockers.flatMap((value) => {
    if (
      typeof value === "object"
      && value !== null
      && "code" in value
      && typeof value.code === "string"
      && "explanation" in value
      && typeof value.explanation === "string"
    ) {
      return [{ code: value.code, explanation: value.explanation }];
    }
    return [];
  });
}
