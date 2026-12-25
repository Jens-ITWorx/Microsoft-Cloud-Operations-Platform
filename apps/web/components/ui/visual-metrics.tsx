"use client";

import { useState, type ReactNode } from "react";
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

const fraction = new Intl.NumberFormat("nl-BE", { maximumFractionDigits: 1 });

function percentage(value: number) {
  if (value > 0 && value < 0.1) return "<0,1%";
  if (value < 100 && value > 99.9) return ">99,9%";
  if (value > 100 && value < 100.1) return ">100%";
  return `${fraction.format(value)}%`;
}

export function ProgressRing({
  label,
  value,
  detail,
  tone = "brand",
  size = "md",
}: {
  label: string;
  value: number | null;
  detail?: string;
  tone?: VisualTone;
  size?: "sm" | "md" | "lg";
}) {
  const percent = value !== null && Number.isFinite(value) && value >= 0 ? value : null;
  const radius = 42;
  const circumference = 2 * Math.PI * radius;
  const offset = circumference * (1 - Math.min(percent ?? 0, 100) / 100);
  const pixelSize = size === "lg" ? 100 : size === "sm" ? 72 : 88;

  return (
    <figure className="flex min-w-0 flex-wrap items-center gap-4">
      <div className="relative shrink-0" style={{ width: pixelSize, height: pixelSize }}>
        <svg aria-hidden="true" className="-rotate-90" viewBox="0 0 100 100">
          <circle className="text-border" cx="50" cy="50" fill="none" r={radius} stroke="currentColor" strokeWidth="3" />
          <circle
            className={cn("transition-[stroke-dashoffset] duration-700 ease-out", toneText[tone])}
            cx="50"
            cy="50"
            fill="none"
            r={radius}
            stroke="currentColor"
            strokeDasharray={circumference}
            strokeDashoffset={offset}
            strokeWidth="3"
          />
        </svg>
        <span className="absolute inset-0 grid place-items-center text-sm tabular-nums">{percent === null ? "—" : percentage(percent)}</span>
      </div>
      <figcaption className="min-w-0 flex-[1_1_100px]">
        <p className="text-sm font-medium">{label}</p>
        {percent === null ? <p className="text-xs text-muted">Geen verhouding beschikbaar</p> : null}
        {detail ? <p className="mt-1 text-xs leading-5 text-muted">{detail}</p> : null}
      </figcaption>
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
  const valid = Number.isFinite(value) && Number.isFinite(max) && value >= 0 && max >= 0;
  const percent = valid && max > 0 ? (value / max) * 100 : null;
  const overflow = valid && value > max;
  return (
    <div>
      <div className="flex flex-wrap items-center justify-between gap-x-3 gap-y-1 text-xs">
        <span className="font-medium [overflow-wrap:anywhere]">{label}</span>
        <span className={cn("tabular-nums text-muted", overflow && "text-danger")}>
          {valid ? `${value}/${max} · ${percent === null ? "geen capaciteit" : percentage(percent)}` : "Onbekend"}
        </span>
      </div>
      {percent !== null && !overflow ? (
        <div className="mt-2 h-1 bg-border" role="meter" aria-label={label} aria-valuemin={0} aria-valuemax={max} aria-valuenow={value}>
          <div className={cn("h-full", toneFill[tone])} style={{ width: `${percent}%` }} />
        </div>
      ) : null}
      {overflow ? <p className="mt-1 text-xs text-danger">{value - max} boven capaciteit</p> : null}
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
  const [picked, setPicked] = useState<string | null>(null);
  const [hover, setHover] = useState<string | null>(null);
  const total = segments.reduce((sum, segment) => sum + segment.value, 0);
  const active = segments.find((segment) => segment.label === (hover ?? picked));
  if (segments.some(({ value }) => !Number.isFinite(value) || value < 0) || total === 0) {
    return <p className={cn("text-xs text-muted", className)}>{label} · Geen verdeling beschikbaar</p>;
  }
  const summary = segments.map((segment) => `${segment.label} ${segment.value}`).join(", ");
  return (
    <div className={className} onKeyDown={(event) => {
      if (event.key === "Escape" && (picked || hover)) {
        event.stopPropagation();
        setPicked(null);
        setHover(null);
      }
    }}>
      <div className="flex flex-wrap items-center justify-between gap-x-3 gap-y-1 text-xs">
        <span className="font-medium">{label}</span>
        <span className="tabular-nums text-muted">{active ? `${active.label} · ${percentage(100 * active.value / total)} · ` : ""}{total} totaal</span>
      </div>
      <div className="flex h-6 items-center" role="img" aria-label={`${label}: ${summary}`} onPointerLeave={() => setHover(null)}>
        {segments.map((segment) => {
          const width = `${(segment.value / total) * 100}%`;
          return (
            <span key={segment.label} style={{ width }} className="flex h-full cursor-crosshair items-center" onPointerEnter={() => setHover(segment.label)}>
              <span className={cn("relative h-1 w-full", toneFill[segment.tone ?? "neutral"], active && active !== segment && "opacity-50")}>
                {active === segment && segment.value > 0 ? <span className="absolute -top-1 left-1/2 h-3 w-px bg-ink" /> : null}
              </span>
            </span>
          );
        })}
      </div>
      <div className="flex flex-wrap gap-x-4 text-xs text-muted">
        {segments.map((segment) => (
          <button type="button" key={segment.label}
            className={cn("inline-flex min-h-8 items-center gap-1.5 hover:text-ink", active === segment && "text-ink underline underline-offset-4")}
            aria-pressed={picked === segment.label}
            aria-label={`${segment.label}, ${segment.value} van ${total}, ${percentage(100 * segment.value / total)}`}
            onFocus={() => setHover(segment.label)} onBlur={() => setHover(null)}
            onPointerEnter={() => setHover(segment.label)} onPointerLeave={() => setHover(null)}
            onClick={() => { setPicked(picked === segment.label ? null : segment.label); setHover(null); }}>
            <span className={cn("h-2 w-0.5", toneFill[segment.tone ?? "neutral"])} aria-hidden="true" />
            <span>{segment.label}</span>
            <span className="tabular-nums">{segment.value}</span>
          </button>
        ))}
      </div>
    </div>
  );
}

export function SparkBars({ label, values, tone = "brand" }: { label: string; values: number[]; tone?: VisualTone }) {
  const max = Math.max(0, ...values);
  if (!max || values.some((value) => !Number.isFinite(value) || value < 0)) {
    return <p className="text-xs text-muted">{label} · Geen waarden om te tonen</p>;
  }
  return (
    <div className="flex h-16 items-end gap-1" role="img" aria-label={`${label}: ${values.join(", ")}`}>
      {values.map((value, index) => (
        <span
          key={`${label}-${index}`}
          className={cn("min-w-0 flex-1", toneFill[tone])}
          style={{ height: `${(value / max) * 100}%` }}
        />
      ))}
    </div>
  );
}
