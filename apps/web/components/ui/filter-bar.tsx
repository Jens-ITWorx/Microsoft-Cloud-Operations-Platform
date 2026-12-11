import { type ReactNode } from "react";
import { Filter, RotateCcw } from "lucide-react";
import { cn } from "@/lib/ui/cn";

export function FilterBar({ children, result, onReset, className, label = "Filters" }: { children: ReactNode; result?: ReactNode; onReset?: () => void; className?: string; label?: string }) {
  return (
    <section aria-label={label} className={cn("rounded-card border bg-surface p-3 shadow-card", className)}>
      <div className="flex flex-col gap-3 xl:flex-row xl:items-center">
        <div className="flex min-w-0 flex-1 flex-wrap items-center gap-2">
          <Filter size={16} className="shrink-0 text-brand" aria-hidden="true" />
          {children}
        </div>
        <div className="flex items-center justify-between gap-3 border-t pt-3 xl:border-l xl:border-t-0 xl:pl-3 xl:pt-0">
          {result ? <div className="text-xs font-medium text-muted">{result}</div> : <span />}
          {onReset ? (
            <button type="button" onClick={onReset} className="inline-flex h-8 items-center gap-1.5 rounded-control px-2 text-xs font-semibold text-muted hover:bg-surface-raised hover:text-foreground">
              <RotateCcw size={14} aria-hidden="true" /> Reset
            </button>
          ) : null}
        </div>
      </div>
    </section>
  );
}

