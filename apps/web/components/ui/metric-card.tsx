import type { LucideIcon } from "lucide-react";
import { cn } from "@/lib/ui/cn";

type MetricTone = "brand" | "success" | "warning" | "danger" | "governance" | "neutral";

const toneClasses: Record<MetricTone, string> = {
  brand: "text-brand",
  success: "text-success",
  warning: "text-warning",
  danger: "text-danger",
  governance: "text-governance",
  neutral: "text-muted",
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
    <article className={cn("min-w-0 border-l px-4 first:border-0", className)}>
      <div className="flex items-center gap-2">
        {Icon ? <Icon size={14} className="shrink-0 text-muted" aria-hidden="true" /> : null}
        <Label className="text-xs text-muted">{label}</Label>
      </div>
      <p className={cn("mt-1 break-words text-xl font-[400] tracking-tight tabular-nums", toneClasses[tone])}>{value}</p>
      {detail ? <p className="mt-1 text-xs text-muted">{detail}</p> : null}
    </article>
  );
}
