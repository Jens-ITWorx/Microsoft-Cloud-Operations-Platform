import { ArrowRight, Building2, CloudCog, LockKeyhole, Settings2, ShieldCheck } from "lucide-react";
import Link from "next/link";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { PageHeader } from "@/components/ui/page-header";
import { StatusBadge } from "@/components/ui/status-badge";
import { BuildInformationCard } from "@/features/settings/build-information";

const administrationAreas = [
  {
    href: "/settings/providers",
    icon: CloudCog,
    title: "Providers en mogelijkheden",
    description: "Verbindingen, health, permissions, actiemogelijkheden en persistente inventory-runs.",
    details: ["Microsoft Graph, Exchange Online en Azure", "Onafhankelijke degraded mode", "Verklaarbare capabilityredenen"],
  },
  {
    href: "/settings/tenants",
    icon: Building2,
    title: "Tenants en hybrid",
    description: "Actieve tenantcontext, delegated scope, cloudboundary en hybrid source-of-authority.",
    details: ["Server-side tenantisolatie", "Geaudite contextwissel", "Uitvoeringszones en bronbeheer"],
  },
  {
    href: "/settings/protected-objects",
    icon: ShieldCheck,
    title: "Beschermde objecten",
    description: "Expliciete guardrails voor accounts en objecten die nooit stilzwijgend gewijzigd mogen worden.",
    details: ["Tenantgescopeerde bescherming", "Preview- en actionpipelinecheck", "Auditbare wijzigingsreden"],
  },
] as const;

export default function PlatformSettingsPage() {
  return (
    <div className="space-y-8">
      <PageHeader
        eyebrow="Platform Administration"
        title="Platformbeheer en instellingen"
        description="Beheer de werkelijk beschikbare control-planeconfiguratie. Iedere wijziging blijft tenantgebonden, server-side gevalideerd en auditwaardig."
        metadata={<><StatusBadge tone="neutral">Read-only standaard</StatusBadge><span>Geen browseropslag van tokens of secrets</span></>}
      />

      <section aria-labelledby="settings-areas-title">
        <div className="mb-4 flex items-end justify-between gap-4">
          <div><p className="text-xs font-bold uppercase tracking-[0.14em] text-brand">Beheergebieden</p><h2 id="settings-areas-title" className="mt-1 text-xl font-semibold">Control plane</h2></div>
          <span className="hidden font-mono text-[10px] uppercase tracking-[0.12em] text-muted sm:block">3 beveiligde domeinen</span>
        </div>
        <div className="grid gap-4 xl:grid-cols-3">
          {administrationAreas.map(({ href, icon: Icon, title, description, details }) => (
            <Link className="group rounded-card border bg-surface shadow-card transition hover:-translate-y-0.5 hover:border-brand/45 hover:shadow-overlay focus-visible:outline-offset-4" href={href} key={href}>
              <div className="h-1 rounded-t-card bg-gradient-to-r from-governance via-brand to-transparent" aria-hidden="true" />
              <div className="p-5">
                <div className="flex items-start gap-4">
                  <span className="grid size-11 shrink-0 place-items-center rounded-control border bg-surface-raised text-brand"><Icon size={21} aria-hidden="true" /></span>
                  <div><h3 className="font-semibold tracking-tight group-hover:text-brand">{title}</h3><p className="mt-2 text-sm leading-6 text-muted">{description}</p></div>
                </div>
                <ul className="mt-5 space-y-2 border-t pt-4 text-xs text-muted">
                  {details.map((detail) => <li className="flex items-center gap-2" key={detail}><span className="size-1.5 rounded-full bg-brand" aria-hidden="true" />{detail}</li>)}
                </ul>
                <span className="mt-5 inline-flex items-center gap-2 text-sm font-semibold text-brand">Open beheergebied <ArrowRight className="transition-transform group-hover:translate-x-1" size={15} aria-hidden="true" /></span>
              </div>
            </Link>
          ))}
        </div>
      </section>

      <div className="grid gap-5 lg:grid-cols-[1.15fr_0.85fr]">
        <Card>
          <CardHeader icon={<LockKeyhole aria-hidden="true" />} title="Securityboundaries" description="De beheerinterface is nooit de securityboundary." />
          <CardContent className="grid gap-4 sm:grid-cols-2">
            {[
              ["Platformauthenticatie", "Bepaalt wie MCOP mag gebruiken en met welke platformrol."],
              ["Providerauthenticatie", "Bepaalt welke Microsoftdata een provider binnen de actieve tenant kan benaderen."],
              ["Werkmodus", "Read-only, planning en wijzigen worden server-side afgedwongen."],
              ["Doelobject", "Capabilities, freshness, protection en allowlists worden per actie opnieuw gecontroleerd."],
            ].map(([title, text]) => <div className="border-l-2 border-governance/55 pl-3" key={title}><h3 className="text-sm font-semibold">{title}</h3><p className="mt-1 text-xs leading-5 text-muted">{text}</p></div>)}
          </CardContent>
        </Card>

        <Card>
          <CardHeader icon={<Settings2 aria-hidden="true" />} title="Bewuste begrenzing" description="Alleen bestaande, operationele configuratie wordt hier aangeboden." />
          <CardContent>
            <p className="text-sm leading-6 text-muted">Regionale voorkeuren, notificatiekanalen en organisatieprofielen uit de visuele referentie hebben nog geen ondersteund backendcontract. MCOP presenteert ze daarom niet als werkende instellingen.</p>
            <div className="mt-4 rounded-control border border-success/25 bg-success-soft p-3 text-xs leading-5"><strong className="text-success">Contractgetrouw</strong><span className="mt-1 block text-muted">Geen opslagknoppen zonder persistence, geen fictieve providerstatus en geen impliciete permission-escalatie.</span></div>
          </CardContent>
        </Card>
      </div>
      <BuildInformationCard />
    </div>
  );
}
