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
import {
  ApiError,
  apiFetch,
  type MaintenanceWindow,
  type OperationsPlatformSnapshot,
} from "@/lib/api/client";
import { useSessionAccess } from "@/lib/session/use-session-access";
import { InlineLoading } from "@/components/ui/loading-indicators";

const snapshotKey = ["operations-platform"];
const isPendingTask = (task: OperationsPlatformSnapshot["tasks"][number]) =>
  task.status === "open" || task.status === "inProgress";

function localDateInput(date: Date): string {
  const offset = date.getTimezoneOffset();
  return new Date(date.getTime() - offset * 60_000).toISOString().slice(0, 16);
}

function statusTone(status: string): "success" | "attention" | "warning" | "danger" | "neutral" {
  if (["succeeded", "completed", "approved", "active", "read"].includes(status)) return "success";
  if (["pending", "queued", "revalidating", "executing", "inProgress"].includes(status)) return "attention";
  if (["waitingWindow", "waitingApproval", "paused", "unread"].includes(status)) return "attention";
  if (["failed", "blocked", "rejected", "expired", "invalidated"].includes(status)) return "danger";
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
    queryFn: ({ signal }) => apiFetch<OperationsPlatformSnapshot>("/api/v1/operations/platform", { signal }),
    refetchInterval: 1_000,
  });
  const refresh = async () => {
    await Promise.all([snapshotKey, ["operations"], ["audit"]].map((queryKey) =>
      queryClient.invalidateQueries({ queryKey }),
    ));
  };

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

  const tasks = snapshot.data?.tasks ?? [];
  const pendingTasks = tasks.filter(isPendingTask);
  const history = tasks.filter((task) => !isPendingTask(task));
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
      <PageHeader eyebrow="Automation & Operations" title="Operationsplatform" description="Volg open taken en beoordeel geplande wijzigingen." actions={<Button type="button" variant="secondary" loading={snapshot.isLoading} onClick={() => snapshot.refetch()}>
          <RefreshCw size={16} aria-hidden="true" />Vernieuwen
        </Button>} />

      {isDemo ? <DemoReadOnlyNotice description="Planning, approvals, taken en automatiseringshistoriek blijven verkenbaar; alle status- en configuratiewijzigingen zijn uitgeschakeld." /> : null}

      {problem ? <ProblemPanel problem={problem.problem} /> : null}

      {snapshot.isLoading ? <InlineLoading label="Werkvoorraad laden…" /> : null}
      {snapshot.data ? (
        <>
          <SummaryStrip label="Operationele aandacht" items={[
            { label: "Mijn open taken", value: pendingTasks.length, detail: "Open of in behandeling", icon: ListChecks, tone: pendingTasks.length ? "brand" : "success" },
            { label: "Approvalverzoeken", value: pendingApprovals.length, detail: "Wachten op een besluit", icon: UserRoundCheck, tone: pendingApprovals.length ? "brand" : "success" },
            { label: "Ongelezen notificaties", value: unreadNotifications.length, detail: "Nog te lezen", icon: Bell, tone: unreadNotifications.length ? "brand" : "success" },
            { label: "Actieve schedules", value: snapshot.data.schedules.filter((item) => item.status === "active").length, detail: "Binnen de werkvoorraad", icon: CalendarClock, tone: "neutral" },
          ]} />

          <nav aria-label="Snel naar onderdeel" className="flex flex-wrap gap-x-6 border-b text-sm">
            {[["#communication", "Werkvoorraad"], ["#planning", "Planning"], ["#execution", "Uitvoering"], ["#automation", "Beheer"]].map(([href, label], index) => (
              <a className="inline-flex min-h-10 items-center gap-2 text-muted hover:text-ink focus-visible:text-ink" href={href} key={href}>
                <span aria-hidden="true" className="text-xs tabular-nums text-brand">0{index + 1} /</span>{label}
              </a>
            ))}
          </nav>

          <section className="grid scroll-mt-32 items-start gap-5 xl:grid-cols-2" id="communication">
            <TaskInbox count={pendingTasks.length}>
                {pendingTasks.length === 0 ? <p className="text-sm text-muted">Geen open taken.</p> : null}
                <ul className="max-h-80 space-y-3 overflow-y-auto">
                  {pendingTasks.map((task) => (
                    <li key={task.id} className="border-b py-3 last:border-0 [overflow-wrap:anywhere]">
                      <div className="flex flex-wrap items-start justify-between gap-2"><div><p className="font-medium">{task.title}</p><p className="mt-1 text-sm text-muted">{task.description}</p></div><StatusBadge tone={statusTone(task.status)}>{task.status}</StatusBadge></div>
                      <p className="mt-2 text-xs text-muted">{task.sourceType} · prioriteit {task.priority} · termijn {formatDate(task.dueAt)}</p>
                      <div className="mt-3 flex gap-2">
                        {task.actionUrl ? <Link className="rounded-control px-3 py-2 text-sm font-medium text-brand hover:underline" href={task.actionUrl}>Open bron</Link> : null}
                        <Button disabled={isDemo || patchTask.isPending} size="sm" variant="secondary" type="button" onClick={() => patchTask.mutate({ id: task.id, status: "completed" })}><CheckCheck size={15} aria-hidden="true" />Afronden</Button>
                      </div>
                    </li>
                  ))}
                </ul>
                {history.length > 0 ? (
                  <details className="mt-3 border-t pt-3">
                    <summary className="cursor-pointer text-sm text-brand">Taakhistoriek · {history.length}</summary>
                    <ul className="divide-y">
                      {history.map((task) => (
                        <li key={task.id} className="flex flex-wrap items-center justify-between gap-2 py-2 text-sm [overflow-wrap:anywhere]">
                          {task.actionUrl ? <Link className="hover:underline" href={task.actionUrl}>{task.title}</Link> : task.title}
                          <StatusBadge tone={statusTone(task.status)}>{task.status}</StatusBadge>
                        </li>
                      ))}
                    </ul>
                  </details>
                ) : null}
            </TaskInbox>

            <Card>
              <CardHeader icon={<Bell aria-hidden="true" />} title="Notification hub" description="Operationele meldingen voor deze tenant." />
              <CardContent>
                <form className="flex flex-col gap-3 sm:flex-row" onSubmit={(event) => submit(event, () => createNotification.mutate())}>
                  <label className="min-w-0 flex-1 text-sm"><span className="mb-1 block font-medium">Operationele melding</span><input className="h-10 w-full rounded-control border bg-surface px-3" value={noticeMessage} onChange={(event) => setNoticeMessage(event.target.value)} minLength={2} maxLength={500} required /></label>
                  <Button className="self-end" type="submit" loading={createNotification.isPending} disabled={isDemo}>Plaatsen</Button>
                </form>
                <ul className="mt-5 max-h-80 space-y-3 overflow-y-auto">
                  {snapshot.data?.notifications.length === 0 ? <li className="text-sm text-muted">Geen notificaties.</li> : null}
                  {snapshot.data.notifications.map((notification) => (
                    <li key={notification.id} className="border-b py-3 last:border-0 [overflow-wrap:anywhere]">
                      <div className="flex flex-wrap items-start justify-between gap-2"><div><p className="font-medium">{notification.title}</p><p className="mt-1 text-sm text-muted">{notification.message}</p></div><StatusBadge tone={statusTone(notification.status)}>{notification.status}</StatusBadge></div>
                      <p className="mt-2 text-xs text-muted">{notification.templateCode} v{notification.templateVersion} · {formatDate(notification.createdAt)}</p>
                      {notification.status === "unread" ? <Button className="mt-3" disabled={isDemo} size="sm" variant="secondary" type="button" onClick={() => patchNotification.mutate({ id: notification.id, status: "read" })}>Markeer gelezen</Button> : null}
                    </li>
                  ))}
                </ul>
              </CardContent>
            </Card>
          </section>

          <section className="grid scroll-mt-32 items-start gap-5 xl:grid-cols-2" id="planning">
            <Card>
              <CardHeader icon={<Clock3 aria-hidden="true" />} title="Maintenance window" description="Kies de periode en toegestane acties." />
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
                  {snapshot.data.maintenanceWindows.map((window) => (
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
              <CardHeader icon={<CalendarClock aria-hidden="true" />} title="Schedule maken" description="Controleer de actie en het tijdstip." />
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

          <section className="grid scroll-mt-32 items-start gap-5 xl:grid-cols-2" id="execution">
            <Card>
              <CardHeader icon={<Play aria-hidden="true" />} title="Schedules &amp; occurrences" description="Geplande acties en hun laatste uitvoering." />
              <CardContent>
                {snapshot.data?.schedules.length === 0 ? <p className="text-sm text-muted">Er zijn nog geen geplande acties.</p> : null}
                <ul className="space-y-3">
                  {snapshot.data?.schedules.map((schedule) => {
                    const runs = snapshot.data?.occurrences.filter((occurrence) => occurrence.scheduleId === schedule.id) ?? [];
                    const latest = runs[0];
                    return (
                      <li key={schedule.id} className="border-b py-3 last:border-0 [overflow-wrap:anywhere]">
                        <div className="flex flex-wrap items-start justify-between gap-2">
                          <div><p className="font-medium">{schedule.name}</p><p className="mt-1 font-mono text-xs text-muted">{schedule.targetCode} v{schedule.targetVersion}</p></div>
                          <div className="flex gap-2"><StatusBadge tone={statusTone(schedule.status)}>{schedule.status}</StatusBadge>{schedule.requiresApproval ? <StatusBadge tone="warning">approval</StatusBadge> : null}</div>
                        </div>
                        <p className="mt-2 text-sm text-muted">Volgende uitvoering {formatDate(schedule.nextRunAt)}</p>
                        {latest ? (
                          <div className="mt-2 space-y-1 text-sm">
                            <p>Gepland voor {formatDate(latest.plannedFor)} · <StatusBadge tone={statusTone(latest.status)}>{latest.status}</StatusBadge></p>
                            {latest.safeMessage ? <p>{latest.safeMessage}</p> : null}
                            <details>
                              <summary className="cursor-pointer text-xs text-brand">Uitvoeringsdetails · {runs.length} in beeld</summary>
                              <ol className="max-h-60 divide-y overflow-y-auto">
                                {runs.map((run) => (
                                  <li key={run.id} className="space-y-1 py-2 text-xs">
                                    <div className="flex flex-wrap justify-between gap-2">
                                      <time dateTime={run.plannedFor}>{formatDate(run.plannedFor)}</time>
                                      <span>{run.status}</span>
                                    </div>
                                    <p className="text-muted">Poging {run.attempt}{run.completedAt ? ` · afgerond ${formatDate(run.completedAt)}` : ""}</p>
                                    {run.failureCode ? <p className="text-danger">{run.failureCode}</p> : null}
                                    {run.workflowRunId ? <Link className="text-brand hover:underline" href={`/operations/workflows/${run.workflowRunId}`}>Bekijk uitvoering</Link> : null}
                                  </li>
                                ))}
                              </ol>
                            </details>
                          </div>
                        ) : <p className="mt-2 text-xs text-muted">{schedule.lastRunAt ? `Laatste uitvoering ${formatDate(schedule.lastRunAt)}` : "Nog niet uitgevoerd."}</p>}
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
              <CardHeader icon={<UserRoundCheck aria-hidden="true" />} title="Approvals" description="Controleer de opdracht en vervaldatum. De aanvrager kan niet zelf goedkeuren." />
              <CardContent>
                {pendingApprovals.length === 0 ? <p className="text-sm text-muted">Geen openstaande goedkeuringen.</p> : null}
                <ul className="space-y-3">
                  {snapshot.data.approvals.map((approval) => (
                    <li key={approval.id}><ApprovalCard title={`${approval.targetCode} v${approval.targetVersion}`} description={`${approval.environment} · vervalt ${formatDate(approval.expiresAt)}`} status={approval.status} meta={<span className="break-all font-mono text-[11px] text-muted">intent {approval.intentHash}</span>} actions={approval.status === "pending" ? <><Button disabled={isDemo} size="sm" type="button" onClick={() => decideApproval.mutate({ id: approval.id, decision: "approved" })}><ShieldCheck size={15} aria-hidden="true" />Goedkeuren</Button><Button disabled={isDemo} size="sm" variant="danger" type="button" onClick={() => decideApproval.mutate({ id: approval.id, decision: "rejected" })}>Afwijzen</Button></> : null} /></li>
                  ))}
                </ul>
              </CardContent>
            </Card>
          </section>

          <section className="grid scroll-mt-32 items-start gap-5 xl:grid-cols-2" id="automation">
            <Card>
              <CardHeader icon={<Save aria-hidden="true" />} title="Saved views" description="Sla een weergave van open taken met hoge prioriteit op." />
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
        </>
      ) : null}
    </div>
  );
}
