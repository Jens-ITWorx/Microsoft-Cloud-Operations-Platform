import type { ReactNode } from "react";
import { StatePanel } from "@/components/ui/state-panel";

interface SystemStateProps {
  title?: string;
  description?: string;
  action?: ReactNode;
  detail?: ReactNode;
  compact?: boolean;
  className?: string;
}

function renderState(kind: Parameters<typeof StatePanel>[0]["kind"], defaults: { title: string; description: string }, props: SystemStateProps) {
  return <StatePanel kind={kind} title={props.title ?? defaults.title} description={props.description ?? defaults.description} action={props.action} detail={props.detail} compact={props.compact} className={props.className} />;
}

export function LoadingState(props: SystemStateProps) {
  return renderState("loading", { title: "Gezaghebbende status wordt geladen", description: "MCOP wacht op de tenantgescopeerde serverprojectie; onzekere fallbackdata wordt niet getoond." }, props);
}

export function EmptyState(props: SystemStateProps) {
  return renderState("empty", { title: "Nog geen resultaten", description: "Pas filters aan of start de bijbehorende inventarisatie om gegevens op te halen." }, props);
}

export function StaleState(props: SystemStateProps) {
  return renderState("stale", { title: "Gecachete gegevens", description: "De laatste betrouwbare projectie blijft beschikbaar, maar de freshness-window is verstreken." }, props);
}

export function PartialCoverageState(props: SystemStateProps) {
  return renderState("partial", { title: "Gedeeltelijke dekking", description: "Een deel van de providerdata ontbreekt. Beschikbare resultaten blijven bruikbaar met hun dekkingsbewijs." }, props);
}

export function ProviderUnavailableState(props: SystemStateProps) {
  return renderState("unavailable", { title: "Provider tijdelijk niet beschikbaar", description: "Andere providers en eerder gevalideerde cached reads blijven afzonderlijk functioneren." }, props);
}

export function PermissionDeniedState(props: SystemStateProps) {
  return renderState("denied", { title: "Onvoldoende capability", description: "De backend blokkeert deze actie en verklaart welke permission, rol, licentie of mode ontbreekt." }, props);
}

export function PartialSuccessState(props: SystemStateProps) {
  return renderState("partial", { title: "Gedeeltelijk geslaagd", description: "Geslaagde stappen blijven bewaard; mislukte stappen hebben een afzonderlijke diagnose en herstelroute." }, props);
}

export function ErrorRecoveryState(props: SystemStateProps) {
  return renderState("error", { title: "Dit scherm kon niet worden geladen", description: "De huidige actie is gestopt. Probeer veilig opnieuw of open de provider- en auditdiagnose." }, props);
}
