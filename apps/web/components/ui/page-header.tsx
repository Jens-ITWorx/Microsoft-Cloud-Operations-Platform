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
    <header className={cn("premium-hero flex flex-col gap-6 px-5 py-6 sm:px-7 sm:py-7 lg:flex-row lg:items-end lg:justify-between", className)}>
      <div className="max-w-4xl">
        {eyebrow ? <p className="text-[11px] font-semibold uppercase tracking-[0.16em] text-brand">{eyebrow}</p> : null}
        <h1 className="mt-2 text-[1.75rem] font-semibold leading-tight tracking-[-0.035em] sm:text-[2.125rem]">{title}</h1>
        {description ? <p className="mt-2 max-w-3xl text-sm leading-6 text-muted sm:text-base sm:leading-7">{description}</p> : null}
        {metadata ? <div className="mt-4 flex flex-wrap items-center gap-x-4 gap-y-2 text-xs text-muted">{metadata}</div> : null}
      </div>
      {visual || actions ? (
        <div className="flex w-full shrink-0 flex-col items-stretch gap-4 sm:w-auto sm:items-end">
          {visual ? <div className="hidden w-[23rem] xl:block">{visual}</div> : null}
          {actions ? <div className="flex w-full flex-wrap items-center gap-2 sm:w-auto [&>*]:max-sm:flex-1">{actions}</div> : null}
        </div>
      ) : null}
    </header>
  );
}
