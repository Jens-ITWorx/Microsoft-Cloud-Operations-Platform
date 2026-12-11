"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Bell,
  CalendarClock,
  CheckCheck,
  Clock3,
  Eye,
  ListChecks,
  Play,
  RefreshCw,
  Save,
  ShieldCheck,
  UserRoundCheck,
} from "lucide-react";
import Link from "next/link";
import { FormEvent, useMemo, useState } from "react";
import { DemoReadOnlyNotice } from "@/components/feedback/demo-read-only-notice";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { ApprovalCard, TaskInbox } from "@/components/ui/operational-cards";
import { PageHeader } from "@/components/ui/page-header";
import { SavedViews } from "@/components/ui/saved-views";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import { DistributionBar, ProgressRing, SparkBars } from "@/components/ui/visual-metrics";
import {
  ApiError,
  apiFetch,
  type MaintenanceWindow,
  type OperationsPlatformSnapshot,
} from "@/lib/api/client";
import { useSessionAccess } from "@/lib/session/use-session-access";
import { InlineLoading } from "@/components/ui/loading-indicators";

const snapshotKey = ["operations-platform"];

function localDateInput(date: Date): string {
  const offset = date.getTimezoneOffset();
  return new Date(date.getTime() - offset * 60_000).toISOString().slice(0, 16);
}

function statusTone(status: string): "success" | "attention" | "warning" | "danger" | "neutral" {
  if (["succeeded", "completed", "approved", "active", "read"].includes(status)) return "success";
  if (["pending", "queued", "revalidating", "executing", "inProgress"].includes(status)) return "attention";
  if (["waitingWindow", "waitingApproval", "paused", "unread"].includes(status)) return "warning";
  if (["failed", "blocked", "rejected", "expired", "invalidated", "cancelled"].includes(status)) return "danger";
  return "neutral";
}

function formatDate(value?: string | null): string {
  return value ? new Date(value).toLocaleString("nl-BE") : "niet gepland";
}

function firstProblem(...errors: unknown[]): ApiError | null {
  return errors.find((error): error is ApiError => error instanceof ApiError) ?? null;
}

