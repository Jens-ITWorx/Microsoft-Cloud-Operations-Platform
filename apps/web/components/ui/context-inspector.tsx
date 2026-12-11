import { type ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

export function ContextInspector({ title, description, children, actions, className }: { title: string; description?: string; children: ReactNode; actions?: ReactNode; className?: string }) {
  return (
    <aside className={cn("self-start rounded-card border bg-surface shadow-card xl:sticky xl:top-4", className)}>
      <header className="border-b px-4 py-3">
        <h2 className="font-semibold tracking-tight">{title}</h2>
        {description ? <p className="mt-1 text-xs leading-5 text-muted">{description}</p> : null}
      </header>
      <div className="space-y-4 p-4">{children}</div>
      {actions ? <footer className="flex flex-wrap gap-2 border-t p-4">{actions}</footer> : null}
    </aside>
  );
}

export function InspectorLayout({ children, inspector, className }: { children: ReactNode; inspector: ReactNode; className?: string }) {
  return <div className={cn("grid items-start gap-5 xl:grid-cols-[minmax(0,1fr)_320px]", className)}><div className="min-w-0">{children}</div>{inspector}</div>;
}

