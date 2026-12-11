import { CircleAlert, CircleCheck, CloudOff, FileQuestion, LoaderCircle, LockKeyhole, RefreshCw, TriangleAlert } from "lucide-react";
import type { ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

type StateKind = "loading" | "empty" | "stale" | "partial" | "unavailable" | "denied" | "success" | "error";

const stateConfig = {
  loading: { icon: LoaderCircle, iconClass: "text-brand animate-spin", panelClass: "border-brand/25" },
  empty: { icon: FileQuestion, iconClass: "text-muted", panelClass: "border-dashed" },
  stale: { icon: RefreshCw, iconClass: "text-warning", panelClass: "border-warning/40 bg-warning-soft/35" },
  partial: { icon: CircleAlert, iconClass: "text-warning", panelClass: "border-warning/40 bg-warning-soft/35" },
  unavailable: { icon: CloudOff, iconClass: "text-danger", panelClass: "border-danger/40 bg-danger-soft/35" },
  denied: { icon: LockKeyhole, iconClass: "text-danger", panelClass: "border-danger/40 bg-danger-soft/35" },
  success: { icon: CircleCheck, iconClass: "text-success", panelClass: "border-success/35 bg-success-soft/35" },
  error: { icon: TriangleAlert, iconClass: "text-danger", panelClass: "border-danger/40 bg-danger-soft/35" },
} satisfies Record<StateKind, { icon: typeof CircleAlert; iconClass: string; panelClass: string }>;

interface StatePanelProps {
  kind: StateKind;
  title: string;
  description: string;
  action?: ReactNode;
  detail?: ReactNode;
  compact?: boolean;
  className?: string;
}
export function StatePanel({ kind, title, description, action, detail, compact = false, className }: StatePanelProps) {
  const config = stateConfig[kind];
  const Icon = config.icon;
  return (
    <section aria-live={kind === "loading" ? "polite" : undefined} className={cn("rounded-card border bg-surface", config.panelClass, compact ? "p-4" : "p-6 sm:p-8", className)} role={kind === "error" || kind === "unavailable" || kind === "denied" ? "alert" : "status"}>
      <div className={cn(compact ? "grid grid-cols-[2.5rem_minmax(0,1fr)] items-start gap-x-4 gap-y-3 sm:flex sm:items-center" : "flex flex-col items-start gap-4 text-left sm:flex-row sm:items-center")}>
        <span className="grid size-10 shrink-0 place-items-center rounded-control bg-surface-raised"><Icon className={config.iconClass} size={20} aria-hidden="true" /></span>
        <div className="min-w-0 flex-1"><h2 className="font-semibold">{title}</h2><p className="mt-1 text-sm leading-6 text-muted">{description}</p>{detail ? <div className="mt-3 text-xs text-muted">{detail}</div> : null}</div>
        {action ? <div className={cn("shrink-0", compact && "col-start-2 sm:ml-auto")}>{action}</div> : null}
      </div>
    </section>
  );
}
