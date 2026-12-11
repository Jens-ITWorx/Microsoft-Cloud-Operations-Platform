"use client";

import { TriangleAlert } from "lucide-react";
import { Button } from "@/components/ui/button";
import { type Problem } from "@/lib/api/client";
import { cn } from "@/lib/ui/cn";

export function ProblemPanel({ problem, title, detail, actionLabel, onAction, className }: { problem?: Problem; title?: string; detail?: string; actionLabel?: string; onAction?: () => void; className?: string }) {
  return (
    <div role="alert" className={cn("rounded-card border border-danger bg-danger-soft p-4 text-sm", className)}>
      <div className="flex gap-3">
        <TriangleAlert className="mt-0.5 shrink-0 text-danger" size={19} aria-hidden="true" />
        <div className="min-w-0">
          <p className="font-semibold text-danger">{problem?.title ?? title ?? "De bewerking is niet voltooid"}</p>
          <p className="mt-1 leading-6">{problem?.detail ?? detail}</p>
          {problem?.correlationId ? <p className="mt-2 font-mono text-xs text-muted">Correlatie: {problem.correlationId}</p> : null}
          {actionLabel && onAction ? <Button className="mt-3" size="sm" variant="secondary" onClick={onAction}>{actionLabel}</Button> : null}
        </div>
      </div>
    </div>
  );
}
