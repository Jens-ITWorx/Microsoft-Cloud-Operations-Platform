"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowRight, CheckCircle2, FlaskConical, KeyRound, LockKeyhole, LogIn, ShieldCheck } from "lucide-react";
import { useRouter, useSearchParams } from "next/navigation";
import { FormEvent, useState, useSyncExternalStore } from "react";
import { ItworxBrand } from "@/components/brand/itworx-brand";
import { McopMark } from "@/components/brand/mcop-mark";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { CloudOperationsMap } from "@/components/illustrations/cloud-operations-map";
import { Button } from "@/components/ui/button";
import { ApiError, apiFetch, type RecoveryLoginRequest, type SetupStatus } from "@/lib/api/client";

const fieldClass = "mt-2 h-12 w-full rounded-control border bg-surface-sunken/75 px-4 text-sm shadow-inner transition-colors hover:border-brand/40 focus:border-brand";

const securityPoints = [
  { icon: ShieldCheck, title: "Server-side sessie", text: "Tokens verschijnen nooit in browserstorage." },
  { icon: LockKeyhole, title: "Tenantgebonden context", text: "Actor, tenant en permissions worden afzonderlijk gevalideerd." },
  { icon: CheckCircle2, title: "Veilige standaardmodus", text: "Iedere sessie begint read-only; writes doorlopen alle guardrails." },
] as const;

