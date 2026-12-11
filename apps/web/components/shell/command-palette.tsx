"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowRight, Search, UserRound, X } from "lucide-react";
import { useRouter } from "next/navigation";
import { FormEvent, useDeferredValue, useEffect, useMemo, useRef, useState } from "react";
import { ApiError, apiFetch, type ObjectCollection } from "@/lib/api/client";
import { managedObjectPresentation } from "@/lib/managed-object-navigation";
import { navigationForRoles } from "./navigation";

interface PaletteOption {
  id: string;
  label: string;
  detail: string;
  href: string;
  kind: "route" | "object" | "search";
}

export function CommandPalette({
  open,
  onClose,
  roles = [],
}: {
  open: boolean;
  onClose: () => void;
  roles?: readonly string[];
}) {
  const router = useRouter();
  const inputRef = useRef<HTMLInputElement>(null);
  const [query, setQuery] = useState("");
  const [activeIndex, setActiveIndex] = useState(0);
  const normalizedQuery = query.trim().toLocaleLowerCase("nl-BE");
  const deferredQuery = useDeferredValue(query.trim());
  const routes = useMemo(() => {
    const navigation = navigationForRoles(roles);
    return [
      ...navigation.primary.flatMap((group) => [
        { label: group.label, href: group.href, detail: "Domein" },
        ...group.items.map((item) => ({ label: item.label, href: item.href, detail: group.label })),
      ]),
      ...navigation.administration.map((item) => ({ label: item.label, href: item.href, detail: "Platformbeheer" })),
    ];
  }, [roles]);
  const routeOptions = useMemo<PaletteOption[]>(() => routes
    .filter((route) => !normalizedQuery || `${route.label} ${route.detail}`.toLocaleLowerCase("nl-BE").includes(normalizedQuery))
    .slice(0, normalizedQuery ? 6 : 9)
    .map((route) => ({
      id: `route:${route.href}:${route.label}`,
      label: route.label,
      detail: route.detail,
      href: route.href,
      kind: "route",
    })), [normalizedQuery, routes]);
  const objects = useQuery({
    queryKey: ["command-search", deferredQuery],
    queryFn: () => apiFetch<ObjectCollection>(`/api/v1/search?q=${encodeURIComponent(deferredQuery)}&pageSize=5`),
    enabled: open && deferredQuery.length >= 2,
  });
  const options = useMemo<PaletteOption[]>(() => {
    const objectOptions = (objects.data?.items ?? []).map((item) => {
      const presentation = managedObjectPresentation(item);
      return {
        id: `object:${item.id}`,
        label: item.displayName,
        detail: `${presentation.typeLabel} · ${presentation.domain}`,
        href: presentation.href,
        kind: "object" as const,
      };
    });
    const globalSearch = query.trim()
      ? [{
          id: "search:all",
          label: `Zoek overal naar “${query.trim()}”`,
          detail: "Volledige tenantgescopeerde resultaten",
          href: `/search?q=${encodeURIComponent(query.trim())}`,
          kind: "search" as const,
        }]
      : [];
    return [...globalSearch, ...routeOptions, ...objectOptions];
  }, [objects.data?.items, query, routeOptions]);
  const selectedIndex = Math.min(activeIndex, Math.max(options.length - 1, 0));

  useEffect(() => {
    if (!open) return;
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const frame = requestAnimationFrame(() => inputRef.current?.focus());
    function handleKey(event: KeyboardEvent) {
      if (event.key === "Escape") onClose();
      if (event.key === "Tab") {
        const panel = inputRef.current?.closest("[role=dialog]");
        const focusable = panel?.querySelectorAll<HTMLElement>(":is(button, a[href], input, [tabindex]):not([disabled]):not([tabindex='-1'])");
        if (!focusable?.length) return;
        const first = focusable[0];
        const last = focusable[focusable.length - 1];
        if (event.shiftKey && document.activeElement === first) { event.preventDefault(); last.focus(); }
        else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first.focus(); }
      }
    }
    document.addEventListener("keydown", handleKey);
    return () => { cancelAnimationFrame(frame); document.removeEventListener("keydown", handleKey); previous?.focus(); };
  }, [onClose, open]);

  if (!open) return null;

  function navigate(href: string) {
    onClose();
    setQuery("");
    router.push(href);
  }

  function submit(event: FormEvent) {
    event.preventDefault();
    const selected = options[selectedIndex];
    if (selected) navigate(selected.href);
  }

  return (
    <div aria-hidden="false" className="fixed inset-0 z-[80] flex items-start justify-center bg-overlay px-4 pt-[10vh]" onMouseDown={(event) => { if (event.currentTarget === event.target) onClose(); }}>
      <section aria-label="Globaal zoeken en navigeren" aria-modal="true" className="w-full max-w-2xl overflow-hidden rounded-card border bg-surface shadow-overlay" role="dialog">
        <form className="flex items-center gap-3 border-b px-4" onSubmit={submit} role="search">
          <Search className="text-brand" size={20} aria-hidden="true" />
          <label className="sr-only" htmlFor="command-query">Zoek personen, resources, objecten of pagina’s</label>
          <input
            aria-activedescendant={options[selectedIndex] ? `palette-option-${selectedIndex}` : undefined}
            aria-autocomplete="list"
            aria-controls="command-results"
            aria-expanded="true"
            autoComplete="off"
            className="h-14 min-w-0 flex-1 border-0 bg-transparent px-0 text-base outline-none focus:ring-0"
            id="command-query"
            onChange={(event) => {
              setQuery(event.target.value);
              setActiveIndex(0);
            }}
            onKeyDown={(event) => {
              if (event.key === "ArrowDown") {
                event.preventDefault();
                setActiveIndex((current) => Math.min(current + 1, Math.max(options.length - 1, 0)));
              } else if (event.key === "ArrowUp") {
                event.preventDefault();
                setActiveIndex((current) => Math.max(current - 1, 0));
              }
            }}
            placeholder="Zoek personen, resources, objecten of pagina's…"
            ref={inputRef}
            role="combobox"
            value={query}
          />
          <kbd className="hidden rounded border bg-surface-raised px-2 py-1 font-mono text-[10px] text-muted sm:block">ESC</kbd>
          <button aria-label="Zoeken sluiten" className="grid size-9 place-items-center rounded-control text-muted hover:bg-surface-raised hover:text-ink" onClick={onClose} type="button"><X size={18} aria-hidden="true" /></button>
        </form>
        <div className="max-h-[55vh] overflow-y-auto p-2">
          <div className="flex items-center justify-between px-3 pb-2 pt-1">
            <p className="text-[10px] font-bold uppercase tracking-[0.16em] text-muted">{query ? "Resultaten en bestemmingen" : "Snelle navigatie"}</p>
            <p className="text-[10px] text-muted">↑↓ kiezen · Enter openen</p>
          </div>
          {objects.error instanceof ApiError ? (
            <p className="mx-2 mb-2 rounded-control border border-danger/30 bg-danger-soft px-3 py-2 text-xs text-danger" role="alert">
              Objecten zoeken lukt nu niet. Navigatie en volledig zoeken blijven beschikbaar.
            </p>
          ) : null}
          <div id="command-results" role="listbox" aria-label="Zoekresultaten">
            {options.map((option, index) => (
              <button
                aria-selected={selectedIndex === index}
                className="flex w-full items-center gap-3 rounded-control px-3 py-2.5 text-left hover:bg-surface-raised aria-selected:bg-brand/10 aria-selected:text-brand"
                id={`palette-option-${index}`}
                key={option.id}
                onClick={() => navigate(option.href)}
                onMouseEnter={() => setActiveIndex(index)}
                role="option"
                tabIndex={-1}
                type="button"
              >
                <span className="grid size-8 shrink-0 place-items-center rounded-control bg-brand/10 text-brand">
                  {option.kind === "object" ? <UserRound size={15} aria-hidden="true" /> : <Search size={15} aria-hidden="true" />}
                </span>
                <span className="min-w-0 flex-1">
                  <strong className="block truncate text-sm">{option.label}</strong>
                  <span className="block truncate text-xs text-muted">{option.detail}</span>
                </span>
                <ArrowRight className="shrink-0 text-muted" size={15} aria-hidden="true" />
              </button>
            ))}
          </div>
          {objects.isFetching ? <p className="px-3 py-2 text-xs text-muted" role="status">Objecten zoeken…</p> : null}
          {!objects.isFetching && options.length === 0 ? <p className="px-3 py-5 text-sm text-muted">Geen toegankelijke bestemming gevonden.</p> : null}
        </div>
      </section>
    </div>
  );
}
