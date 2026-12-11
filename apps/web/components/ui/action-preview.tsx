import { ArrowRight, CheckCircle2, ShieldAlert } from "lucide-react";
import { type ReactNode } from "react";
import { StatusBadge } from "@/components/ui/status-badge";
import { cn } from "@/lib/ui/cn";

export interface PreviewCheck {
  label: string;
  value: string;
  passed: boolean;
}

export function BeforeAfterDiff({ before, after, label = "Statuswijziging" }: { before: ReactNode; after: ReactNode; label?: string }) {
  return (
    <div aria-label={label} className="grid items-stretch gap-2 sm:grid-cols-[1fr_auto_1fr] sm:items-center">
      <div className="rounded-control border bg-surface p-3"><p className="text-[11px] font-bold uppercase tracking-[0.06em] text-muted">Huidig</p><div className="mt-1 text-sm font-semibold">{before}</div></div>
      <ArrowRight size={18} className="mx-auto rotate-90 text-muted sm:rotate-0" aria-hidden="true" />
      <div className="rounded-control border border-brand/40 bg-brand/5 p-3"><p className="text-[11px] font-bold uppercase tracking-[0.06em] text-brand">Beoogd</p><div className="mt-1 text-sm font-semibold">{after}</div></div>
    </div>
  );
}

export function ImpactSummary({ items }: { items: Array<{ label: string; value: ReactNode }> }) {
  return (
    <dl className="grid gap-2 sm:grid-cols-2 xl:grid-cols-4">
      {items.map((item) => <div key={item.label} className="rounded-control border bg-surface p-3"><dt className="text-[11px] font-bold uppercase tracking-[0.06em] text-muted">{item.label}</dt><dd className="mt-1 text-sm font-semibold">{item.value}</dd></div>)}
    </dl>
  );
}

export function ConfirmationGate({ title = "Pre-execution checks", checks, children }: { title?: string; checks: PreviewCheck[]; children?: ReactNode }) {
  const allPassed = checks.every((check) => check.passed);
  return (
    <section className={cn("rounded-control border p-3", allPassed ? "bg-success-soft/30" : "border-danger/50 bg-danger-soft/30")}>
      <div className="flex items-center justify-between gap-3"><h3 className="text-sm font-semibold">{title}</h3><StatusBadge tone={allPassed ? "success" : "danger"}>{allPassed ? "alle checks geslaagd" : "geblokkeerd"}</StatusBadge></div>
      <ul className="mt-3 grid gap-2 sm:grid-cols-2">
        {checks.map((check) => <li key={check.label} className="flex items-start gap-2 text-xs"><CheckCircle2 size={14} className={check.passed ? "text-success" : "text-danger"} aria-hidden="true" /><span><strong>{check.label}</strong><span className="text-muted"> · {check.value}</span></span></li>)}
      </ul>
      {children ? <div className="mt-3 border-t pt-3">{children}</div> : null}
    </section>
  );
}

export function TypedConfirmation({ expected, value, onChange, label }: { expected: string; value: string; onChange: (value: string) => void; label?: string }) {
  return (
    <label className="block rounded-control border border-warning/40 bg-warning-soft/30 p-3">
      <span className="inline-flex items-center gap-2 text-sm font-semibold"><ShieldAlert size={16} className="text-warning" aria-hidden="true" />{label ?? <>Typ exact: <span className="font-mono">{expected}</span></>}</span>
      <input value={value} onChange={(event) => onChange(event.target.value)} className="mt-2 h-10 w-full rounded-control border bg-surface px-3 font-mono text-sm" autoComplete="off" />
    </label>
  );
}

export function ActionPreview({ title = "Actiepreview", status, summary, beforeAfter, impact, checks, children, className }: { title?: string; status: string; summary: ReactNode; beforeAfter?: ReactNode; impact?: ReactNode; checks?: PreviewCheck[]; children?: ReactNode; className?: string }) {
  const blocked = status.toLowerCase() === "blocked";
  return (
    <section aria-label={title} className={cn("overflow-hidden rounded-card border bg-surface shadow-card", blocked && "border-danger", className)}>
      <header className="flex items-center justify-between gap-3 border-b px-4 py-3"><h2 className="font-semibold">{title}</h2><StatusBadge tone={blocked ? "danger" : "success"}>{status}</StatusBadge></header>
      <div className="space-y-4 p-4"><div className="text-sm leading-6 text-muted">{summary}</div>{beforeAfter}{impact}{checks ? <ConfirmationGate checks={checks} /> : null}{children}</div>
    </section>
  );
}
