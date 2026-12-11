import { ShieldX } from "lucide-react";
import { OperationalMessagePage } from "@/components/feedback/operational-message-page";

export default function ForbiddenPage() {
  return <OperationalMessagePage code="403" title="Onvoldoende rechten" description="Uw platformsessie heeft geen toegang tot dit beheergebied. Er wordt niet teruggevallen op een krachtigere identiteit. Vraag een beheerder om de ontbrekende platformrol of tenantgrant te controleren." icon={ShieldX} />;
}
