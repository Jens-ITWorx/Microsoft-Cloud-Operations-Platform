import type { LucideIcon } from "lucide-react";
import Link from "next/link";
import { McopMark } from "@/components/brand/mcop-mark";

export function OperationalMessagePage({ code, title, description, icon: Icon, primaryHref = "/", primaryLabel = "Naar Command Center" }: { code: string; title: string; description: string; icon: LucideIcon; primaryHref?: string; primaryLabel?: string }) {
  return (
    <main className="grid min-h-screen place-items-center bg-auth-grid p-6" id="main">
      <section className="w-full max-w-xl rounded-card border bg-surface p-7 text-center shadow-overlay sm:p-10">
        <McopMark className="mx-auto size-12 text-ink" />
        <p className="mt-6 text-xs font-bold uppercase tracking-[0.16em] text-brand">MCOP · {code}</p>
        <span className="mx-auto mt-5 grid size-12 place-items-center rounded-full border bg-surface-raised text-brand"><Icon aria-hidden="true" size={22} /></span>
        <h1 className="mt-5 text-2xl font-semibold tracking-tight">{title}</h1>
        <p className="mx-auto mt-3 max-w-md text-sm leading-6 text-muted">{description}</p>
        <div className="mt-7 flex flex-wrap justify-center gap-3">
          <Link className="inline-flex h-10 items-center rounded-control bg-brand px-4 text-sm font-semibold text-on-brand" href={primaryHref}>{primaryLabel}</Link>
          <Link className="inline-flex h-10 items-center rounded-control border bg-surface px-4 text-sm font-semibold" href="/login">Opnieuw aanmelden</Link>
        </div>
      </section>
    </main>
  );
}
