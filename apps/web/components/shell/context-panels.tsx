"use client";

import { Bell, CheckCircle2, Clock3, CloudCog, ExternalLink, Inbox, LifeBuoy, ShieldCheck, TriangleAlert, X } from "lucide-react";
import Link from "next/link";
import { useEffect, useRef } from "react";
import { StatusBadge } from "@/components/ui/status-badge";
import type { OperationsPlatformSnapshot, ProviderHealth } from "@/lib/api/client";
import { providerDisplayName, providerStatusLabel, providerStatusTone } from "@/lib/provider-health";
import { InlineLoading } from "@/components/ui/loading-indicators";

function SidePanel({ open, onClose, title, description, children }: { open: boolean; onClose: () => void; title: string; description: string; children: React.ReactNode }) {
  const closeRef = useRef<HTMLButtonElement>(null);
  const panelRef = useRef<HTMLElement>(null);
  useEffect(() => {
    if (!open) return;
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const frame = requestAnimationFrame(() => closeRef.current?.focus());
    function handleKeyDown(event: KeyboardEvent) {
      if (event.key === "Escape") { onClose(); return; }
      if (event.key !== "Tab") return;
      const focusable = panelRef.current?.querySelectorAll<HTMLElement>("a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex='-1'])");
      if (!focusable?.length) return;
      const first = focusable[0];
      const last = focusable[focusable.length - 1];
      if (event.shiftKey && document.activeElement === first) { event.preventDefault(); last.focus(); }
      else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first.focus(); }
    }
    document.addEventListener("keydown", handleKeyDown);
    return () => { cancelAnimationFrame(frame); document.removeEventListener("keydown", handleKeyDown); previous?.focus(); };
  }, [onClose, open]);
  if (!open) return null;
  return (
    <div className="fixed inset-0 z-[75] bg-overlay" onMouseDown={(event) => { if (event.currentTarget === event.target) onClose(); }}>
      <aside aria-label={title} aria-modal="true" className="absolute inset-y-0 right-0 flex w-full max-w-md flex-col border-l bg-surface shadow-overlay" ref={panelRef} role="dialog">
        <header className="flex items-start gap-4 border-b p-5">
          <div className="min-w-0 flex-1"><h2 className="text-lg font-semibold">{title}</h2><p className="mt-1 text-sm text-muted">{description}</p></div>
          <button aria-label={`${title} sluiten`} className="grid size-9 place-items-center rounded-control text-muted hover:bg-surface-raised hover:text-ink" onClick={onClose} ref={closeRef} type="button"><X size={18} aria-hidden="true" /></button>
        </header>
        <div className="shell-scrollbar flex-1 overflow-y-auto p-5">{children}</div>
      </aside>
    </div>
  );
}

export function ProviderStatusPanel({ open, onClose, providers }: { open: boolean; onClose: () => void; providers?: ProviderHealth[] }) {
  return (
    <SidePanel description="Providers blijven onafhankelijk; uitval van één provider schakelt cached reads of andere providers niet uit." onClose={onClose} open={open} title="Provider- en synchronisatiestatus">
      <div className="space-y-3">
        {providers?.map((provider) => (
          <article className="rounded-card border bg-surface-raised p-4" key={provider.provider}>
            <div className="flex items-start gap-3">
              <CloudCog className="mt-0.5 text-brand" size={18} aria-hidden="true" />
              <div className="min-w-0 flex-1">
                <div className="flex flex-wrap items-center justify-between gap-2"><h3 className="font-semibold">{providerDisplayName(provider.provider)}</h3><StatusBadge tone={providerStatusTone(provider.status)}>{providerStatusLabel(provider.status)}</StatusBadge></div>
                <p className="mt-2 text-xs text-muted">Gecontroleerd {new Date(provider.checkedAt).toLocaleString("nl-BE")}</p>
                {provider.lastSyncAt ? <p className="mt-1 text-xs text-muted">Laatste sync {new Date(provider.lastSyncAt).toLocaleString("nl-BE")}</p> : null}
                {provider.diagnostics?.[0] ? <p className="mt-3 border-l-2 border-warning pl-3 text-sm leading-6">{provider.diagnostics[0]}</p> : null}
              </div>
            </div>
          </article>
        ))}
        {!providers ? <InlineLoading label="Providerstatus laden…" /> : null}
      </div>
      <Link className="mt-5 inline-flex items-center gap-2 text-sm font-semibold text-brand hover:underline" href="/settings/providers" onClick={onClose}>Open volledige diagnose <ExternalLink size={15} aria-hidden="true" /></Link>
    </SidePanel>
  );
}

