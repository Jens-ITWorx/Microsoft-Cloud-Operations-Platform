import { CircleAlert, CircleCheck, Minus, CircleX } from "lucide-react";
import { ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

type Tone = "success" | "attention" | "warning" | "danger" | "neutral";

const classes: Record<Tone, string> = {
  success: "text-success",
  attention: "text-brand",
  warning: "text-warning",
  danger: "text-danger",
  neutral: "text-muted",
};

const icons: Record<Tone, typeof CircleCheck> = {
  success: CircleCheck,
  attention: CircleAlert,
  warning: CircleAlert,
  danger: CircleX,
  neutral: Minus,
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
  return <span data-status-system={system} className={cn("inline-flex max-w-full items-center gap-1.5 py-0.5 text-xs font-medium leading-4 [&>svg]:shrink-0", classes[tone], className)}><Icon size={12} aria-hidden="true" />{label}</span>;
}
