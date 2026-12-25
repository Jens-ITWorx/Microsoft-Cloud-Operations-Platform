import type { LucideIcon } from "lucide-react";
import type { ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

interface ObjectHeaderProps {
  title: string;
  subtitle?: string;
  technicalId?: string;
  icon: LucideIcon;
  badges?: ReactNode;
  actions?: ReactNode;
  className?: string;
}
export function ObjectHeader({ title, subtitle, technicalId, icon: Icon, badges, actions, className }: ObjectHeaderProps) {
  return (
    <header className={cn("flex flex-col gap-4 pb-1 lg:flex-row lg:items-start lg:justify-between", className)}>
      <div className="flex min-w-0 items-start gap-4">
        <span className="mt-1.5 text-brand"><Icon size={23} aria-hidden="true" /></span>
        <div className="min-w-0"><h1 className="text-3xl font-[350] tracking-tight">{title}</h1>{subtitle ? <p className="mt-1 text-sm text-muted">{subtitle}</p> : null}{technicalId ? <details className="mt-2 text-xs text-muted"><summary className="cursor-pointer">Object-ID</summary><code className="select-all break-all">{technicalId}</code></details> : null}{badges ? <div className="mt-3 flex flex-wrap gap-2">{badges}</div> : null}</div>
      </div>
      {actions ? <div className="flex shrink-0 flex-wrap gap-2">{actions}</div> : null}
    </header>
  );
}
