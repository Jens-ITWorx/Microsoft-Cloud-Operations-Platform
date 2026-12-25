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
  },
  {
    href: "/settings/tenants",
    icon: Building2,
    title: "Tenants en hybrid",
    description: "Actieve tenantcontext, delegated scope, cloudboundary en hybrid source-of-authority.",
  },
  {
    href: "/settings/protected-objects",
    icon: ShieldCheck,
    title: "Beschermde objecten",
    description: "Expliciete guardrails voor accounts en objecten die nooit stilzwijgend gewijzigd mogen worden.",
  },
] as const;

export default function PlatformSettingsPage() {
  return (
    <div className="space-y-8">
      <PageHeader
        eyebrow="Instellingen"
        title="Platformbeheer en instellingen"
        description="Controleer verbindingen, toegang en bescherming voor de actieve tenant."
        metadata={<><StatusBadge tone="neutral">Read-only standaard</StatusBadge><span>Geen browseropslag van tokens of secrets</span></>}
      />

      <section aria-labelledby="settings-areas-title">
        <div className="mb-4 flex items-end justify-between gap-4">
          <div><p className="text-xs font-bold uppercase tracking-[0.14em] text-brand">Beheergebieden</p><h2 id="settings-areas-title" className="mt-1 text-xl font-semibold">Platforminstellingen</h2></div>
          <span className="hidden font-mono text-[10px] uppercase tracking-[0.12em] text-muted sm:block">{administrationAreas.length} beheergebieden</span>
        </div>
        <div className="divide-y border-y">
          {administrationAreas.map(({ href, icon: Icon, title, description }) => (
            <Link className="group flex flex-wrap items-center justify-between gap-3 px-3 py-4 hover:bg-surface-raised" href={href} key={href}>
              <Icon size={18} aria-hidden="true" className="text-muted" />
              <div className="min-w-0 flex-1">
                <h3 className="font-medium group-hover:text-brand">{title}</h3>
                <p className="mt-1 text-sm text-muted">{description}</p>
              </div>
              <ArrowRight className="text-brand" size={16} aria-hidden="true" />
            </Link>
          ))}
        </div>
      </section>

      <div className="grid gap-5 lg:grid-cols-[1.15fr_0.85fr]">
        <Card>
          <CardHeader icon={<LockKeyhole aria-hidden="true" />} title="Toegangscontrole" description="De server controleert rechten bij elke actie." />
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
