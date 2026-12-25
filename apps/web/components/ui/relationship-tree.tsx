import Link from "next/link";
import { GitBranch, Link2 } from "lucide-react";
import { type ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

export interface RelationshipNode {
  id: string;
  label: string;
  type?: string;
  meta?: ReactNode;
  href?: string;
  children?: RelationshipNode[];
}

function Node({ node, depth = 0 }: { node: RelationshipNode; depth?: number }) {
  return (
    <li>
      <div className={cn("relative flex items-start gap-2 border-b px-3 py-2", depth > 0 && "ml-5 before:absolute before:-left-3 before:top-1/2 before:h-px before:w-3 before:bg-border")}>
        <Link2 size={14} className="mt-0.5 shrink-0 text-brand" aria-hidden="true" />
        <div className="min-w-0"><p className="break-words text-sm font-semibold">{node.href ? <Link className="text-brand hover:underline" href={node.href}>{node.label}</Link> : node.label}</p>{node.type ? <p className="font-mono text-[11px] text-muted">{node.type}</p> : null}{node.meta ? <div className="mt-1 text-xs text-muted">{node.meta}</div> : null}</div>
      </div>
      {node.children?.length ? <ul className="relative mt-2 space-y-2 before:absolute before:bottom-4 before:left-2 before:top-0 before:w-px before:bg-border">{node.children.map((child) => <Node key={child.id} node={child} depth={depth + 1} />)}</ul> : null}
    </li>
  );
}

export function RelationshipTree({ nodes, label = "Relaties", className }: { nodes: RelationshipNode[]; label?: string; className?: string }) {
  return <section aria-label={label} className={cn("work-section p-4", className)}><div className="mb-3 flex items-center gap-2"><GitBranch size={17} className="text-brand" aria-hidden="true" /><h2 className="font-semibold">{label}</h2></div><div className="divide-y">{nodes.map(node => <details key={node.id}>
    <summary className="py-3 text-sm">{node.label}<span className="ml-3 text-xs text-muted">{node.meta}</span></summary>
    <ul className="mb-3 border-l">{node.children?.map(child => <Node key={child.id} node={child} depth={1} />)}</ul>
  </details>)}</div></section>;
}

