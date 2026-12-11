import { ComponentPropsWithoutRef, ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

export function Card({ className, children, ...properties }: ComponentPropsWithoutRef<"section">) {
  return <section {...properties} className={cn("rounded-card border border-border/80 bg-surface shadow-card", className)}>{children}</section>;
}

export function CardHeader({ title, description, icon }: { title: string; description?: string; icon?: ReactNode }) {
  return (
    <div className="flex gap-3 border-b border-border/70 px-5 py-[1.125rem] sm:px-6">
      {icon ? <span className="mt-0.5 grid size-9 shrink-0 place-items-center rounded-control border border-brand/15 bg-brand/10 text-brand [&>svg]:size-[18px]">{icon}</span> : null}
      <div>
        <h2 className="text-[0.9375rem] font-semibold tracking-[-0.01em]">{title}</h2>
        {description ? <p className="mt-1 text-sm leading-6 text-muted">{description}</p> : null}
      </div>
    </div>
  );
}

export function CardContent({ className, children }: { className?: string; children: ReactNode }) {
  return <div className={cn("p-5 sm:p-6", className)}>{children}</div>;
}
