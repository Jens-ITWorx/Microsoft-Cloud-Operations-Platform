import { Wrench } from "lucide-react";
import { OperationalMessagePage } from "@/components/feedback/operational-message-page";

export default function MaintenancePage() {
  return <OperationalMessagePage code="Onderhoud" title="Gecontroleerd onderhoud actief" description="Het control plane is tijdelijk gesloten voor interactieve handelingen. Providerdata en auditbewijs worden niet stilzwijgend gewijzigd. Probeer opnieuw nadat het onderhoudsvenster is afgelopen." icon={Wrench} primaryLabel="Status opnieuw controleren" />;
}