export function OperationsPlatform() {
  const queryClient = useQueryClient();
  const { isDemo } = useSessionAccess();
  const [windowName, setWindowName] = useState("Avondonderhoud");
  const [windowStartsAt, setWindowStartsAt] = useState(() => localDateInput(new Date(Date.now() + 60 * 60_000)));
  const [windowEndsAt, setWindowEndsAt] = useState(() => localDateInput(new Date(Date.now() + 3 * 60 * 60_000)));
  const [windowTarget, setWindowTarget] = useState("WF-OFF-001");
  const [scheduleName, setScheduleName] = useState("Dagelijkse tenant health");
  const [scheduleTarget, setScheduleTarget] = useState<"health" | "offboarding" | "vmRestart">("health");
  const [scheduleTargetId, setScheduleTargetId] = useState("");
  const [scheduleRunAt, setScheduleRunAt] = useState(() => localDateInput(new Date(Date.now() + 60_000)));
  const [scheduleWindowId, setScheduleWindowId] = useState("");
  const [noticeMessage, setNoticeMessage] = useState("Gepland onderhoud is voorbereid.");
  const [viewName, setViewName] = useState("Open hoge prioriteit");
  const [lifecycleName, setLifecycleName] = useState("Inactieve gebruikersreview");
  const [lifecycleDays, setLifecycleDays] = useState(30);

  const snapshot = useQuery({
    queryKey: snapshotKey,
    queryFn: () => apiFetch<OperationsPlatformSnapshot>("/api/v1/operations/platform"),
    refetchInterval: 1_000,
  });
  const refresh = () => queryClient.invalidateQueries({ queryKey: snapshotKey });

  const createWindow = useMutation({
    mutationFn: () =>
      apiFetch<MaintenanceWindow>("/api/v1/operations/maintenance-windows", {
        method: "POST",
        body: JSON.stringify({
          name: windowName,
          startsAt: new Date(windowStartsAt).toISOString(),
          endsAt: new Date(windowEndsAt).toISOString(),
          timeZone: "Europe/Brussels",
          appliesTo: [windowTarget],
          reason: "Gepland operationeel onderhoud",
        }),
      }),
    onSuccess: async (window) => {
      setScheduleWindowId(window.id);
      await refresh();
    },
  });
  const windowState = useMutation({
    mutationFn: ({ id, state }: { id: string; state: string }) =>
      apiFetch(`/api/v1/operations/maintenance-windows/${id}/state`, {
        method: "PUT",
        body: JSON.stringify({ state, reason: "Operator wijzigde de change calendar" }),
      }),
    onSuccess: refresh,
  });

  const createSchedule = useMutation({
    mutationFn: () => {
      const health = scheduleTarget === "health";
      const offboarding = scheduleTarget === "offboarding";
      return apiFetch("/api/v1/operations/schedules", {
        method: "POST",
        body: JSON.stringify({
          name: scheduleName,
          scheduleType: health ? "healthScan" : offboarding ? "workflow" : "action",
          targetCode: health ? "WF-HEALTH-001" : offboarding ? "WF-OFF-001" : "ACT-AZVM-003",
          targetVersion: health ? 2 : 1,
          targetId: scheduleTarget === "vmRestart" ? scheduleTargetId : null,
          input: health
            ? { scope: ["identity", "groups", "licensing", "exchange", "azure", "platform"], forceRefresh: false }
            : offboarding
              ? {
                  userObjectId: scheduleTargetId,
                  reason: "Geplande gecontroleerde offboarding",
                  convertMailbox: false,
                  configureForwarding: false,
                  configureAutoReply: false,
                }
              : { reason: "Geplande gecontroleerde VM-restart" },
          timingKind: "once",
          runAt: new Date(scheduleRunAt).toISOString(),
          repeatEveryMinutes: null,
          timeZone: "Europe/Brussels",
          maintenanceWindowId: health ? null : scheduleWindowId || null,
          requiresApproval: !health,
          reason: health ? "Periodieke tenant health-evaluatie" : "Gepland high-risk onderhoud",
          confirmationText: `SCHEDULE ${scheduleName.trim()}`,
        }),
      });
    },
    onSuccess: refresh,
  });

  const scheduleState = useMutation({
    mutationFn: ({ id, state }: { id: string; state: string }) =>
      apiFetch(`/api/v1/operations/schedules/${id}/state`, {
        method: "PUT",
        body: JSON.stringify({ state, reason: `Operator zette schedule naar ${state}` }),
      }),
    onSuccess: refresh,
  });

  const triggerSchedule = useMutation({
    mutationFn: (id: string) =>
      apiFetch(`/api/v1/operations/schedules/${id}/trigger`, {
        method: "POST",
        body: JSON.stringify({ reason: "Handmatige gecontroleerde start" }),
      }),
    onSuccess: refresh,
  });

  const decideApproval = useMutation({
    mutationFn: ({ id, decision }: { id: string; decision: "approved" | "rejected" }) =>
      apiFetch(`/api/v1/operations/approvals/${id}/decision`, {
        method: "POST",
        body: JSON.stringify({
          decision,
          reason: decision === "approved" ? "Exacte intent en window gecontroleerd" : "Intent niet veilig genoeg",
        }),
      }),
    onSuccess: refresh,
  });

  const patchTask = useMutation({
    mutationFn: ({ id, status }: { id: string; status: string }) =>
      apiFetch(`/api/v1/operations/tasks/${id}`, {
        method: "PUT",
        body: JSON.stringify({ status }),
      }),
    onSuccess: refresh,
  });

  const patchNotification = useMutation({
    mutationFn: ({ id, status }: { id: string; status: string }) =>
      apiFetch(`/api/v1/operations/notifications/${id}`, {
        method: "PUT",
        body: JSON.stringify({ status }),
      }),
    onSuccess: refresh,
  });

  const createNotification = useMutation({
    mutationFn: () =>
      apiFetch("/api/v1/operations/notifications", {
        method: "POST",
        body: JSON.stringify({
          templateCode: "OPS_MANUAL_NOTICE_V1",
          sourceType: "operator",
          sourceId: crypto.randomUUID(),
          severity: "attention",
          values: { message: noticeMessage },
        }),
      }),
    onSuccess: refresh,
  });

  const createView = useMutation({
    mutationFn: () =>
      apiFetch("/api/v1/operations/saved-views", {
        method: "POST",
        body: JSON.stringify({
          domainCode: "tasks",
          name: viewName,
          filters: { status: "open", priority: "high" },
          columns: ["name", "status", "priority", "dueAt"],
          sort: ["dueAt:asc"],
          isShared: false,
        }),
      }),
    onSuccess: refresh,
  });

  const createLifecycle = useMutation({
    mutationFn: () =>
      apiFetch("/api/v1/operations/lifecycle-policies", {
        method: "POST",
        body: JSON.stringify({
          name: lifecycleName,
          scope: "identity.users",
          inactiveDays: lifecycleDays,
          repeatEveryMinutes: 1_440,
          firstRunAt: new Date().toISOString(),
        }),
      }),
    onSuccess: refresh,
  });
  const lifecycleState = useMutation({
    mutationFn: ({ id, enabled }: { id: string; enabled: boolean }) =>
      apiFetch(`/api/v1/operations/lifecycle-policies/${id}/state`, {
        method: "PUT",
        body: JSON.stringify({
          enabled,
          reason: enabled ? "Lifecycle-review opnieuw geactiveerd" : "Lifecycle-review bewust gepauzeerd",
        }),
      }),
    onSuccess: refresh,
  });

  const pendingTasks = snapshot.data?.tasks.filter((task) => ["open", "inProgress"].includes(task.status)) ?? [];
  const pendingApprovals = snapshot.data?.approvals.filter((approval) => approval.status === "pending") ?? [];
  const unreadNotifications = snapshot.data?.notifications.filter((notification) => notification.status === "unread") ?? [];
  const selectedWindow = useMemo(
    () => snapshot.data?.maintenanceWindows.find((window) => window.id === scheduleWindowId),
    [scheduleWindowId, snapshot.data?.maintenanceWindows],
  );
  const problem = firstProblem(
    snapshot.error,
    createWindow.error,
    windowState.error,
    createSchedule.error,
    scheduleState.error,
    triggerSchedule.error,
    decideApproval.error,
    patchTask.error,
    patchNotification.error,
    createNotification.error,
    createView.error,
    createLifecycle.error,
    lifecycleState.error,
  );

  function submit(event: FormEvent, action: () => void) {
    event.preventDefault();
    if (isDemo) return;
    action();
  }

  return (
    <div className="space-y-8">
      <PageHeader eyebrow="Automation & Operations" title="Operationsplatform" description="Duurzame schedules, change windows, exacte approvals, mijn taken, notificaties en niet-destructieve lifecycle-reviews." actions={<Button type="button" variant="secondary" loading={snapshot.isFetching} onClick={() => snapshot.refetch()}>
          <RefreshCw size={16} aria-hidden="true" />Vernieuwen
        </Button>} />

      {isDemo ? <DemoReadOnlyNotice description="Planning, approvals, taken en automatiseringshistoriek blijven verkenbaar; alle status- en configuratiewijzigingen zijn uitgeschakeld." /> : null}

      {problem ? <ProblemPanel problem={problem.problem} /> : null}

      <SummaryStrip label="Operationele aandacht" items={[
        { label: "Mijn open taken", value: pendingTasks.length, detail: "Unified operator inbox", icon: ListChecks, tone: pendingTasks.length ? "brand" : "success" },
        { label: "Approvalverzoeken", value: pendingApprovals.length, detail: "Exact en separation-of-duties", icon: UserRoundCheck, tone: pendingApprovals.length ? "warning" : "success" },
        { label: "Ongelezen notificaties", value: unreadNotifications.length, detail: "In-app first", icon: Bell, tone: unreadNotifications.length ? "warning" : "success" },
        { label: "Actieve schedules", value: snapshot.data?.schedules.filter((item) => item.status === "active").length ?? 0, detail: "Verse revalidation bij uitvoering", icon: CalendarClock, tone: "neutral" },
      ]} />

      <nav aria-label="Snel naar onderdeel" className="shell-scrollbar flex gap-1.5 overflow-x-auto rounded-card border border-border/70 bg-surface-subtle p-1.5 text-sm">
        {[["#overview", "Overzicht"], ["#planning", "Planning"], ["#execution", "Uitvoering"], ["#communication", "Communicatie"], ["#automation", "Beheer"]].map(([href, label]) => (
          <a className="shrink-0 rounded-control px-3 py-2 font-medium text-muted hover:bg-surface-raised hover:text-ink" href={href} key={href}>{label}</a>
        ))}
      </nav>

      <section aria-label="Operationele visualisaties" className="grid scroll-mt-32 gap-4 lg:grid-cols-[minmax(220px,0.35fr)_minmax(0,1fr)]" id="overview">
        <Card>
          <CardHeader title="Inboxrust" description="Afgeronde taken tegenover alle zichtbare taken." />
          <CardContent>
            <ProgressRing
              label="Taken afgerond"
              value={snapshot.data?.tasks.length ? ((snapshot.data.tasks.length - pendingTasks.length) / snapshot.data.tasks.length) * 100 : 100}
              tone={pendingTasks.length ? "warning" : "success"}
              size="lg"
              detail={`${pendingTasks.length} taken vragen nog aandacht.`}
            />
          </CardContent>
        </Card>
        <Card>
          <CardHeader title="Operationele verdeling" description="Werkvoorraad, approvals, notificaties en schedules blijven gescheiden signalen." />
          <CardContent className="space-y-5">
            <DistributionBar
              label="Aandachtmix"
              segments={[
                { label: "taken", value: pendingTasks.length, tone: "brand" },
                { label: "approvals", value: pendingApprovals.length, tone: "warning" },
                { label: "notificaties", value: unreadNotifications.length, tone: "governance" },
                { label: "schedules", value: snapshot.data?.schedules.filter((item) => item.status === "active").length ?? 0, tone: "success" },
              ]}
            />
            <SparkBars label="Schedule occurrences" values={(snapshot.data?.occurrences ?? []).slice(0, 12).map((occurrence) => statusTone(occurrence.status) === "success" ? 3 : statusTone(occurrence.status) === "danger" ? 8 : 5)} tone="brand" />
          </CardContent>
        </Card>
      </section>

      <div className="xl:hidden">
        <TaskInbox count={pendingTasks.length}>
          <p className="mb-4 text-xs text-muted">Mobiele read-first inbox; high-risk beheer blijft achter de volledige preview- en confirmationflow.</p>
          {pendingTasks.length === 0 ? <p className="text-sm text-muted">Geen open taken.</p> : null}
          <ul className="space-y-3">
            {snapshot.data?.tasks.slice(0, 8).map((task) => (
              <li key={task.id} className="rounded-control border p-4">
                <div className="flex items-start justify-between gap-2"><div><p className="font-medium">{task.title}</p><p className="mt-1 text-sm text-muted">{task.description}</p></div><StatusBadge tone={statusTone(task.status)}>{task.status}</StatusBadge></div>
                <p className="mt-2 text-xs text-muted">{task.sourceType} · prioriteit {task.priority} · due {formatDate(task.dueAt)}</p>
                <div className="mt-3 flex gap-2">{task.actionUrl ? <Link className="rounded-control px-3 py-2 text-sm font-medium text-brand hover:underline" href={task.actionUrl}>Open bron</Link> : null}{["open", "inProgress"].includes(task.status) ? <Button disabled={isDemo} size="sm" variant="secondary" type="button" onClick={() => patchTask.mutate({ id: task.id, status: "completed" })}><CheckCheck size={15} aria-hidden="true" />Afronden</Button> : null}</div>
              </li>
            ))}
          </ul>
        </TaskInbox>
      </div>

      <section className="grid scroll-mt-32 gap-6 xl:grid-cols-2" id="planning">
        <Card>
          <CardHeader icon={<Clock3 aria-hidden="true" />} title="Maintenance window" description="Expliciete change calendar, UTC-opslag en targetallowlist" />
          <CardContent>
            <form className="grid gap-4 sm:grid-cols-2" onSubmit={(event) => submit(event, () => createWindow.mutate())}>
              <label className="text-sm sm:col-span-2">
                <span className="mb-1 block font-medium">Naam</span>
                <input className="h-10 w-full rounded-control border bg-surface px-3" value={windowName} onChange={(event) => setWindowName(event.target.value)} required minLength={2} />
              </label>
              <label className="text-sm">
                <span className="mb-1 block font-medium">Start</span>
                <input type="datetime-local" className="h-10 w-full rounded-control border bg-surface px-3" value={windowStartsAt} onChange={(event) => setWindowStartsAt(event.target.value)} required />
              </label>
              <label className="text-sm">
                <span className="mb-1 block font-medium">Einde</span>
                <input type="datetime-local" className="h-10 w-full rounded-control border bg-surface px-3" value={windowEndsAt} onChange={(event) => setWindowEndsAt(event.target.value)} required />
              </label>
              <label className="text-sm sm:col-span-2">
                <span className="mb-1 block font-medium">Toegestane targetcode</span>
                <select className="h-10 w-full rounded-control border bg-surface px-3" value={windowTarget} onChange={(event) => setWindowTarget(event.target.value)}>
                  <option value="WF-OFF-001">WF-OFF-001 · offboarding</option>
                  <option value="ACT-AZVM-003">ACT-AZVM-003 · VM-restart</option>
                  <option value="*">Alle geregistreerde targets</option>
                </select>
              </label>
              <Button className="sm:col-span-2" type="submit" loading={createWindow.isPending} disabled={isDemo}>Window vastleggen</Button>
            </form>
            <ul className="mt-5 space-y-2" aria-label="Change calendar">
              {snapshot.data?.maintenanceWindows.length === 0 ? <li className="text-sm text-muted">Nog geen maintenance windows.</li> : null}
              {snapshot.data?.maintenanceWindows.slice(0, 5).map((window) => (
                <li key={window.id} className="rounded-control bg-surface-raised p-3 text-sm">
                  <div className="flex items-center justify-between gap-2"><span className="font-medium">{window.name}</span><StatusBadge tone={statusTone(window.status)}>{window.status}</StatusBadge></div>
                  <p className="mt-1 text-muted">{formatDate(window.startsAt)} — {formatDate(window.endsAt)}</p>
                  {window.status === "active" ? <Button className="mt-2" disabled={isDemo} size="sm" variant="secondary" type="button" onClick={() => windowState.mutate({ id: window.id, state: "cancelled" })}>Window annuleren</Button> : null}
                </li>
              ))}
            </ul>
          </CardContent>
        </Card>

        <Card>
          <CardHeader icon={<CalendarClock aria-hidden="true" />} title="Schedule maken" description="ACT-SCHED-001 · verse revalidation bij uitvoering" />
          <CardContent>
            <form className="grid gap-4 sm:grid-cols-2" onSubmit={(event) => submit(event, () => createSchedule.mutate())}>
              <label className="text-sm sm:col-span-2">
                <span className="mb-1 block font-medium">Naam</span>
                <input className="h-10 w-full rounded-control border bg-surface px-3" value={scheduleName} onChange={(event) => setScheduleName(event.target.value)} required minLength={2} />
              </label>
              <label className="text-sm">
                <span className="mb-1 block font-medium">Target</span>
                <select className="h-10 w-full rounded-control border bg-surface px-3" value={scheduleTarget} onChange={(event) => setScheduleTarget(event.target.value as typeof scheduleTarget)}>
                  <option value="health">Tenant health (readback-only)</option>
                  <option value="offboarding">Offboardingworkflow</option>
                  <option value="vmRestart">Azure VM-restart</option>
                </select>
              </label>
              <label className="text-sm">
                <span className="mb-1 block font-medium">Uitvoermoment</span>
                <input type="datetime-local" className="h-10 w-full rounded-control border bg-surface px-3" value={scheduleRunAt} onChange={(event) => setScheduleRunAt(event.target.value)} required />
              </label>
              {scheduleTarget !== "health" ? (
                <>
                  <label className="text-sm">
                    <span className="mb-1 block font-medium">{scheduleTarget === "offboarding" ? "Gebruiker-ID" : "VM-object-ID"}</span>
                    <input className="h-10 w-full rounded-control border bg-surface px-3 font-mono text-xs" value={scheduleTargetId} onChange={(event) => setScheduleTargetId(event.target.value)} required pattern="[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}" />
                  </label>
                  <label className="text-sm">
                    <span className="mb-1 block font-medium">Maintenance window</span>
                    <select className="h-10 w-full rounded-control border bg-surface px-3" value={scheduleWindowId} onChange={(event) => setScheduleWindowId(event.target.value)} required>
                      <option value="">Selecteer window</option>
                      {snapshot.data?.maintenanceWindows.filter((window) => window.status === "active").map((window) => <option value={window.id} key={window.id}>{window.name}</option>)}
                    </select>
                  </label>
                </>
              ) : null}
              <div className="rounded-control bg-surface-raised p-3 text-sm sm:col-span-2">
                <p className="font-medium">Sterke schedulebevestiging</p>
                <p className="mt-1 font-mono text-xs">SCHEDULE {scheduleName.trim()}</p>
                {scheduleTarget !== "health" ? <p className="mt-2 text-muted">Onafhankelijke approval en change-modus blijven verplicht. {selectedWindow ? `Window: ${selectedWindow.name}.` : ""}</p> : <p className="mt-2 text-muted">Deze healthworkflow schrijft niet naar Microsoft.</p>}
              </div>
              <Button className="sm:col-span-2" type="submit" loading={createSchedule.isPending} disabled={isDemo}>Schedule bevestigen</Button>
            </form>
          </CardContent>
        </Card>
      </section>

      <section className="grid scroll-mt-32 gap-6 xl:grid-cols-2" id="execution">
        <Card>
          <CardHeader icon={<Play aria-hidden="true" />} title="Schedules &amp; occurrences" description="Persistente uitvoering en verklaarbare wachtstates" />
          <CardContent>
            {snapshot.isLoading ? <InlineLoading label="Schedules laden…" /> : null}
            {snapshot.data?.schedules.length === 0 ? <p className="text-sm text-muted">Nog geen schedules. Maak hierboven een readback-only healthschedule.</p> : null}
            <ul className="space-y-3">
              {snapshot.data?.schedules.map((schedule) => {
                const latest = snapshot.data?.occurrences.find((occurrence) => occurrence.scheduleId === schedule.id);
                return (
                  <li key={schedule.id} className="rounded-control border p-4">
                    <div className="flex flex-wrap items-start justify-between gap-2">
                      <div><p className="font-medium">{schedule.name}</p><p className="mt-1 font-mono text-xs text-muted">{schedule.targetCode} v{schedule.targetVersion}</p></div>
                      <div className="flex gap-2"><StatusBadge tone={statusTone(schedule.status)}>{schedule.status}</StatusBadge>{schedule.requiresApproval ? <StatusBadge tone="warning">approval</StatusBadge> : null}</div>
                    </div>
                    <p className="mt-2 text-sm text-muted">Volgende: {formatDate(schedule.nextRunAt)} · laatste: {formatDate(schedule.lastRunAt)}</p>
                    {latest ? <p className="mt-2 text-sm">Occurrence <StatusBadge tone={statusTone(latest.status)}>{latest.status}</StatusBadge>{latest.safeMessage ? ` · ${latest.safeMessage}` : ""}</p> : null}
                    <div className="mt-3 flex flex-wrap gap-2">
                      {schedule.status === "active" ? <Button disabled={isDemo} size="sm" variant="secondary" type="button" onClick={() => triggerSchedule.mutate(schedule.id)}>Nu uitvoeren</Button> : null}
                      {schedule.status === "active" ? <Button disabled={isDemo} size="sm" variant="secondary" type="button" onClick={() => scheduleState.mutate({ id: schedule.id, state: "paused" })}>Pauzeren</Button> : null}
                      {schedule.status === "paused" ? <Button disabled={isDemo} size="sm" variant="secondary" type="button" onClick={() => scheduleState.mutate({ id: schedule.id, state: "active" })}>Hervatten</Button> : null}
                      {["active", "paused"].includes(schedule.status) ? <Button disabled={isDemo} size="sm" variant="danger" type="button" onClick={() => scheduleState.mutate({ id: schedule.id, state: "cancelled" })}>Annuleren</Button> : null}
                      {latest?.workflowRunId ? <Link className="rounded-control px-3 py-2 text-sm font-medium text-brand hover:underline" href={`/operations/workflows/${latest.workflowRunId}`}>Open workflowrun</Link> : null}
                    </div>
                  </li>
                );
              })}
            </ul>
          </CardContent>
        </Card>

        <Card>
          <CardHeader icon={<UserRoundCheck aria-hidden="true" />} title="Approvals" description="Exact, expiring en separation of duties" />
          <CardContent>
            {pendingApprovals.length === 0 ? <p className="text-sm text-muted">Geen pending approvals.</p> : null}
            <ul className="space-y-3">
              {snapshot.data?.approvals.slice(0, 10).map((approval) => (
                <li key={approval.id}><ApprovalCard title={`${approval.targetCode} v${approval.targetVersion}`} description={`${approval.environment} · vervalt ${formatDate(approval.expiresAt)}`} status={approval.status} meta={<span className="break-all font-mono text-[11px] text-muted">intent {approval.intentHash}</span>} actions={approval.status === "pending" ? <><Button disabled={isDemo} size="sm" type="button" onClick={() => decideApproval.mutate({ id: approval.id, decision: "approved" })}><ShieldCheck size={15} aria-hidden="true" />Goedkeuren</Button><Button disabled={isDemo} size="sm" variant="danger" type="button" onClick={() => decideApproval.mutate({ id: approval.id, decision: "rejected" })}>Afwijzen</Button></> : null} /></li>
              ))}
            </ul>
          </CardContent>
        </Card>
      </section>

      <section className="grid scroll-mt-32 gap-6 xl:grid-cols-2" id="communication">
        <TaskInbox className="hidden xl:block" count={pendingTasks.length}>
          <p className="mb-4 text-xs text-muted">Unified inbox met bron, prioriteit en veilige next action.</p>
            {pendingTasks.length === 0 ? <p className="text-sm text-muted">Geen open taken.</p> : null}
            <ul className="space-y-3">
              {snapshot.data?.tasks.slice(0, 12).map((task) => (
                <li key={task.id} className="rounded-control border p-4">
                  <div className="flex items-start justify-between gap-2"><div><p className="font-medium">{task.title}</p><p className="mt-1 text-sm text-muted">{task.description}</p></div><StatusBadge tone={statusTone(task.status)}>{task.status}</StatusBadge></div>
                  <p className="mt-2 text-xs text-muted">{task.sourceType} · prioriteit {task.priority} · due {formatDate(task.dueAt)}</p>
                  <div className="mt-3 flex gap-2">
                    {task.actionUrl ? <Link className="rounded-control px-3 py-2 text-sm font-medium text-brand hover:underline" href={task.actionUrl}>Open bron</Link> : null}
                    {["open", "inProgress"].includes(task.status) ? <Button disabled={isDemo} size="sm" variant="secondary" type="button" onClick={() => patchTask.mutate({ id: task.id, status: "completed" })}><CheckCheck size={15} aria-hidden="true" />Afronden</Button> : null}
                  </div>
                </li>
              ))}
            </ul>
        </TaskInbox>

        <Card>
          <CardHeader icon={<Bell aria-hidden="true" />} title="Notification hub" description="ACT-NOTIFY-001 · versioned templates, in-app first" />
          <CardContent>
            <form className="flex flex-col gap-3 sm:flex-row" onSubmit={(event) => submit(event, () => createNotification.mutate())}>
              <label className="min-w-0 flex-1 text-sm"><span className="mb-1 block font-medium">Operationele melding</span><input className="h-10 w-full rounded-control border bg-surface px-3" value={noticeMessage} onChange={(event) => setNoticeMessage(event.target.value)} minLength={2} maxLength={500} required /></label>
              <Button className="self-end" type="submit" loading={createNotification.isPending} disabled={isDemo}>Plaatsen</Button>
            </form>
            <ul className="mt-5 space-y-3">
              {snapshot.data?.notifications.length === 0 ? <li className="text-sm text-muted">Geen notificaties.</li> : null}
              {snapshot.data?.notifications.slice(0, 10).map((notification) => (
                <li key={notification.id} className="rounded-control border p-4">
                  <div className="flex items-start justify-between gap-2"><div><p className="font-medium">{notification.title}</p><p className="mt-1 text-sm text-muted">{notification.message}</p></div><StatusBadge tone={statusTone(notification.status)}>{notification.status}</StatusBadge></div>
                  <p className="mt-2 text-xs text-muted">{notification.templateCode} v{notification.templateVersion} · {formatDate(notification.createdAt)}</p>
                  {notification.status === "unread" ? <Button className="mt-3" disabled={isDemo} size="sm" variant="secondary" type="button" onClick={() => patchNotification.mutate({ id: notification.id, status: "read" })}>Markeer gelezen</Button> : null}
                </li>
              ))}
            </ul>
          </CardContent>
        </Card>
      </section>

      <section className="grid scroll-mt-32 gap-6 xl:grid-cols-2" id="automation">
        <Card>
          <CardHeader icon={<Save aria-hidden="true" />} title="Saved views" description="Alleen allowlisted filters, kolommen en sortering" />
          <CardContent>
            <form className="flex flex-col gap-3 sm:flex-row" onSubmit={(event) => submit(event, () => createView.mutate())}>
              <label className="min-w-0 flex-1 text-sm"><span className="mb-1 block font-medium">Viewnaam</span><input className="h-10 w-full rounded-control border bg-surface px-3" value={viewName} onChange={(event) => setViewName(event.target.value)} minLength={2} maxLength={80} required /></label>
              <Button className="self-end" type="submit" loading={createView.isPending} disabled={isDemo}><Eye size={15} aria-hidden="true" />Open/high opslaan</Button>
            </form>
            <SavedViews className="mt-5 shadow-none" views={(snapshot.data?.savedViews ?? []).map((view) => ({ id: view.id, name: view.name, detail: `${view.domainCode} · ${view.isShared ? "gedeeld" : "persoonlijk"}` }))} />
          </CardContent>
        </Card>

        <Card>
          <CardHeader icon={<RefreshCw aria-hidden="true" />} title="Lifecycle jobs" description="Voorstellen en reviewtaken; nooit destructieve uitvoering" />
          <CardContent>
            <form className="grid gap-3 sm:grid-cols-2" onSubmit={(event) => submit(event, () => createLifecycle.mutate())}>
              <label className="text-sm"><span className="mb-1 block font-medium">Policynaam</span><input className="h-10 w-full rounded-control border bg-surface px-3" value={lifecycleName} onChange={(event) => setLifecycleName(event.target.value)} required minLength={2} /></label>
              <label className="text-sm"><span className="mb-1 block font-medium">Inactief na dagen</span><input type="number" min={1} max={3650} className="h-10 w-full rounded-control border bg-surface px-3" value={lifecycleDays} onChange={(event) => setLifecycleDays(Number(event.target.value))} required /></label>
              <Button className="sm:col-span-2" type="submit" loading={createLifecycle.isPending} disabled={isDemo}>Reviewpolicy activeren</Button>
            </form>
            <ul className="mt-5 space-y-2">
              {snapshot.data?.lifecyclePolicies.map((policy) => {
                const latest = snapshot.data?.lifecycleRuns.find((run) => run.lifecyclePolicyId === policy.id);
                return <li key={policy.id} className="rounded-control bg-surface-raised p-3 text-sm"><div className="flex justify-between gap-2"><span className="font-medium">{policy.name}</span><StatusBadge tone={statusTone(latest?.status ?? (policy.enabled ? "active" : "paused"))}>{latest?.status ?? (policy.enabled ? "active" : "paused")}</StatusBadge></div><p className="mt-1 text-muted">identity.users · {policy.inactiveDays} dagen · volgende {formatDate(policy.nextRunAt)}</p><Button className="mt-2" disabled={isDemo} size="sm" variant="secondary" type="button" onClick={() => lifecycleState.mutate({ id: policy.id, enabled: !policy.enabled })}>{policy.enabled ? "Policy pauzeren" : "Policy activeren"}</Button></li>;
              })}
            </ul>
          </CardContent>
        </Card>
      </section>
    </div>
  );
}
