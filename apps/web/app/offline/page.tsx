import { WifiOff } from "lucide-react";
import { OperationalMessagePage } from "@/components/feedback/operational-message-page";

export default function OfflinePage() {
  return <OperationalMessagePage code="Offline" title="Platform tijdelijk niet bereikbaar" description="Controleer uw netwerkverbinding en probeer opnieuw. MCOP voert tijdens deze onderbreking geen nieuwe wijziging uit; reeds bevestigde server-side taken blijven auditbaar." icon={WifiOff} primaryLabel="Opnieuw proberen" />;
}
