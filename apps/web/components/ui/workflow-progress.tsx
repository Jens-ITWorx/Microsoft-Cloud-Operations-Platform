import { Check, Circle, Clock3, LoaderCircle, SkipForward, X } from "lucide-react";
import { cn } from "@/lib/ui/cn";

export interface WorkflowProgressStep {
  id: string;
  label: string;
  detail?: string;
  status: "pending" | "waiting" | "running" | "succeeded" | "failed" | "skipped";
}

export function WorkflowProgress({ steps, label = "Workflowvoortgang", className }: { steps: WorkflowProgressStep[]; label?: string; className?: string }) {
  return (
    <ol aria-label={label} className={cn("grid gap-y-3 sm:grid-cols-2 xl:grid-cols-4", className)}>
      {steps.map((step, index) => {
        const Icon = step.status === "succeeded" ? Check : step.status === "failed" ? X : step.status === "waiting" ? Clock3 : step.status === "skipped" ? SkipForward : step.status === "running" ? LoaderCircle : Circle;
        return (
          <li key={step.id} data-running={step.status === "running"} aria-current={step.status === "running" || step.status === "waiting" ? "step" : undefined}
            className={cn("relative border-l py-2 pl-3 pr-2", step.status === "running" && "border-success", step.status === "waiting" && "border-brand", step.status === "failed" && "border-danger")}>
            <div className="flex items-start gap-3">
              <span className={cn("grid size-5 shrink-0 place-items-center text-muted", step.status === "succeeded" && "border-success text-success", step.status === "failed" && "border-danger text-danger", step.status === "running" && "text-success", step.status === "waiting" && "text-brand")}>
                <Icon size={14} className={step.status === "running" ? "animate-spin" : undefined} aria-hidden="true" />
              </span>
              <div className="min-w-0">
                <p className="text-xs font-bold uppercase tracking-[0.06em] text-muted">Stap {index + 1} · {{ pending: "Gepland", running: "Bezig", waiting: "Wacht", skipped: "Overgeslagen", succeeded: "Voltooid", failed: "Gestopt" }[step.status]}</p>
                <p className="mt-0.5 text-sm font-semibold">{step.label}</p>
                {step.detail ? <p className="mt-1 text-xs leading-5 text-muted">{step.detail}</p> : null}
              </div>
            </div>
          </li>
        );
      })}
    </ol>
  );
}

