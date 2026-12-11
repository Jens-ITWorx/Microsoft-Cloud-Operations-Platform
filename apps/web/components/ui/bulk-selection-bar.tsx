import { X } from "lucide-react";
import { type ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

export function BulkSelectionBar({ count, children, onClear, className }: { count: number; children: ReactNode; onClear: () => void; className?: string }) {
  if (count === 0) return null;
  return <div role="region" aria-label="Bulkselectie" className={cn("sticky bottom-3 z-20 flex flex-wrap items-center justify-between gap-3 rounded-card border border-brand/40 bg-surface p-3 shadow-overlay", className)}><p className="text-sm font-semibold">{count} objecten geselecteerd</p><div className="flex flex-wrap items-center gap-2">{children}<button type="button" onClick={onClear} className="grid size-8 place-items-center rounded-control border hover:bg-surface-raised" aria-label="Selectie wissen"><X size={15} aria-hidden="true" /></button></div></div>;
}

