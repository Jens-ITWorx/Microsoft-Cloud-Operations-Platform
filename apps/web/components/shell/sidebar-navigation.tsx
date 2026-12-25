"use client";

import { PanelLeftClose, PanelLeftOpen, Settings2, X, CloudCog, Building2, Shield } from "lucide-react";
import Link from "next/link";
import { ItworxBrand } from "@/components/brand/itworx-brand";
import { McopMark } from "@/components/brand/mcop-mark";
import { activeGroup, isItemActive, navigationForRoles } from "./navigation";

export function SidebarNavigation({
  pathname,
  roles = [],
  mobile = false,
  collapsed,
  onToggle,
  onNavigate,
}: {
  pathname: string;
  roles?: readonly string[];
  mobile?: boolean;
  collapsed?: boolean;
  onToggle?: () => void;
  onNavigate?: () => void;
}) {
  const currentGroup = activeGroup(pathname);
  const navigation = navigationForRoles(roles);
  const Toggle = collapsed ? PanelLeftOpen : PanelLeftClose;
  return (
    <aside className={mobile ? "sidebar-frame flex h-full w-[min(88vw,320px)] flex-col bg-shell shadow-overlay" : "desktop-sidebar sidebar-frame fixed inset-y-0 left-0 z-30 hidden w-[84px] flex-col border-r border-border/70 bg-shell md:flex xl:w-[260px]"}>
      <div className="flex min-h-14 items-center gap-3 border-b px-3">
        <Link aria-label="MCOP Command Center" className="flex min-w-0 items-center gap-3" href="/" onClick={onNavigate}>
          <McopMark className="text-ink" />
          <span className={mobile ? "min-w-0" : "hidden min-w-0 xl:block"}>
            <span className="block truncate text-sm font-bold tracking-[0.08em]">MCOP</span>
            <span className="sidebar-product-subtitle block whitespace-nowrap text-[9px] tracking-wide text-muted">Cloud Operations</span>
          </span>
        </Link>
        {mobile ? (
          <button aria-label="Navigatie sluiten" className="ml-auto grid size-10 place-items-center rounded-control text-muted hover:bg-surface-raised hover:text-ink" onClick={onNavigate} type="button">
            <X size={20} aria-hidden="true" />
          </button>
        ) : (
          <button type="button" onClick={onToggle} aria-label={collapsed ? "Navigatie uitklappen" : "Navigatie inklappen"} className="sidebar-toggle ml-auto hidden size-8 shrink-0 place-items-center text-muted hover:text-brand">
            <Toggle size={16} aria-hidden="true" />
          </button>
        )}
      </div>

      <nav aria-label="Hoofdnavigatie" className="flex shell-scrollbar min-h-0 flex-1 flex-col overflow-y-auto px-2">
        <div className={mobile ? "shrink-0 py-4" : "shrink-0 py-3"}>
          <p className="mb-2 hidden px-3 text-[10px] font-bold uppercase tracking-[0.16em] text-muted xl:block">Domeinen</p>
          <ul className="space-y-1">
          {navigation.primary.map((group) => {
            const active = currentGroup?.label === group.label;
            const Icon = group.icon;
            return (
              <li className="group/navitem relative" key={group.href}>
                <Link
                  aria-current={active ? "page" : undefined}
                  className="group relative flex min-h-10 items-center gap-2 rounded-control px-2 text-[13px] font-medium text-muted transition-colors hover:bg-surface-raised/70 hover:text-ink aria-[current=page]:bg-brand/10 aria-[current=page]:font-semibold aria-[current=page]:text-brand before:absolute before:inset-y-2 before:left-0 before:w-0.5 before:rounded-full before:bg-brand before:opacity-0 aria-[current=page]:before:opacity-100"
                  aria-label={group.label}
                  href={group.href}
                  onClick={onNavigate}
                  title={group.label}
                >
                  <Icon className="shrink-0" size={19} aria-hidden="true" />
                  <span className={mobile ? "block" : "hidden xl:block"}>{group.label}</span>
                </Link>
                {group.items.length > 0 && active ? (
                  <ul className="sub-links ml-4 mt-1 border-l pl-2">
                    {group.items.map((item) => (
                      <li key={item.href}>
                        <Link
                          aria-current={isItemActive(pathname, item) && !group.items.some(other => other.href.length > item.href.length && isItemActive(pathname, other)) ? "page" : undefined}
                          className="block rounded-control px-3 py-2 text-xs text-muted hover:bg-surface-raised hover:text-ink aria-[current=page]:font-semibold aria-[current=page]:text-brand"
                          href={item.href}
                          onClick={onNavigate}
                        >
                          {item.label}
                        </Link>
                      </li>
                    ))}
                  </ul>
                ) : null}
              </li>
            );
          })}
          </ul>
        </div>

        <div className="sidebar-platform-navigation shrink-0 border-t bg-shell py-3">
          <p className="mb-2 hidden px-3 text-[10px] font-bold uppercase tracking-[0.16em] text-muted xl:block">Platform</p>
          <ul className="space-y-1">
            {navigation.administration.map((item) => {
              const Icon = item.href.endsWith("/providers") ? CloudCog : item.href.endsWith("/tenants") ? Building2 : item.href.endsWith("/protected-objects") ? Shield : Settings2;
              return (
              <li key={item.href}>
                <Link
                  aria-current={isItemActive(pathname, item) ? "page" : undefined}
                  className="flex min-h-10 items-center gap-3 rounded-control px-3 text-sm text-muted hover:bg-surface-raised hover:text-ink aria-[current=page]:bg-governance/10 aria-[current=page]:font-semibold aria-[current=page]:text-governance"
                  aria-label={item.label}
                  href={item.href}
                  onClick={onNavigate}
                  title={item.label}
                >
                  <Icon className="shrink-0" size={18} aria-hidden="true" />
                  <span className={mobile ? "block" : "hidden xl:block"}>{item.label}</span>
                </Link>
              </li>
            );})}
          </ul>
          {navigation.administration.length === 0 ? (
            <p className={mobile ? "px-3 py-2 text-xs text-muted" : "hidden xl:block xl:px-3 xl:py-2 xl:text-xs xl:text-muted"}>
              Platformbeheer is beschikbaar voor Platform Administrators.
            </p>
          ) : null}
        </div>
      </nav>

      <div className="sidebar-footer flex justify-center border-t py-3">
        <span className="rounded-control bg-white px-2 py-1">
          <ItworxBrand className="w-24 max-w-full" />
        </span>
      </div>
    </aside>
  );
}
