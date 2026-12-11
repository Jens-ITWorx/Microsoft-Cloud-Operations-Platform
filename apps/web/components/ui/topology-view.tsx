import { Network } from "lucide-react";
import { type ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

export interface TopologyNode {
  id: string;
  label: string;
  detail?: string;
  status?: ReactNode;
}

export function TopologyView({ nodes, label = "Topologie", className }: { nodes: TopologyNode[]; label?: string; className?: string }) {
  return (
    <section aria-label={label} className={cn("rounded-card border bg-surface p-4 shadow-card", className)}>
      <div className="mb-4 flex items-center gap-2"><Network size={17} className="text-brand" aria-hidden="true" /><h2 className="font-semibold">{label}</h2></div>
      <div className="relative grid gap-3 sm:grid-cols-2 xl:grid-cols-3 before:absolute before:left-1/2 before:top-0 before:hidden before:h-full before:w-px before:bg-border xl:before:block">
        {nodes.map((node) => <article key={node.id} className="relative rounded-control border bg-surface-raised p-3"><div className="flex items-start justify-between gap-3"><div><p className="text-sm font-semibold">{node.label}</p>{node.detail ? <p className="mt-1 font-mono text-[11px] text-muted">{node.detail}</p> : null}</div>{node.status}</div></article>)}
      </div>
    </section>
  );
}

