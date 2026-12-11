import type { LucideIcon } from "lucide-react";
import { cn } from "@/lib/ui/cn";

type MetricTone = "brand" | "success" | "warning" | "danger" | "governance" | "neutral";

const toneClasses: Record<MetricTone, string> = {
  brand: "text-brand bg-brand/10",
  success: "text-success bg-success-soft",
  warning: "text-warning bg-warning-soft",
  danger: "text-danger bg-danger-soft",
  governance: "text-governance bg-governance/10",
  neutral: "text-muted bg-surface-raised",
};

interface MetricCardProps {
  label: string;
  value: string | number;
  detail?: string;
  icon?: LucideIcon;
  heading?: boolean;
  tone?: MetricTone;
  className?: string;
}
export function MetricCard({ label, value, detail, icon: Icon, heading = false, tone = "brand", className }: MetricCardProps) {
  const Label = heading ? "h2" : "p";
  return (
    <article className={cn("min-w-0 rounded-card border border-border/80 bg-surface px-3.5 py-4 shadow-card sm:p-5", className)}>
      <div className="flex items-center gap-2">
        {Icon ? <span className={cn("grid size-7 shrink-0 place-items-center rounded-md sm:size-8", toneClasses[tone])}>
          <Icon size={15} aria-hidden="true" />
        </span> : null}
        <Label className="min-w-0 break-words text-xs font-semibold leading-tight text-muted">{label}</Label>
      </div>
      <p className="mt-3 break-words text-2xl font-semibold leading-tight tracking-tight tabular-nums sm:text-3xl">{value}</p>
      {detail ? <p className="mt-2 text-xs leading-relaxed text-muted">{detail}</p> : null}
    </article>
  );
}
