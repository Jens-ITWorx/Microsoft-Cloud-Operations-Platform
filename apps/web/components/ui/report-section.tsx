import { BarChart3 } from "lucide-react";
import { type ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

export function ReportSection({ title, description, children, actions, className }: { title: string; description?: string; children: ReactNode; actions?: ReactNode; className?: string }) {
  return (
    <section className={cn("overflow-hidden rounded-card border bg-surface shadow-card", className)}>
      <header className="flex flex-col gap-3 border-b px-4 py-3 sm:flex-row sm:items-center sm:justify-between">
        <div className="flex items-start gap-3"><span className="grid size-8 shrink-0 place-items-center rounded-control bg-brand/10 text-brand"><BarChart3 size={17} aria-hidden="true" /></span><div><h2 className="font-semibold">{title}</h2>{description ? <p className="mt-1 text-xs leading-5 text-muted">{description}</p> : null}</div></div>
        {actions ? <div className="flex flex-wrap gap-2">{actions}</div> : null}
      </header>
      <div className="p-4">{children}</div>
    </section>
  );
}