export function TaskInboxPanel({ open, onClose, snapshot }: { open: boolean; onClose: () => void; snapshot?: OperationsPlatformSnapshot }) {
  const tasks = snapshot?.tasks.filter((task) => task.status === "open" || task.status === "inProgress") ?? [];
  const approvals = snapshot?.approvals.filter((approval) => approval.status === "pending") ?? [];
  const notifications = snapshot?.notifications.filter((notification) => notification.status === "unread") ?? [];
  return (
    <SidePanel description="Open taken, expliciete approvals en ongelezen operationele meldingen." onClose={onClose} open={open} title="Mijn taken">
      <div className="grid grid-cols-3 gap-2" aria-label="Takensamenvatting">
        {[["Taken", tasks.length, Inbox], ["Approvals", approvals.length, Clock3], ["Meldingen", notifications.length, Bell]].map(([label, value, Icon]) => {
          const MetricIcon = Icon as typeof Inbox;
          return <div className="rounded-control border bg-surface-raised p-3 text-center" key={label as string}><MetricIcon className="mx-auto text-brand" size={17} aria-hidden="true" /><strong className="mt-2 block text-xl tabular-nums">{value as number}</strong><span className="text-[10px] uppercase tracking-wide text-muted">{label as string}</span></div>;
        })}
      </div>
      <section className="mt-6 space-y-3" aria-labelledby="task-panel-heading">
        <h3 className="text-xs font-bold uppercase tracking-[0.14em] text-muted" id="task-panel-heading">Directe aandacht</h3>
        {[...tasks.slice(0, 3)].map((task) => (
          <article className="rounded-card border p-4" key={task.id}>
            <div className="flex gap-3">{task.priority === "critical" || task.priority === "high" ? <TriangleAlert className="text-warning" size={18} aria-hidden="true" /> : <CheckCircle2 className="text-brand" size={18} aria-hidden="true" />}<div><p className="font-semibold">{task.title}</p><p className="mt-1 line-clamp-2 text-sm leading-6 text-muted">{task.description}</p><StatusBadge className="mt-3" tone={task.priority === "critical" ? "danger" : task.priority === "high" ? "attention" : "neutral"}>{{ critical: "Kritiek", high: "Hoog", normal: "Normaal", low: "Laag" }[task.priority]}</StatusBadge></div></div>
          </article>
        ))}
        {tasks.length === 0 ? <p className="rounded-card border border-dashed p-5 text-center text-sm text-muted">Geen open persoonlijke taken.</p> : null}
      </section>
      <Link className="mt-5 inline-flex items-center gap-2 text-sm font-semibold text-brand hover:underline" href="/operations" onClick={onClose}>Open taken, approvals en planning <ExternalLink size={15} aria-hidden="true" /></Link>
    </SidePanel>
  );
}

export function HelpPanel({ open, onClose }: { open: boolean; onClose: () => void }) {
  return (
    <SidePanel description="Veilige startpunten voor diagnose en dagelijkse bediening binnen de huidige tenantcontext." onClose={onClose} open={open} title="Hulp en operationele begeleiding">
      <div className="space-y-3">
        {[
          ["Providerproblemen onderzoeken", "Controleer health, permissions, freshness en capabilityredenen.", "/settings/providers", CloudCog],
          ["Taken en approvals opvolgen", "Open persoonlijke taken, schedules en expliciete beslissingen.", "/operations", LifeBuoy],
          ["Audit en wijzigingen verifiëren", "Controleer append-only events, change records en correlaties.", "/audit", ShieldCheck],
        ].map(([title, description, href, Icon]) => {
          const HelpIcon = Icon as typeof LifeBuoy;
          return (
            <Link className="flex gap-3 rounded-card border bg-surface-raised p-4 hover:border-brand/40" href={href as string} key={href as string} onClick={onClose}>
              <span className="grid size-9 shrink-0 place-items-center rounded-control bg-brand/10 text-brand"><HelpIcon size={17} aria-hidden="true" /></span>
              <span className="min-w-0"><strong className="block">{title as string}</strong><span className="mt-1 block text-sm leading-6 text-muted">{description as string}</span></span>
            </Link>
          );
        })}
      </div>
      <p className="mt-5 rounded-card border border-dashed p-4 text-xs leading-5 text-muted">De volledige operatorhandleiding blijft onderdeel van het versioned releasepakket. Deze hulp introduceert geen alternatieve security- of uitvoeringsroute.</p>
    </SidePanel>
  );
}
