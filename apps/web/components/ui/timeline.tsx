import { type ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

export interface TimelineItem {
  id: string;
  title: string;
  timestamp?: string;
  description?: ReactNode;
  meta?: ReactNode;
  tone?: "brand" | "success" | "warning" | "danger" | "neutral";
}

const dotTone = { brand: "bg-brand", success: "bg-success", warning: "bg-warning", danger: "bg-danger", neutral: "bg-muted" };

export function Timeline({ items, label = "Tijdlijn", className }: { items: TimelineItem[]; label?: string; className?: string }) {
  return (
    <ol aria-label={label} className={cn("space-y-0", className)}>
      {items.map((item, index) => (
        <li key={item.id} className="grid grid-cols-[18px_minmax(0,1fr)] gap-3">
          <div className="flex flex-col items-center">
            <span className={cn("mt-1.5 size-2.5 shrink-0 rounded-full ring-4 ring-surface", dotTone[item.tone ?? "neutral"])} />
            {index < items.length - 1 ? <span className="min-h-8 w-px flex-1 bg-border" /> : null}
          </div>
          <article className="pb-5">
            <div className="flex flex-wrap items-baseline justify-between gap-2">
              <p className="text-sm font-semibold">{item.title}</p>
              {item.timestamp ? <time className="font-mono text-[11px] text-muted">{item.timestamp}</time> : null}
            </div>
            {item.description ? <div className="mt-1 text-sm leading-6 text-muted">{item.description}</div> : null}
            {item.meta ? <div className="mt-2">{item.meta}</div> : null}
          </article>
        </li>
      ))}
    </ol>
  );
}

