import type { ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

interface PageHeaderProps {
  eyebrow?: string;
  title: string;
  description?: ReactNode;
  actions?: ReactNode;
  metadata?: ReactNode;
  visual?: ReactNode;
  className?: string;
}
export function PageHeader({ eyebrow, title, description, actions, metadata, visual, className }: PageHeaderProps) {
  return (
    <header className={cn("page-heading flex flex-wrap items-end justify-between gap-x-6 gap-y-3", className)}>
      <div className="min-w-0 max-w-full">
        {eyebrow ? <p className="text-[11px] font-semibold uppercase tracking-[0.16em] text-brand">{eyebrow}</p> : null}
        <h1 className="mt-1 text-[1.65rem] font-[350] leading-tight tracking-[-0.035em] xl:text-[2rem]">{title}</h1>
        {description ? <p className="mt-1 max-w-3xl text-sm leading-5 text-muted">{description}</p> : null}
        {metadata ? <div className="mt-2 flex flex-wrap items-center gap-x-4 gap-y-2 text-xs text-muted">{metadata}</div> : null}
      </div>
      {visual || actions ? (
        <div className="flex w-full max-w-full flex-col items-stretch gap-4 sm:w-auto sm:items-end">
          {visual ? <div className="hidden w-[23rem] xl:block">{visual}</div> : null}
          {actions ? <div className="flex w-full flex-wrap items-center gap-2 sm:w-auto [&>*]:max-sm:flex-1">{actions}</div> : null}
        </div>
      ) : null}
    </header>
  );
}
