import { MapPinOff } from "lucide-react";
import { OperationalMessagePage } from "@/components/feedback/operational-message-page";

export default function NotFound() {
  return <OperationalMessagePage code="404" title="Deze pagina bestaat niet" description="De route is verwijderd, verplaatst of onjuist. Keer terug naar het Command Center en gebruik globaal zoeken om het juiste object of beheergebied te vinden." icon={MapPinOff} />;
}
