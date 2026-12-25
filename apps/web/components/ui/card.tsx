import { ComponentPropsWithoutRef, ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

export function Card({ className, children, ...properties }: ComponentPropsWithoutRef<"section">) {
  return <section {...properties} className={cn("work-section min-w-0", className)}>{children}</section>;
}

export function CardHeader({ title, description, icon }: { title: string; description?: string; icon?: ReactNode }) {
  return (
    <div className="section-heading flex items-baseline gap-2 border-b px-4 py-3" data-numbered={/^\d+\. /.test(title)}>
      {icon ? <span className="order-last ml-auto self-center text-muted [&>svg]:size-4">{icon}</span> : null}
      <div>
        <h2 className="text-[0.95rem] font-medium tracking-[-0.01em]">{title}</h2>
        {description ? <p className="mt-1 text-xs leading-5 text-muted">{description}</p> : null}
      </div>
    </div>
  );
}

export function CardContent({ className, children }: { className?: string; children: ReactNode }) {
  return <div className={cn("p-4", className)}>{children}</div>;
}
