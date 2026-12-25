import { AlertTriangle, CheckSquare2, ClipboardCheck, FileSearch, Siren, Workflow } from "lucide-react";
import { type ReactNode } from "react";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { StatusBadge } from "@/components/ui/status-badge";
import { cn } from "@/lib/ui/cn";

interface OperationalCardProps {
  title: string;
  description?: string;
  status?: string;
  meta?: ReactNode;
  children?: ReactNode;
  actions?: ReactNode;
  className?: string;
}

function tone(status?: string): "success" | "attention" | "danger" | "neutral" {
  if (!status) return "neutral";
  const normalized = status.toLowerCase();
  if (["critical", "high", "failed", "blocked"].includes(normalized)) return "danger";
  if (["medium", "warning", "pending", "assigned", "inprogress", "open"].includes(normalized)) return "attention";
  if (["healthy", "succeeded", "resolved", "approved", "closed"].includes(normalized)) return "success";
  return "neutral";
}

function OperationalCard({ title, description, status, meta, children, actions, className, icon }: OperationalCardProps & { icon: ReactNode }) {
  return (
    <Card className={className}>
      <CardHeader icon={icon} title={title} description={description} />
      <CardContent className="space-y-3">
        {status || meta ? <div className="flex flex-wrap items-center justify-between gap-2">{status ? <StatusBadge tone={tone(status)}>{status}</StatusBadge> : <span />}{meta}</div> : null}
        {children}
        {actions ? <div className="flex flex-wrap gap-2 border-t pt-3">{actions}</div> : null}
      </CardContent>
    </Card>
  );
}

export function EvidenceCard(props: OperationalCardProps) { return <OperationalCard {...props} icon={<FileSearch aria-hidden="true" />} />; }
export function ApprovalCard(props: OperationalCardProps) { return <OperationalCard {...props} icon={<ClipboardCheck aria-hidden="true" />} />; }

export function IncidentCard({ title, description, status, meta, selected = false, onSelect, className }: OperationalCardProps & { selected?: boolean; onSelect: () => void }) {
  return (
    <button type="button" aria-pressed={selected} onClick={onSelect} className={cn("w-full rounded-card border bg-surface-raised p-4 text-left transition hover:border-brand/50", selected && "bg-surface ring-1 ring-brand", className)}>
      <span className="flex items-start gap-3">
        <span className="grid size-8 shrink-0 place-items-center rounded-control bg-brand/10 text-brand"><Siren size={17} aria-hidden="true" /></span>
        <span className="min-w-0 flex-1">
          <span className="flex flex-wrap items-center justify-between gap-2"><strong>{title}</strong><span className="flex flex-wrap gap-2">{status ? <StatusBadge tone={tone(status)}>{status}</StatusBadge> : null}{meta}</span></span>
          {description ? <span className="mt-2 block text-sm leading-6 text-muted">{description}</span> : null}
        </span>
      </span>
    </button>
  );
}

export function FindingCard({ title, severity, code, detail, action }: { title: string; severity: string; code: string; detail?: ReactNode; action?: ReactNode }) {
  return (
    <article className="flex flex-col gap-3 px-5 py-4 sm:flex-row sm:items-center">
      <span className="grid size-9 shrink-0 place-items-center rounded-control bg-danger-soft text-danger"><AlertTriangle size={17} aria-hidden="true" /></span>
      <div className="min-w-0 flex-1"><div className="flex flex-wrap items-center gap-2"><StatusBadge system="risk" tone={tone(severity)}>{severity}</StatusBadge><span className="font-mono text-xs text-muted">{code}</span></div><h3 className="mt-2 font-semibold">{title}</h3>{detail ? <div className="mt-1 text-xs text-muted">{detail}</div> : null}</div>
      {action ? <div className="shrink-0">{action}</div> : null}
    </article>
  );
}

export function JobProgress({ label, status, current, total, detail, className }: { label: string; status: string; current: number; total: number; detail?: ReactNode; className?: string }) {
  const percentage = total > 0 && current >= 0 && current <= total ? Math.round((current / total) * 100) : null;
  return (
    <section data-running={status === "running"} aria-label={label} className={cn("rounded-control border bg-surface-raised p-3", className)}>
      <div className="flex items-center justify-between gap-3"><span className="inline-flex items-center gap-2 text-sm font-semibold"><Workflow size={16} className="text-brand" aria-hidden="true" />{label}</span><StatusBadge tone={tone(status)}>{status}</StatusBadge></div>
      {percentage !== null ? <progress className="mt-3 h-1 w-full accent-success" aria-label={label} value={current} max={total} /> : null}
      <div className="mt-2 flex items-center justify-between gap-3 text-xs text-muted"><span className="font-mono tabular-nums">{percentage === null ? "Aantal stappen onbekend" : `${current}/${total} · ${percentage}%`}</span>{detail}</div>
    </section>
  );
}

export function TaskInbox({ count, children, className }: { count: number; children: ReactNode; className?: string }) {
  return <section aria-label="Mijn taken" className={cn("rounded-card border bg-surface shadow-card", className)}><header className="flex items-center justify-between border-b px-4 py-3"><h2 className="inline-flex items-center gap-2 font-semibold"><CheckSquare2 size={17} className="text-brand" aria-hidden="true" />Mijn taken</h2><StatusBadge tone={count ? "attention" : "success"}>{count} open</StatusBadge></header><div className="p-4">{children}</div></section>;
}
