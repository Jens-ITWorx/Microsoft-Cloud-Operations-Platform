import { StatusBadge } from "@/components/ui/status-badge";

function toneFor(value: string): "success" | "attention" | "warning" | "danger" | "neutral" {
  const normalized = value.toLowerCase();
  if (["healthy", "gezond", "available", "active", "live", "recent", "complete", "succeeded", "connected"].includes(normalized)) return "success";
  if (["critical", "high", "blocked", "protected", "failed", "unavailable", "expired"].includes(normalized)) return "danger";
  if (["warning", "medium", "stale", "partial", "degraded", "readonly", "read-only", "planning", "experimental"].includes(normalized)) return "attention";
  return "neutral";
}

interface SemanticBadgeProps { value: string; label?: string; className?: string }

export function HealthBadge({ value, label, className }: SemanticBadgeProps) { return <StatusBadge className={className} system="health" tone={toneFor(value)}>{label ?? value}</StatusBadge>; }
export function RiskBadge({ value, label, className }: SemanticBadgeProps) { return <StatusBadge className={className} system="risk" tone={toneFor(value)}>{label ?? value}</StatusBadge>; }
export function FreshnessBadge({ value, label, className }: SemanticBadgeProps) { return <StatusBadge className={className} system="freshness" tone={toneFor(value)}>{label ?? value}</StatusBadge>; }
export function CapabilityBadge({ value, label, className }: SemanticBadgeProps) { return <StatusBadge className={className} system="capability" tone={toneFor(value)}>{label ?? value}</StatusBadge>; }
export function SourceOfAuthorityBadge({ value, label, className }: SemanticBadgeProps) { return <StatusBadge className={className} system="source" tone="neutral">{label ?? value}</StatusBadge>; }
export function ProtectedObjectBadge({ value = "protected", label = "Beschermd", className }: Partial<SemanticBadgeProps>) { return <StatusBadge className={className} system="protected" tone="danger">{label ?? value}</StatusBadge>; }
export function EnvironmentBadge({ value, label, className }: SemanticBadgeProps) { return <StatusBadge className={className} system="environment" tone={value === "production" ? "warning" : "neutral"}>{label ?? value}</StatusBadge>; }
export function WorkflowStateBadge({ value, label, className }: SemanticBadgeProps) { return <StatusBadge className={className} system="workflow" tone={toneFor(value)}>{label ?? value}</StatusBadge>; }
