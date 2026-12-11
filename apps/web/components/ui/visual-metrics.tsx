import type { CSSProperties, ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

type VisualTone = "brand" | "success" | "warning" | "danger" | "governance" | "neutral";

const toneText: Record<VisualTone, string> = {
  brand: "text-brand",
  success: "text-success",
  warning: "text-warning",
  danger: "text-danger",
  governance: "text-governance",
  neutral: "text-muted",
};

const toneSoft: Record<VisualTone, string> = {
  brand: "bg-brand/10",
  success: "bg-success-soft",
  warning: "bg-warning-soft",
  danger: "bg-danger-soft",
  governance: "bg-governance/10",
  neutral: "bg-surface-raised",
};

const toneFill: Record<VisualTone, string> = {
  brand: "bg-brand",
  success: "bg-success",
  warning: "bg-warning",
  danger: "bg-danger",
  governance: "bg-governance",
  neutral: "bg-muted",
};

function clampPercent(value: number): number {
  if (!Number.isFinite(value)) return 0;
  return Math.min(100, Math.max(0, value));
}

export function ProgressRing({
  label,
  value,
  detail,
  tone = "brand",
  size = "md",
}: {
  label: string;
  value: number;
  detail?: string;
  tone?: VisualTone;
  size?: "sm" | "md" | "lg";
}) {
  const percent = clampPercent(value);
  const radius = 42;
  const circumference = 2 * Math.PI * radius;
  const offset = circumference * (1 - percent / 100);
  const pixelSize = size === "lg" ? 132 : size === "sm" ? 88 : 108;

  return (
    <figure className="flex items-center gap-4">
      <div className="relative shrink-0" style={{ width: pixelSize, height: pixelSize }}>
        <svg aria-hidden="true" className="-rotate-90" viewBox="0 0 100 100">
          <circle className="text-surface-sunken" cx="50" cy="50" fill="none" r={radius} stroke="currentColor" strokeWidth="8" />
          <circle
            className={cn("transition-[stroke-dashoffset] duration-700 ease-out", toneText[tone])}
            cx="50"
            cy="50"
            fill="none"
            r={radius}
            stroke="currentColor"
            strokeDasharray={circumference}
            strokeDashoffset={offset}
            strokeLinecap="round"
            strokeWidth="8"
          />
        </svg>
        <figcaption className="absolute inset-0 grid place-items-center text-center">
          <span className="font-mono text-xl font-semibold tabular-nums">{Math.round(percent)}%</span>
          <span className="sr-only">{label}: {Math.round(percent)} procent</span>
        </figcaption>
      </div>
      <div className="min-w-0">
        <p className="text-sm font-semibold">{label}</p>
        {detail ? <p className="mt-1 text-xs leading-5 text-muted">{detail}</p> : null}
      </div>
    </figure>
  );
}

export function VisualMetricCard({
  label,
  value,
  detail,
  percent,
  tone = "brand",
  children,
}: {
  label: string;
  value: string | number;
  detail?: string;
  percent: number;
  tone?: VisualTone;
  children?: ReactNode;
}) {
  return (
    <article className={cn("surface-interactive rounded-card border border-border/70 bg-surface p-4 shadow-card sm:p-5", toneSoft[tone])}>
      <div className="flex items-center justify-between gap-4">
        <div className="min-w-0">
          <p className="text-xs font-medium text-muted">{label}</p>
          <p className="mt-2 text-2xl font-semibold tabular-nums tracking-[-0.03em]">{value}</p>
          {detail ? <p className="mt-1 text-xs leading-5 text-muted">{detail}</p> : null}
        </div>
        <ProgressRing label={label} value={percent} tone={tone} size="sm" />
      </div>
      {children ? <div className="mt-4">{children}</div> : null}
    </article>
  );
}

export function CapacityBar({
  label,
  value,
  max,
  detail,
  tone = "brand",
}: {
  label: string;
  value: number;
  max: number;
  detail?: string;
  tone?: VisualTone;
}) {
  const percent = max > 0 ? clampPercent((value / max) * 100) : 0;
  return (
    <div>
      <div className="flex items-center justify-between gap-3 text-xs">
        <span className="font-semibold">{label}</span>
        <span className="font-mono tabular-nums text-muted">{value}/{max} · {Math.round(percent)}%</span>
      </div>
      <div className="mt-2 h-2 overflow-hidden rounded-full bg-surface-sunken" role="meter" aria-label={label} aria-valuemin={0} aria-valuemax={max} aria-valuenow={value}>
        <div className={cn("h-full rounded-full", toneFill[tone])} style={{ width: `${percent}%` }} />
      </div>
      {detail ? <p className="mt-1 text-xs leading-5 text-muted">{detail}</p> : null}
    </div>
  );
}

export interface DistributionSegment {
  label: string;
  value: number;
  tone?: VisualTone;
}

export function DistributionBar({ label, segments, className }: { label: string; segments: DistributionSegment[]; className?: string }) {
  const total = segments.reduce((sum, segment) => sum + Math.max(0, segment.value), 0);
  return (
    <div className={className}>
      <div className="flex items-center justify-between gap-3 text-xs">
        <span className="font-semibold">{label}</span>
        <span className="font-mono tabular-nums text-muted">{total} totaal</span>
      </div>
      <div className="mt-2 flex h-2 overflow-hidden rounded-full bg-surface-sunken" role="img" aria-label={`${label}: ${segments.map((segment) => `${segment.label} ${segment.value}`).join(", ")}`}>
        {segments.map((segment) => {
          const width = total > 0 ? `${(Math.max(0, segment.value) / total) * 100}%` : "0%";
          return <span key={segment.label} className={cn("h-full", toneFill[segment.tone ?? "neutral"])} style={{ width }} />;
        })}
      </div>
      <div className="mt-3 flex flex-wrap gap-x-4 gap-y-2 text-xs text-muted">
        {segments.map((segment) => (
          <span key={segment.label} className="inline-flex items-center gap-1.5">
            <span className={cn("size-2 rounded-full", toneFill[segment.tone ?? "neutral"])} aria-hidden="true" />
            <span>{segment.label}</span>
            <span className="font-mono tabular-nums">{segment.value}</span>
          </span>
        ))}
      </div>
    </div>
  );
}

export function SparkBars({ label, values, tone = "brand" }: { label: string; values: number[]; tone?: VisualTone }) {
  const max = Math.max(1, ...values);
  return (
    <div className="flex h-16 items-end gap-1" role="img" aria-label={`${label}: ${values.join(", ")}`}>
      {values.map((value, index) => (
        <span
          key={`${label}-${index}`}
          className={cn("min-w-2 flex-1 rounded-t-sm", toneFill[tone])}
          style={{ height: `${Math.max(8, (value / max) * 100)}%`, opacity: 0.35 + (value / max) * 0.65 } as CSSProperties}
        />
      ))}
    </div>
  );
}
