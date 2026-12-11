import { Bookmark, Plus } from "lucide-react";
import { type ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

export interface SavedViewItem {
  id: string;
  name: string;
  detail?: string;
}

export function SavedViews({
  views,
  activeId,
  onSelect,
  onCreate,
  actions,
  className,
}: {
  views: SavedViewItem[];
  activeId?: string;
  onSelect?: (id: string) => void;
  onCreate?: () => void;
  actions?: ReactNode;
  className?: string;
}) {
  return (
    <section aria-label="Opgeslagen weergaven" className={cn("rounded-card border bg-surface p-3 shadow-card", className)}>
      <div className="flex flex-wrap items-center gap-2">
        <Bookmark size={16} className="text-brand" aria-hidden="true" />
        {views.map((view) => onSelect ? (
          <button key={view.id} type="button" aria-pressed={activeId === view.id} onClick={() => onSelect(view.id)} className={cn("rounded-control border px-3 py-1.5 text-xs font-semibold hover:bg-surface-raised", activeId === view.id && "border-brand bg-brand/10 text-brand")}>
            <span>{view.name}</span>{view.detail ? <span className="ml-1 text-muted">· {view.detail}</span> : null}
          </button>
        ) : (
          <span key={view.id} className="rounded-control border px-3 py-1.5 text-xs font-semibold">
            <span>{view.name}</span>{view.detail ? <span className="ml-1 text-muted">· {view.detail}</span> : null}
          </span>
        ))}
        {onCreate ? (
          <button type="button" onClick={onCreate} className="inline-flex items-center gap-1 rounded-control px-2 py-1.5 text-xs font-semibold text-brand hover:bg-brand/10">
            <Plus size={14} aria-hidden="true" />Opslaan
          </button>
        ) : null}
        {actions}
      </div>
    </section>
  );
}
