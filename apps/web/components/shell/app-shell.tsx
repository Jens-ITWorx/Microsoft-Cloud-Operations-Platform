"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { AlertTriangle, Bell, Building2, ChevronDown, CircleHelp, CloudCog, FlaskConical, LogOut, Menu, Search, Settings2, Shield, UserRound } from "lucide-react";
import Link from "next/link";
import { usePathname, useRouter } from "next/navigation";
import { FormEvent, useCallback, useEffect, useRef, useState } from "react";
import { McopMark } from "@/components/brand/mcop-mark";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { StatusBadge } from "@/components/ui/status-badge";
import { ApiError, apiFetch, type OperationsPlatformSnapshot, type ProviderHealth, type SessionContext, type SetupStatus, type TenancyOverview, type TenantContext, type TenantSwitchResult } from "@/lib/api/client";
import { summarizeProviders } from "@/lib/provider-health";
import { CommandPalette } from "./command-palette";
import { HelpPanel, ProviderStatusPanel, TaskInboxPanel } from "./context-panels";
import { SidebarNavigation } from "./sidebar-navigation";
import { DisplayControls } from "./display-controls";
import { activeGroup, navigationForRoles } from "./navigation";
import type { Theme } from "./theme-control";

export function AppShell({ children, initialTheme = "system" }: { children: React.ReactNode; initialTheme?: Theme }) {
  const pathname = usePathname();
  const router = useRouter();
  const queryClient = useQueryClient();
  const [collapsed, setCollapsed] = useState(false);
  const [paletteOpen, setPaletteOpen] = useState(false);
  const [tasksOpen, setTasksOpen] = useState(false);
  const [providersOpen, setProvidersOpen] = useState(false);
  const [helpOpen, setHelpOpen] = useState(false);
  const [mobileNavOpen, setMobileNavOpen] = useState(false);
  const [selectedMode, setSelectedMode] = useState<string | null>(null);
  const [modeReason, setModeReason] = useState("");
  const [tenantTransitioning, setTenantTransitioning] = useState(false);
  const mobileNavRef = useRef<HTMLDivElement>(null);
  const isSetupRoute = pathname.startsWith("/setup");
  const isLoginRoute = pathname.startsWith("/login");
  const isRecoveryRoute = ["/offline", "/maintenance", "/forbidden"].includes(pathname);
  const isPublicRoute = isSetupRoute || isLoginRoute || isRecoveryRoute;
  const closePalette = useCallback(() => setPaletteOpen(false), []);
  const closeTasks = useCallback(() => setTasksOpen(false), []);
  const closeProviders = useCallback(() => setProvidersOpen(false), []);
  const closeHelp = useCallback(() => setHelpOpen(false), []);

  const setup = useQuery({
    queryKey: ["setup-status"],
    queryFn: ({ signal }) => apiFetch<SetupStatus>("/api/v1/setup/status", { signal }),
    refetchInterval: (query) => query.state.data?.state === "inventoryRunning" ? 1000 : false,
  });
  const platformReady = setup.data?.state === "complete";
  const session = useQuery({ queryKey: ["session"], queryFn: ({ signal }) => apiFetch<SessionContext>("/api/v1/session", { signal }), enabled: !isPublicRoute });
  const isDemo = session.data?.demo ?? false;
  const platformAccessible = platformReady || isDemo || tenantTransitioning;
  const enabled = platformAccessible && !isPublicRoute;
  const tenantQueriesEnabled = enabled && !tenantTransitioning;
  const providers = useQuery({ queryKey: ["providers"], queryFn: ({ signal }) => apiFetch<ProviderHealth[]>("/api/v1/providers", { signal }), enabled: tenantQueriesEnabled, refetchInterval: 30_000 });
  const tenancy = useQuery({ queryKey: ["tenancy", "shell"], queryFn: ({ signal }) => apiFetch<TenancyOverview>("/api/v1/tenancy", { signal }), enabled });
  const activeTenant = tenancy.data?.tenants.find((tenant) => tenant.tenantId === tenancy.data.activeTenantId);
  const hasOperationsPlatformRole = session.data?.roles.some((role) => role === "Cloud Administrator" || role === "Platform Administrator") === true;
  const canReadOperationsPlatform = hasOperationsPlatformRole
    && activeTenant?.domainScopes.includes("configuration") === true
    && activeTenant.actionScopes.includes("read");
  const operations = useQuery({ queryKey: ["operations-platform"], queryFn: ({ signal }) => apiFetch<OperationsPlatformSnapshot>("/api/v1/operations/platform", { signal }), enabled: tenantQueriesEnabled && canReadOperationsPlatform, refetchInterval: 30_000 });
  const visibleProviders = isDemo ? providers.data?.filter((provider) => provider.provider === "mock") : providers.data;
  const summary = summarizeProviders(visibleProviders);
  const providerIssues = summary.issues.length;
  const providerState = providers.error || providerIssues ? "attention" : summary.active.length ? "connected" : "unknown";
  const current = activeGroup(pathname);
  const subnav = navigationForRoles(session.data?.roles ?? []).primary.find(group => group.label === current?.label)?.items ?? [];
  const taskCount = (operations.data?.tasks.filter((task) => task.status === "open" || task.status === "inProgress").length ?? 0)
    + (operations.data?.approvals.filter((approval) => approval.status === "pending").length ?? 0);
  const mode = session.data?.context.mode ?? "read-only";
  const requestedMode = selectedMode ?? mode;
  const canManageMode = !isDemo && (session.data?.roles.includes("Cloud Administrator") || session.data?.roles.includes("Platform Administrator"));
  const canOpenPlatformSettings = session.data?.roles.includes("Platform Administrator") ?? false;

  const modeMutation = useMutation({
    mutationFn: (requested: { mode: string; reason: string | null }) => apiFetch<TenantContext>("/api/v1/context/mode", { method: "PUT", body: JSON.stringify(requested) }),
    onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: ["session"] }); setSelectedMode(null); setModeReason(""); },
  });
  const logoutMutation = useMutation({
    mutationFn: () => apiFetch<void>("/api/v1/auth/logout", { method: "POST" }),
    onSuccess: () => { queryClient.clear(); router.replace("/login"); },
  });
  const tenantSwitchMutation = useMutation({
    mutationFn: (tenantId: string) => apiFetch<TenantSwitchResult>("/api/v1/tenancy/switch", { method: "POST", body: JSON.stringify({ tenantId }) }),
    onMutate: async () => {
      setTenantTransitioning(true);
      setSelectedMode(null);
      setModeReason("");
      setPaletteOpen(false);
      setTasksOpen(false);
      setProvidersOpen(false);
      await queryClient.cancelQueries();
    },
    onSuccess: async () => {
      queryClient.removeQueries({ predicate: (query) => query.queryKey[0] !== "setup-status" });
      await Promise.allSettled([
        queryClient.fetchQuery({ queryKey: ["session"], queryFn: ({ signal }) => apiFetch<SessionContext>("/api/v1/session", { signal }) }),
        queryClient.fetchQuery({ queryKey: ["tenancy", "shell"], queryFn: ({ signal }) => apiFetch<TenancyOverview>("/api/v1/tenancy", { signal }) }),
      ]);
      router.replace("/");
      router.refresh();
    },
    onSettled: () => setTenantTransitioning(false),
  });

  useEffect(() => {
    if (!isSetupRoute && setup.data && setup.data.state !== "complete" && !session.isPending && !isDemo) router.replace("/setup");
  }, [isDemo, isSetupRoute, router, session.isPending, setup.data]);

  useEffect(() => {
    if (!isPublicRoute && platformReady && session.error instanceof ApiError && session.error.problem.status === 401) router.replace("/login");
  }, [isPublicRoute, platformReady, router, session.error]);

  useEffect(() => {
    function shortcut(event: KeyboardEvent) {
      if (tenantTransitioning || isPublicRoute) return;
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "k") { event.preventDefault(); setPaletteOpen(true); }
    }
    document.addEventListener("keydown", shortcut);
    return () => document.removeEventListener("keydown", shortcut);
  }, [isPublicRoute, tenantTransitioning]);

  useEffect(() => {
    if (!mobileNavOpen) return;
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const frame = requestAnimationFrame(() => mobileNavRef.current?.querySelector<HTMLElement>("button, a[href]")?.focus());
    function handleKeyDown(event: KeyboardEvent) {
      if (event.key === "Escape") { setMobileNavOpen(false); return; }
      if (event.key !== "Tab") return;
      const focusable = mobileNavRef.current?.querySelectorAll<HTMLElement>("a[href], button:not([disabled]), [tabindex]:not([tabindex='-1'])");
      if (!focusable?.length) return;
      const first = focusable[0];
      const last = focusable[focusable.length - 1];
      if (event.shiftKey && document.activeElement === first) { event.preventDefault(); last.focus(); }
      else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first.focus(); }
    }
    document.addEventListener("keydown", handleKeyDown);
    return () => { cancelAnimationFrame(frame); document.removeEventListener("keydown", handleKeyDown); previous?.focus(); };
  }, [mobileNavOpen]);

  if (isLoginRoute) {
    return (
      <div className="min-h-screen bg-auth-grid">
        <a href="#main" className="skip-link">Ga naar inhoud</a>
        <div className="absolute right-4 top-3 z-20"><DisplayControls initialTheme={initialTheme} /></div>
        <main id="main" className="min-h-screen">
          {children}
        </main>
      </div>
    );
  }

  if (isSetupRoute) {
    return (
      <div className="min-h-screen bg-auth-grid">
        <a href="#main" className="skip-link">Ga naar inhoud</a>
        <header className="border-b bg-shell/95 backdrop-blur-sm">
          <div className="mx-auto flex h-16 max-w-6xl items-center gap-3 px-4 sm:px-6">
            <McopMark className="text-ink" />
            <div><p className="font-bold tracking-wide">MCOP</p><p className="text-xs text-muted">Beveiligde eerste configuratie</p></div>
            <div className="ml-auto"><DisplayControls initialTheme={initialTheme} /></div>
          </div>
        </header>
        <main id="main" className="mx-auto max-w-6xl px-4 py-10 sm:px-6 lg:py-16">
          {children}
        </main>
      </div>
    );
  }

  if (isRecoveryRoute) return <>{children}</>;

  if (!platformAccessible) {
    if (setup.error instanceof ApiError) {
      return <main id="main" className="grid min-h-screen place-items-center p-6"><div className="w-full max-w-xl"><ProblemPanel problem={setup.error.problem} actionLabel="Opnieuw proberen" onAction={() => void setup.refetch()} /></div></main>;
    }
    if (setup.data && setup.data.state !== "complete" && !session.isPending) {
      return (
        <main id="main" className="grid min-h-screen place-items-center p-6">
          <div className="max-w-lg rounded-card border bg-surface p-6 text-center shadow-card">
            <AlertTriangle className="mx-auto text-warning" aria-hidden="true" />
            <h1 className="mt-4 text-xl font-semibold">Installatie vereist aandacht</h1>
            <p className="mt-2 text-sm leading-6 text-muted">De configuratie is nog niet voltooid. Hervat veilig bij de laatst bevestigde server-side stap.</p>
            <Link className="mt-5 inline-flex h-10 items-center rounded-control bg-brand px-4 text-sm font-semibold text-on-brand" href="/setup">Installatie hervatten</Link>
          </div>
        </main>
      );
    }
    return <main id="main" className="grid min-h-screen place-items-center p-6" aria-live="polite"><p className="text-sm text-muted">Installatiestatus veilig controleren…</p></main>;
  }

  return (
    <div className={`workspace min-h-screen mode-${mode}`} data-collapsed={collapsed} data-health={providerState}>
      <a href="#main" className="skip-link">Ga naar inhoud</a>
      <SidebarNavigation collapsed={collapsed} onToggle={() => setCollapsed(!collapsed)} pathname={pathname} roles={session.data?.roles} />
      {mobileNavOpen ? (
        <div aria-label="Mobiele navigatie" aria-modal="true" className="fixed inset-0 z-[70] bg-overlay md:hidden" onMouseDown={(event) => { if (event.currentTarget === event.target) setMobileNavOpen(false); }} ref={mobileNavRef} role="dialog"><SidebarNavigation mobile onNavigate={() => setMobileNavOpen(false)} pathname={pathname} roles={session.data?.roles} /></div>
      ) : null}

      <div className="workspace-body min-h-screen" inert={mobileNavOpen ? true : undefined}>
        <header className="workspace-header z-40 border-b bg-shell/95 backdrop-blur-xl">
          <div className="flex min-h-14 items-center gap-1 px-2 sm:px-5">
            <Button aria-label="Navigatie openen" className="md:hidden" onClick={() => setMobileNavOpen(true)} size="icon" type="button" variant="ghost"><Menu size={20} aria-hidden="true" /></Button>
            <Link className="flex items-center gap-2 md:hidden" href="/"><McopMark className="size-8 text-ink" /><span className="text-sm font-bold tracking-[0.08em]">MCOP</span></Link>
            <button aria-label="Globaal zoeken" className="hidden h-10 min-w-0 flex-1 items-center gap-3 rounded-control border bg-surface-raised px-3 text-left text-sm text-muted hover:border-brand/50 disabled:cursor-wait disabled:opacity-55 lg:flex lg:max-w-md" disabled={tenantTransitioning} onClick={() => setPaletteOpen(true)} type="button">
              <Search size={17} aria-hidden="true" /><span className="truncate">Zoeken</span><kbd className="ml-auto whitespace-nowrap rounded border bg-surface px-1.5 py-0.5 font-mono text-[10px]">Ctrl K</kbd>
            </button>
            <Button aria-label="Globaal zoeken" className="lg:hidden" disabled={tenantTransitioning} onClick={() => setPaletteOpen(true)} size="icon" type="button" variant="ghost"><Search size={18} aria-hidden="true" /></Button>

            <div className="ml-auto flex min-w-0 items-center gap-1.5">
              <StatusBadge className="hidden lg:inline-flex" system="environment" tone={isDemo || !session.data ? "neutral" : "success"}>{!session.data ? "Laden…" : isDemo ? "Demo" : "Actieve tenant"}</StatusBadge>
              {session.data ? <StatusBadge className="hidden sm:inline-flex" system="mode" tone={mode === "change" ? "warning" : mode === "planning" ? "attention" : "neutral"}>{mode === "read-only" ? "Alleen-lezen" : mode === "planning" ? "Planningsmodus" : "Wijzigingsmodus"}</StatusBadge> : null}
              <Button aria-label={providers.error ? "Providertoestand onbekend" : providers.data ? `Providertoestand${providerIssues ? `, ${providerIssues} met aandacht` : summary.active.length ? ", gezond" : ", geen actieve providers"}` : "Providertoestand laden"} className="relative hidden md:inline-flex" disabled={tenantTransitioning} onClick={() => setProvidersOpen(true)} size="icon" type="button" variant="ghost"><CloudCog size={18} aria-hidden="true" />{providerIssues ? <span className="absolute right-1 top-1 size-2 rounded-full bg-warning ring-2 ring-shell" /> : null}</Button>
              <Button aria-label={operations.data ? `Mijn taken${taskCount ? `, ${taskCount} open` : ", geen open taken"}` : "Mijn taken laden"} className="relative hidden md:inline-flex" disabled={tenantTransitioning || !canReadOperationsPlatform} onClick={() => setTasksOpen(true)} size="icon" type="button" variant="ghost"><Bell size={18} aria-hidden="true" />{taskCount ? <span className="absolute right-0.5 top-0.5 grid min-w-4 place-items-center rounded-full bg-brand px-1 text-[10px] font-medium text-on-brand">{taskCount > 99 ? "99+" : taskCount}</span> : null}</Button>
              <Button aria-label="Hulp openen" className="hidden sm:inline-flex" onClick={() => setHelpOpen(true)} size="icon" type="button" variant="ghost"><CircleHelp size={18} aria-hidden="true" /></Button>
              {canOpenPlatformSettings ? <Link aria-label="Platforminstellingen openen" className="hidden size-9 items-center justify-center rounded-control text-muted hover:bg-surface-raised hover:text-ink sm:inline-flex" href="/settings"><Settings2 size={18} aria-hidden="true" /></Link> : null}
              <DisplayControls initialTheme={initialTheme} />
              <div className="hidden h-9 items-center gap-2 border-l pl-3 min-[1400px]:flex"><span className="grid size-7 place-items-center rounded-full bg-governance/15 text-governance"><UserRound size={15} aria-hidden="true" /></span><span className="min-w-0 max-w-36"><span className="block truncate text-xs font-semibold">{session.data?.actor.displayName ?? "Context laden"}</span><span className="block truncate text-[10px] text-muted">{session.data?.roles[0] ?? "Rol laden"}</span></span></div>
              <Button aria-label="Afmelden" loading={logoutMutation.isPending} onClick={() => logoutMutation.mutate()} size="icon" type="button" variant="ghost"><LogOut size={17} aria-hidden="true" /></Button>
            </div>
          </div>

          <div className="context-strip flex min-h-10 flex-wrap items-center gap-2 border-t px-3 py-1 sm:gap-3 sm:px-5">
            {isDemo ? <StatusBadge className="sm:hidden" system="environment" tone="attention">Demo · alleen-lezen</StatusBadge> : null}
            {tenancy.data && tenancy.data.tenants.length > 0 ? (
              <div className="relative min-w-0">
                <Building2 className="pointer-events-none absolute left-2 top-1/2 -translate-y-1/2 text-muted" size={14} aria-hidden="true" />
                <select aria-label="Actieve tenant" className="h-8 max-w-64 appearance-none rounded-control border bg-surface py-1 pl-7 pr-7 text-xs" disabled={tenantSwitchMutation.isPending} value={tenancy.data.activeTenantId} onChange={(event) => tenantSwitchMutation.mutate(event.target.value)}>
                  {tenancy.data.tenants.map((tenant) => {
                    const label = isDemo && tenant.displayName.toLocaleLowerCase("nl-BE").includes("demo")
                      ? tenant.displayName
                      : `${tenant.displayName} · ${isDemo ? "Demo" : tenant.delegationModel}`;
                    return <option key={tenant.tenantId} value={tenant.tenantId}>{label}</option>;
                  })}
                </select>
                <ChevronDown className="pointer-events-none absolute right-2 top-1/2 -translate-y-1/2 text-muted" size={13} aria-hidden="true" />
              </div>
            ) : (
              <div aria-label="Tenantcontext" className="flex min-w-0 items-center gap-2 text-xs text-muted"><Shield size={15} aria-hidden="true" /><span className="truncate">{session.data?.context.displayName ?? "Tenantcontext laden"}</span><span aria-hidden="true">/</span><span className="font-mono">{session.data?.context.cloud ?? "Public"}</span></div>
            )}
            <form className="ml-auto flex flex-wrap items-center gap-2" onSubmit={(event: FormEvent) => { event.preventDefault(); modeMutation.mutate({ mode: requestedMode, reason: requestedMode === "change" ? modeReason : null }); }}>
              <label className="text-[10px] font-bold uppercase tracking-[0.12em] text-muted" htmlFor="operating-mode">Werkmodus</label>
              <select id="operating-mode" aria-describedby="mode-guidance" aria-label="Werkmodus" className="h-8 rounded-control border bg-surface px-2 text-xs" disabled={!canManageMode || modeMutation.isPending || tenantTransitioning} onChange={(event) => setSelectedMode(event.target.value === mode ? null : event.target.value)} value={requestedMode}>
                <option value="read-only">Alleen-lezen</option>
                {canManageMode ? <><option value="planning">Planning</option><option value="change">Wijzigen</option></> : null}
              </select>
              {requestedMode === "change" && selectedMode !== null ? <><label className="sr-only" htmlFor="mode-reason">Reden voor change</label><input className="h-8 w-44 rounded-control border bg-surface px-2 text-xs" id="mode-reason" minLength={5} onChange={(event) => setModeReason(event.target.value)} placeholder="Goedgekeurd ticket" required value={modeReason} /></> : null}
              {selectedMode !== null ? <Button loading={modeMutation.isPending} size="sm" type="submit">Toepassen</Button> : null}
              <span className="sr-only" id="mode-guidance">{isDemo ? "Demo blijft veilig alleen-lezen" : canManageMode ? "Planning voor previews · Wijzigen voor uitvoering" : "Uw rol is alleen-lezen"}</span>
            </form>
          </div>
        </header>

        {subnav.length > 1 ? <nav className="secondary-nav shell-scrollbar" aria-label="Domeinonderdelen">
          {subnav.map(item => <Link key={item.href} href={item.href} aria-current={pathname === item.href ? "page" : undefined}>{item.label}</Link>)}
        </nav> : null}
        {isDemo ? (
          <div className="hidden items-center gap-2.5 border-b border-brand/30 bg-brand/[0.07] px-3 py-2 text-xs text-ink sm:flex sm:px-5 lg:px-6" role="status">
            <FlaskConical className="shrink-0 text-brand" size={15} aria-hidden="true" />
            <p className="min-w-0"><strong className="font-semibold">Demo-omgeving</strong> · Alle gegevens zijn gesimuleerd en alleen-lezen. Er worden geen echte accounts of Microsoft-diensten benaderd.</p>
          </div>
        ) : null}

        <main id="main" aria-busy={tenantTransitioning} className="mx-auto w-full max-w-[1720px] px-4 pt-5 pb-28 sm:px-6 md:pb-10 lg:px-8 xl:pt-6">
          {session.error instanceof ApiError ? <ProblemPanel className="mb-6" problem={session.error.problem} /> : null}
          {tenancy.error instanceof ApiError ? <ProblemPanel className="mb-6" problem={tenancy.error.problem} /> : null}
          {modeMutation.error instanceof ApiError ? <ProblemPanel className="mb-6" problem={modeMutation.error.problem} /> : null}
          {logoutMutation.error instanceof ApiError ? <ProblemPanel className="mb-6" problem={logoutMutation.error.problem} /> : null}
          {tenantSwitchMutation.error instanceof ApiError ? <ProblemPanel className="mb-6" problem={tenantSwitchMutation.error.problem} /> : null}
          {tenantTransitioning ? (
            <div className="grid min-h-[45vh] place-items-center" role="status">
              <div className="rounded-card border bg-surface px-6 py-5 text-center shadow-card">
                <p className="text-sm font-semibold">Tenantcontext veilig wisselen…</p>
                <p className="mt-1 text-xs text-muted">Sessie, grants en tenantgebonden gegevens worden opnieuw gecontroleerd.</p>
              </div>
            </div>
          ) : children}
        </main>
      </div>

      <nav aria-label="Mobiele hoofdnavigatie" className="fixed inset-x-0 bottom-0 z-40 grid min-h-16 grid-cols-5 border-t border-border/70 bg-shell/95 pb-[env(safe-area-inset-bottom)] shadow-[0_-10px_30px_rgb(0_0_0/0.18)] backdrop-blur-xl md:hidden">
        {[["Start", "/", McopMark], ["Zoeken", "palette", Search], ["Taken", "tasks", Bell], ["Status", "providers", CloudCog], ["Menu", "menu", Menu]].map(([label, target, Icon]) => {
          const NavIcon = Icon as typeof Search;
          if (target === "/") {
            const active = pathname === "/";
            return <Link aria-current={active ? "page" : undefined} aria-disabled={tenantTransitioning || undefined} className={`flex flex-col items-center justify-center gap-1 text-[10px] font-semibold ${active ? "text-brand" : "text-muted"} aria-disabled:pointer-events-none aria-disabled:opacity-50`} href="/" key={label as string} onClick={(event) => { if (tenantTransitioning) event.preventDefault(); }}><McopMark className={`size-5 ${active ? "text-brand" : "text-muted"}`} /><span>{label as string}</span></Link>;
          }
          const pressed = target === "palette" ? paletteOpen : target === "tasks" ? tasksOpen : target === "providers" ? providersOpen : mobileNavOpen;
          const disabled = tenantTransitioning || (target === "tasks" && !canReadOperationsPlatform);
          return <button aria-pressed={pressed} className="relative flex flex-col items-center justify-center gap-1 text-[10px] font-semibold text-muted aria-pressed:text-brand disabled:cursor-not-allowed disabled:opacity-45" disabled={disabled} key={label as string} onClick={() => target === "palette" ? setPaletteOpen(true) : target === "tasks" ? setTasksOpen(true) : target === "providers" ? setProvidersOpen(true) : setMobileNavOpen(true)} type="button"><NavIcon size={19} aria-hidden="true" /><span>{label as string}</span>{target === "tasks" && taskCount ? <span className="absolute right-[28%] top-2 grid min-w-4 place-items-center rounded-full bg-brand px-1 text-[10px] font-medium text-on-brand">{taskCount > 99 ? "99+" : taskCount}</span> : null}{target === "providers" && providerIssues ? <span className="absolute right-[32%] top-2 size-2 rounded-full bg-warning ring-2 ring-shell" /> : null}</button>;
        })}
      </nav>

      <CommandPalette onClose={closePalette} open={paletteOpen && !tenantTransitioning} roles={session.data?.roles} />
      <TaskInboxPanel onClose={closeTasks} open={tasksOpen && canReadOperationsPlatform && !tenantTransitioning} snapshot={operations.data} />
      <ProviderStatusPanel onClose={closeProviders} open={providersOpen && !tenantTransitioning} providers={visibleProviders} />
      <HelpPanel onClose={closeHelp} open={helpOpen} />
    </div>
  );
}
