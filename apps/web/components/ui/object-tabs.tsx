import { type ReactNode } from "react";
import { cn } from "@/lib/ui/cn";

export interface ObjectTab {
  id: string;
  label: string;
  badge?: ReactNode;
}

export function ObjectTabs({
  tabs,
  activeTab,
  onChange,
  label = "Objectnavigatie",
  className,
  mode = "buttons",
}: {
  tabs: ObjectTab[];
  activeTab: string;
  onChange: (tab: string) => void;
  label?: string;
  className?: string;
  mode?: "buttons" | "tabs";
}) {
  const rendersTabs = mode === "tabs";
  return (
    <div className={cn("shell-scrollbar overflow-x-auto rounded-card border border-border/70 bg-surface-subtle p-1.5 shadow-card", className)}>
      <div aria-label={label} role={rendersTabs ? "tablist" : "group"} className="flex min-w-max gap-1 lg:min-w-0 lg:flex-wrap">
        {tabs.map((tab) => (
          <button
            key={tab.id}
            type="button"
            role={rendersTabs ? "tab" : undefined}
            aria-selected={rendersTabs ? activeTab === tab.id : undefined}
            aria-pressed={rendersTabs ? undefined : activeTab === tab.id}
            onClick={() => onChange(tab.id)}
            className={cn(
              "flex min-h-10 shrink-0 snap-start items-center gap-2 rounded-control border px-3 text-sm font-medium transition-colors",
              activeTab === tab.id
                ? "border-brand/25 bg-brand/10 font-semibold text-brand shadow-sm"
                : "border-transparent text-muted hover:bg-surface-raised hover:text-ink",
            )}
          >
            {tab.label}
            {tab.badge}
          </button>
        ))}
      </div>
    </div>
  );
}
