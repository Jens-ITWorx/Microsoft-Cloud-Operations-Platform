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
    <section aria-label={label} className={cn("work-section px-4 py-3", className)}>
      <div className="mb-4 flex items-center gap-2"><Network size={17} className="text-brand" aria-hidden="true" /><h2 className="font-semibold">{label}</h2></div>
      <div className="divide-y border-y">
        {nodes.map(node => (
          <details key={node.id} className="py-2">
            <summary className="text-sm"><span className="ml-1 inline-flex max-w-full flex-wrap items-center gap-3">{node.label}{node.status}</span></summary>
            <p className="mt-1 select-all break-all pl-5 font-mono text-xs text-muted">{node.detail ?? node.id}</p>
          </details>
        ))}
      </div>
    </section>
  );
}