export default function LoginPage() {
  const router = useRouter();
  const searchParams = useSearchParams();
  const queryClient = useQueryClient();
  const [credentials, setCredentials] = useState<RecoveryLoginRequest>({ email: "", password: "" });
  const hydrated = useSyncExternalStore(
    () => () => undefined,
    () => true,
    () => false,
  );
  const setup = useQuery({ queryKey: ["setup-status"], queryFn: () => apiFetch<SetupStatus>("/api/v1/setup/status") });
  const setupData = hydrated ? setup.data : undefined;
  const setupError = hydrated ? setup.error : null;
  const setupPending = !hydrated || setup.isPending;
  const login = useMutation({
    mutationFn: () => apiFetch<void>("/api/v1/auth/recovery/login", { method: "POST", body: JSON.stringify(credentials) }),
    onSuccess: async () => {
      setCredentials((current) => ({ ...current, password: "" }));
      await queryClient.invalidateQueries({ queryKey: ["session"] });
      router.replace("/");
    },
  });

  const demoLogin = useMutation({
    mutationFn: () => apiFetch<void>("/api/v1/auth/demo/login", { method: "POST" }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ["session"] });
      await queryClient.invalidateQueries({ queryKey: ["setup-status"] });
      router.replace("/");
    },
  });

  function submit(event: FormEvent) { event.preventDefault(); login.mutate(); }

  return (
    <div className="auth-stage">
      <section className="auth-story" aria-labelledby="login-story-title">
        <div className="flex items-center gap-3">
          <span className="auth-logo-frame"><McopMark className="size-12 text-white" /></span>
          <div>
            <p className="text-2xl font-bold tracking-[0.09em]">MCOP</p>
            <p className="mt-0.5 text-[10px] font-bold uppercase tracking-[0.18em] text-muted">Microsoft Cloud Operations Platform</p>
          </div>
        </div>

        <div className="mt-12 max-w-2xl lg:mt-20">
          <p className="text-xs font-bold uppercase tracking-[0.2em] text-brand">Microsoft Cloud Operations Platform</p>
          <h1 id="login-story-title" className="mt-5 text-4xl font-semibold leading-[1.08] tracking-[-0.045em] sm:text-5xl xl:text-6xl">
            Beheer uw cloudomgeving met <span className="text-brand">precisie</span> en vertrouwen.
          </h1>
          <p className="mt-6 max-w-xl text-base leading-8 text-muted sm:text-lg">
            Eén operationeel beeld voor identity, collaboration, devices en Azure — met zichtbare context, veilige acties en controleerbaar bewijs.
          </p>
          <CloudOperationsMap className="mt-8 max-w-xl" inverse />
        </div>

        <ul className="mt-10 grid gap-3 sm:grid-cols-3 lg:mt-14 lg:max-w-2xl">
          {securityPoints.map(({ icon: Icon, title, text }) => (
            <li className="auth-proof" key={title}>
              <Icon className="text-brand" size={18} aria-hidden="true" />
              <div><strong className="block text-xs uppercase tracking-[0.08em]">{title}</strong><span className="mt-1 block text-xs leading-5 text-muted">{text}</span></div>
            </li>
          ))}
        </ul>

        <div className="mt-10 hidden items-center gap-4 font-mono text-[10px] uppercase tracking-[0.14em] text-muted lg:flex">
          <span className="h-px w-16 bg-brand" aria-hidden="true" />
          <span>Platformauth ≠ Providerauth</span>
          <span aria-hidden="true">•</span>
          <span>Read-only default</span>
        </div>
      </section>

      <section className="auth-panel" aria-labelledby="login-panel-title">
        <div className="auth-panel-accent" aria-hidden="true" />
        <div className="px-6 pb-7 pt-8 sm:px-9 sm:pb-9 sm:pt-10">
          <p className="text-xs font-bold uppercase tracking-[0.16em] text-brand">Beveiligde toegang</p>
          <h2 id="login-panel-title" className="mt-2 text-2xl font-semibold tracking-[-0.025em]">Meld veilig aan bij Cloud Operations</h2>
          <p className="mt-2 text-sm leading-6 text-muted">Platformtoegang verleent nooit automatisch Microsoft-providerrechten of write-capabilities.</p>

          <div className="mt-6 space-y-4">
            {setupError instanceof ApiError ? <ProblemPanel problem={setupError.problem} /> : null}
            {login.error instanceof ApiError ? <ProblemPanel problem={login.error.problem} /> : null}
            {demoLogin.error instanceof ApiError ? <ProblemPanel problem={demoLogin.error.problem} /> : null}
            {searchParams.get("auth") === "failed" ? (
              <div className="rounded-card border border-warning/40 bg-warning-soft p-4" role="alert">
                <p className="font-semibold text-warning">Entra-aanmelding niet voltooid</p>
                <p className="mt-1 text-sm leading-6 text-muted">Controleer de tenantvaste OIDC-configuratie en de vooraf toegestane platformidentiteit. Er zijn geen providerrechten verleend.</p>
              </div>
            ) : null}
          </div>

          {setupPending ? (
            <div className="mt-7 rounded-card border bg-surface-raised/70 p-4 text-sm text-muted" aria-live="polite">
              Aanmeldmogelijkheden veilig controleren…
            </div>
          ) : setupData?.platformOidcConfigured ? (
            <a className="mt-7 inline-flex h-12 w-full items-center justify-center gap-3 rounded-control bg-brand px-4 text-sm font-semibold text-on-brand shadow-[0_10px_30px_color-mix(in_srgb,var(--brand)_24%,transparent)] transition hover:bg-brand-strong" href="/api/v1/auth/login?returnUrl=/">
              <LogIn size={17} aria-hidden="true" />Aanmelden met Entra<ArrowRight className="ml-auto" size={16} aria-hidden="true" />
            </a>
          ) : setupData ? (
            <div className="mt-7 rounded-card border bg-surface-raised/70 p-4 text-sm leading-6 text-muted">
              <strong className="block text-ink">Federatieve platformlogin is nog niet geconfigureerd</strong>
              Gebruik lokale recovery voor bootstrap of herstel. Microsoft-providers worden afzonderlijk verbonden.
            </div>
          ) : null}

          {setupData?.demoAvailable ? (
            <>
              <div className="my-7 flex items-center gap-3" aria-hidden="true"><span className="h-px flex-1 bg-border" /><span className="text-[10px] font-bold uppercase tracking-[0.14em] text-muted">Verkennen zonder account</span><span className="h-px flex-1 bg-border" /></div>
              <div className="rounded-card border border-brand/25 bg-brand/[0.04] p-4">
                <div className="flex gap-3">
                  <span className="grid size-9 shrink-0 place-items-center rounded-control bg-brand/12 text-brand"><FlaskConical size={18} aria-hidden="true" /></span>
                  <div>
                    <strong className="block text-sm text-ink">Demo-omgeving</strong>
                    <p className="mt-0.5 text-xs leading-5 text-muted">Stap in een volledig gesimuleerde tenant met fictieve gebruikers, groepen, licenties, apparaten en Azure-resources. Alleen-lezen en volledig gescheiden van echte data.</p>
                  </div>
                </div>
                <Button className="mt-4 h-12 w-full" loading={demoLogin.isPending} onClick={() => demoLogin.mutate()} type="button" variant="secondary">
                  <FlaskConical size={17} aria-hidden="true" />Verken de demo-omgeving
                </Button>
                <p className="mt-3 flex items-start gap-2 text-[11px] leading-4 text-muted"><ShieldCheck className="mt-px shrink-0 text-brand" size={13} aria-hidden="true" /><span>Alle getoonde gegevens zijn gesimuleerd. Er worden geen echte accounts, tenants of Microsoft-diensten benaderd.</span></p>
              </div>
            </>
          ) : null}

          <details className="group mt-7">
            <summary className="flex cursor-pointer list-none items-center gap-2 text-[10px] font-bold uppercase tracking-[0.14em] text-muted transition-colors hover:text-ink [&::-webkit-details-marker]:hidden">
              <span className="h-px flex-1 bg-border" aria-hidden="true" />
              <span className="inline-flex items-center gap-1.5"><KeyRound size={12} aria-hidden="true" />Lokale recovery<ArrowRight className="transition-transform group-open:rotate-90" size={11} aria-hidden="true" /></span>
              <span className="h-px flex-1 bg-border" aria-hidden="true" />
            </summary>

            <div className="mt-5 mb-5 flex gap-3">
              <span className="grid size-9 shrink-0 place-items-center rounded-control bg-governance/10 text-governance"><KeyRound size={18} aria-hidden="true" /></span>
              <p className="text-xs leading-5 text-muted"><strong className="block text-sm text-ink">Alleen voor bootstrap of herstel</strong>Gebruik deze route uitsluitend wanneer federatieve platformlogin niet beschikbaar is.</p>
            </div>

            <form className="space-y-5" onSubmit={submit}>
              <div><label className="text-xs font-bold uppercase tracking-[0.08em]" htmlFor="recovery-email">E-mailadres</label><input id="recovery-email" autoComplete="username" className={fieldClass} onChange={(event) => setCredentials({ ...credentials, email: event.target.value })} required type="email" value={credentials.email} /></div>
              <div><label className="text-xs font-bold uppercase tracking-[0.08em]" htmlFor="recovery-password">Recoverywachtwoord</label><input id="recovery-password" autoComplete="current-password" className={fieldClass} maxLength={256} minLength={16} onChange={(event) => setCredentials({ ...credentials, password: event.target.value })} required type="password" value={credentials.password} /></div>
              <Button className="h-12 w-full" loading={login.isPending} type="submit">Lokaal herstellen en aanmelden</Button>
            </form>
          </details>
        </div>

        <div className="flex items-start gap-3 border-t bg-success-soft/45 px-6 py-4 text-xs leading-5 text-muted sm:px-9">
          <ShieldCheck className="mt-0.5 shrink-0 text-success" size={17} aria-hidden="true" />
          <p>Recovery en providerauthenticatie blijven afzonderlijke securityboundaries. MCOP bewaart geen wachtwoord in de browser.</p>
        </div>
        <div className="flex items-center justify-between gap-5 border-t bg-surface-raised/70 px-6 py-4 sm:px-9">
          <div className="min-w-0">
            <p className="text-[9px] font-bold uppercase tracking-[0.18em] text-muted">Developed by</p>
            <p className="mt-1 text-xs leading-5 text-muted">Belgische cloud engineering</p>
          </div>
          <span className="inline-flex shrink-0 rounded-control border border-border/60 bg-white px-3 py-2 shadow-sm">
            <ItworxBrand className="w-36 sm:w-40" />
          </span>
        </div>
      </section>
    </div>
  );
}
