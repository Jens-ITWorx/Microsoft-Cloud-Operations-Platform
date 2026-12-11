"use client";

import { BookOpen, CircleHelp, Settings2, X } from "lucide-react";
import Link from "next/link";
import { ItworxBrand } from "@/components/brand/itworx-brand";
import { McopMark } from "@/components/brand/mcop-mark";
import { activeGroup, isItemActive, navigationForRoles } from "./navigation";

export function SidebarNavigation({
  pathname,
  roles = [],
  mobile = false,
  onNavigate,
}: {
  pathname: string;
  roles?: readonly string[];
  mobile?: boolean;
  onNavigate?: () => void;
}) {
  const currentGroup = activeGroup(pathname);
  const navigation = navigationForRoles(roles);
  return (
    <aside className={mobile ? "sidebar-frame flex h-full w-[min(88vw,320px)] flex-col bg-shell shadow-overlay" : "sidebar-frame fixed inset-y-0 left-0 z-30 hidden w-[84px] flex-col border-r border-border/70 bg-shell md:flex xl:w-[260px]"}>
      <div className="flex h-16 items-center gap-3 border-b px-4 xl:px-5">
        <Link aria-label="MCOP Command Center" className="flex min-w-0 items-center gap-3" href="/" onClick={onNavigate}>
          <McopMark className="text-ink" />
          <span className={mobile ? "min-w-0" : "hidden min-w-0 xl:block"}>
            <span className="block truncate text-sm font-bold tracking-[0.08em]">MCOP</span>
            <span className="sidebar-product-subtitle block whitespace-nowrap text-[8px] font-semibold uppercase tracking-[0.1em] text-muted">Cloud Operations Platform</span>
          </span>
        </Link>
        {mobile ? (
          <button aria-label="Navigatie sluiten" className="ml-auto grid size-10 place-items-center rounded-control text-muted hover:bg-surface-raised hover:text-ink" onClick={onNavigate} type="button">
            <X size={20} aria-hidden="true" />
          </button>
        ) : null}
      </div>

      <nav aria-label="Hoofdnavigatie" className="flex min-h-0 flex-1 flex-col px-2 xl:px-3">
        <div className={mobile ? "shell-scrollbar min-h-0 flex-1 overflow-y-auto py-4" : "shell-scrollbar min-h-0 flex-1 overflow-visible py-4 xl:overflow-y-auto"}>
          <p className="mb-2 hidden px-3 text-[10px] font-bold uppercase tracking-[0.16em] text-muted xl:block">Domeinen</p>
          <ul className="space-y-1">
          {navigation.primary.map((group) => {
            const active = currentGroup?.label === group.label;
            const Icon = group.icon;
            return (
              <li className="group/navitem relative" key={group.href}>
                <Link
                  aria-current={active ? "page" : undefined}
                  className="group relative flex min-h-11 items-center gap-3 rounded-control px-3 text-sm font-medium text-muted transition-colors hover:bg-surface-raised/70 hover:text-ink aria-[current=page]:bg-brand/10 aria-[current=page]:font-semibold aria-[current=page]:text-brand before:absolute before:inset-y-2 before:left-0 before:w-0.5 before:rounded-full before:bg-brand before:opacity-0 aria-[current=page]:before:opacity-100"
                  aria-label={group.label}
                  href={group.href}
                  onClick={onNavigate}
                  title={group.label}
                >
                  <Icon className="shrink-0" size={19} aria-hidden="true" />
                  <span className={mobile ? "block" : "hidden xl:block"}>{group.label}</span>
                </Link>
                {group.items.length > 0 && (!mobile || active) ? (
                  <ul className={mobile
                    ? "ml-9 mt-1 space-y-0.5 border-l pl-3"
                    : `absolute left-[70px] top-0 z-50 hidden min-w-56 space-y-0.5 rounded-card border border-border/70 bg-shell p-2 shadow-overlay group-hover/navitem:block group-focus-within/navitem:block xl:static xl:ml-6 xl:mt-1 xl:min-w-0 xl:rounded-none xl:border-0 xl:border-l xl:border-brand/30 xl:bg-transparent xl:p-0 xl:pl-3 xl:shadow-none ${active ? "xl:block" : "xl:hidden"}`}>
                    {group.items.map((item) => (
                      <li key={item.href}>
                        <Link
                          aria-current={isItemActive(pathname, item) ? "page" : undefined}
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
            {navigation.administration.map((item) => (
              <li key={item.href}>
                <Link
                  aria-current={isItemActive(pathname, item) ? "page" : undefined}
                  className="flex min-h-10 items-center gap-3 rounded-control px-3 text-sm text-muted hover:bg-surface-raised hover:text-ink aria-[current=page]:bg-governance/10 aria-[current=page]:font-semibold aria-[current=page]:text-governance"
                  aria-label={item.label}
                  href={item.href}
                  onClick={onNavigate}
                  title={item.label}
                >
                  <Settings2 className="shrink-0" size={18} aria-hidden="true" />
                  <span className={mobile ? "block" : "hidden xl:block"}>{item.label}</span>
                </Link>
              </li>
            ))}
          </ul>
          {navigation.administration.length === 0 ? (
            <p className={mobile ? "px-3 py-2 text-xs text-muted" : "hidden xl:block xl:px-3 xl:py-2 xl:text-xs xl:text-muted"}>
              Platformbeheer is beschikbaar voor Platform Administrators.
            </p>
          ) : null}
        </div>
      </nav>

      <div className="sidebar-footer space-y-1 border-t p-2 xl:p-3">
        <div className="sidebar-utility-links space-y-1">
          <span aria-disabled="true" className="flex min-h-10 items-center gap-3 rounded-control px-3 text-sm text-muted opacity-65" title="Operatorhandleidingen zijn onderdeel van het releasepakket">
            <BookOpen size={18} aria-hidden="true" /><span className={mobile ? "block" : "hidden xl:block"}>Documentatie</span>
          </span>
          <span aria-disabled="true" className="flex min-h-10 items-center gap-3 rounded-control px-3 text-sm text-muted opacity-65" title="Support wordt via de beheerder aangeboden">
            <CircleHelp size={18} aria-hidden="true" /><span className={mobile ? "block" : "hidden xl:block"}>Support</span>
          </span>
        </div>
        <div className={mobile ? "mt-3 border-t pt-3" : "mt-3 hidden border-t pt-3 xl:block"}>
          <div className="sidebar-brand-card rounded-control border border-border/70 bg-surface-raised/55 p-3">
            <p className="sidebar-brand-copy text-[8px] font-bold uppercase tracking-[0.18em] text-muted">Developed by</p>
            <span className="sidebar-brand-logo mt-2 inline-flex w-full justify-center rounded-control bg-white px-3 py-2.5 shadow-sm">
              <ItworxBrand className="w-32 max-w-full" />
            </span>
            <p className="sidebar-brand-copy mt-2 text-[10px] leading-4 text-muted">Cloud engineering by ITWorx.tech</p>
          </div>
        </div>
      </div>
    </aside>
  );
}
