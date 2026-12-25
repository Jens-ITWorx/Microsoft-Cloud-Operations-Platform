import { type ComponentPropsWithoutRef } from "react";
import { cn } from "@/lib/ui/cn";

export function DataTable({
  className,
  caption = "Gegevensoverzicht",
  children,
  ...props
}: ComponentPropsWithoutRef<"table"> & { caption?: string }) {
  return (
    <table {...props} className={cn("w-full min-w-[720px] border-collapse text-left text-sm", className)}>
      <caption className="sr-only">{caption}</caption>
      {children}
    </table>
  );
}

export function DataTableContainer({ className, ...props }: ComponentPropsWithoutRef<"div">) {
  return <div aria-label="Scrollbaar gegevensoverzicht" role="region" tabIndex={0} {...props} className={cn("max-h-[70vh] overflow-auto overscroll-contain rounded-card border border-border/70 bg-surface shadow-card focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-brand", className)} />;
}

export function DataTableHead({ className, ...props }: ComponentPropsWithoutRef<"thead">) {
  return <thead {...props} className={cn("sticky top-0 z-[1] bg-surface-subtle text-[11px] font-semibold uppercase tracking-[0.075em] text-muted", className)} />;
}

export function DataTableRow({ className, ...props }: ComponentPropsWithoutRef<"tr">) {
  return <tr {...props} className={cn("border-b border-border/60 last:border-b-0 hover:bg-brand/[0.04] focus-within:bg-brand/[0.05]", className)} />;
}

export function DataTableHeaderCell({ className, ...props }: ComponentPropsWithoutRef<"th">) {
  return <th scope="col" {...props} className={cn("whitespace-nowrap px-3 py-3 font-bold", className)} />;
}

export function DataTableCell({ className, ...props }: ComponentPropsWithoutRef<"td">) {
  return <td {...props} className={cn("px-3 py-2.5 align-top", className)} />;
}
