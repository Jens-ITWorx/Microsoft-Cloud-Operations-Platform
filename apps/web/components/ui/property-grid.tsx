import type { ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

export interface PropertyItem { label: string; value: ReactNode; technical?: boolean }

export function PropertyGrid({ items, className }: { items: PropertyItem[]; className?: string }) {
  return (
    <dl className={cn("grid gap-x-6 gap-y-5 sm:grid-cols-2 xl:grid-cols-3", className)}>
      {items.map((item) => <div className="min-w-0" key={item.label}><dt className="text-[11px] font-bold uppercase tracking-[0.1em] text-muted">{item.label}</dt><dd className={cn("mt-1 break-words text-sm", item.technical && "font-mono text-xs")}>{item.value || "—"}</dd></div>)}
    </dl>
  );
}
