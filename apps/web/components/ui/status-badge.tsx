import { CircleAlert, CircleCheck, CircleHelp, CircleX } from "lucide-react";
import { ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

type Tone = "success" | "attention" | "warning" | "danger" | "neutral";

const classes: Record<Tone, string> = {
  success: "bg-success-soft text-success",
  attention: "bg-warning-soft text-warning",
  warning: "bg-warning-soft text-warning",
  danger: "bg-danger-soft text-danger",
  neutral: "bg-surface-raised text-muted border",
};

const icons: Record<Tone, typeof CircleCheck> = {
  success: CircleCheck,
  attention: CircleAlert,
  warning: CircleAlert,
  danger: CircleX,
  neutral: CircleHelp,
};

const statusLabels: Record<string, string> = {
  active: "Actief", attention: "Aandacht nodig", available: "Beschikbaar", connected: "Verbonden", connecting: "Verbinden…",
  critical: "Kritiek", dark: "Donker", degraded: "Verminderd", disabled: "Uitgeschakeld",
  experimental: "Experimenteel", failed: "Mislukt", healthy: "Gezond", high: "Hoog",
  incompatible: "Niet compatibel", live: "Live", low: "Laag", medium: "Middel",
  notConfigured: "Niet gekoppeld", readOnly: "Alleen lezen", reauthenticationRequired: "Opnieuw aanmelden",
  recent: "Recent", stale: "Verouderd", succeeded: "Geslaagd", unavailable: "Niet beschikbaar",
  unknown: "Onbekend", waiting: "Wachtend",
};

export function StatusBadge({ tone = "neutral", children, className, system }: { tone?: Tone; children: ReactNode; className?: string; system?: "health" | "risk" | "mode" | "freshness" | "capability" | "source" | "protected" | "environment" | "workflow" }) {
  const Icon = icons[tone];
  const label = typeof children === "string" ? statusLabels[children] ?? children : children;
  return <span data-status-system={system} className={cn("inline-flex items-center gap-1.5 rounded-full border border-transparent px-2 py-1 text-[11px] font-semibold leading-none", classes[tone], className)}><Icon size={12} aria-hidden="true" />{label}</span>;
}
