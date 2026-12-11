import { ShieldCheck } from "lucide-react";
import { type ReactNode } from "react";
import { StatusBadge } from "@/components/ui/status-badge";
import { cn } from "@/lib/ui/cn";

export function CapabilityNotice({ availability, reason, children, className }: { availability: string; reason?: string; children?: ReactNode; className?: string }) {
  const unavailable = availability.toLowerCase() === "unavailable";
  const readOnly = ["readonly", "read-only"].includes(availability.toLowerCase());
  return (
    <section className={cn("rounded-control border bg-surface-raised p-3", unavailable && "border-danger/50", className)}>
      <div className="flex items-center justify-between gap-3">
        <span className="inline-flex items-center gap-2 text-sm font-semibold"><ShieldCheck size={16} className="text-brand" aria-hidden="true" />Capability</span>
        <StatusBadge system="capability" tone={unavailable ? "danger" : readOnly ? "attention" : "success"}>{availability}</StatusBadge>
      </div>
      {reason ? <p className="mt-2 text-xs leading-5 text-muted">{reason}</p> : null}
      {children ? <div className="mt-3 border-t pt-3">{children}</div> : null}
    </section>
  );
}

