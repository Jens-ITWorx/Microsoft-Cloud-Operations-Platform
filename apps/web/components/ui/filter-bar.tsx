import { type ReactNode } from "react";
import { RotateCcw } from "lucide-react";
import { cn } from "@/lib/ui/cn";

export function FilterBar({ children, result, onReset, className, label = "Filters" }: { children: ReactNode; result?: ReactNode; onReset?: () => void; className?: string; label?: string }) {
  return (
    <section aria-label={label} className={cn("border-y py-3", className)}>
      <div className="flex flex-col gap-2 min-[1460px]:flex-row min-[1460px]:items-center">
        <div className="flex min-w-0 flex-1 flex-wrap items-center gap-2">
          {children}
        </div>
        <div className="flex shrink-0 items-center justify-between gap-3 min-[1460px]:border-l min-[1460px]:pl-3">
          {result ? <div className="text-xs font-medium text-muted">{result}</div> : <span />}
          {onReset ? (
            <button type="button" onClick={onReset} className="inline-flex h-8 items-center gap-1.5 rounded-control px-2 text-xs font-semibold text-muted hover:bg-surface-raised hover:text-ink">
              <RotateCcw size={14} aria-hidden="true" /> Reset
            </button>
          ) : null}
        </div>
      </div>
    </section>
  );
}

