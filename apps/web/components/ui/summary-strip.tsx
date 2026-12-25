import { MetricCard } from "./metric-card";
import type { ComponentProps } from "react";
import { cn } from "@/lib/ui/cn";

type SummaryItem = ComponentProps<typeof MetricCard>;

export function SummaryStrip({ items, label = "Operationele kernmetrics", className }: { items: SummaryItem[]; label?: string; className?: string }) {
  return (
    <section aria-label={label} className={cn("grid grid-cols-2 gap-y-3 border-y py-3 sm:grid-cols-3 xl:grid-cols-4", className)}>
      {items.map((item) => <MetricCard key={item.label} {...item} tone={item.tone ?? "brand"} />)}
    </section>
  );
}
