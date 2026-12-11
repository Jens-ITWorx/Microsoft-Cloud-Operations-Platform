import { LoaderCircle } from "lucide-react";
import { cn } from "@/lib/ui/cn";

interface LoadingIndicatorProps {
  /** Wat er geladen wordt; wordt door schermlezers voorgelezen. */
  label: string;
  className?: string;
}

/**
 * Inline laadmelding binnen een bestaande kaart of sectie.
 * Draagt altijd role="status" en aria-live, zodat de wachtstatus ook zonder
 * zicht op de spinner wordt aangekondigd.
 */
export function InlineLoading({ label, className }: LoadingIndicatorProps) {
  return (
    <p role="status" aria-live="polite" className={cn("flex items-center gap-2 text-sm text-muted", className)}>
      <LoaderCircle aria-hidden="true" className="size-4 shrink-0 animate-spin text-brand" />
      {label}
    </p>
  );
}

/**
 * Laadmelding die een volledig scherm- of sectiegebied vult, met dezelfde
 * kaartomlijsting als de inhoud die erop volgt.
 */
export function PanelLoading({ label, className }: LoadingIndicatorProps) {
  return (
    <div role="status" aria-live="polite" className={cn("flex items-center gap-3 rounded-card border bg-surface p-6 text-muted", className)}>
      <LoaderCircle aria-hidden="true" className="size-4 shrink-0 animate-spin text-brand" />
      <span className="text-sm">{label}</span>
    </div>
  );
}
