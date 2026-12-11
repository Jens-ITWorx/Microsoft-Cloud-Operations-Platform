import { Suspense } from "react";
import { IdentityList } from "@/features/identity/identity-list";
import { PanelLoading } from "@/components/ui/loading-indicators";

export default function GroupsPage() {
  return <Suspense fallback={<PanelLoading label="Groepen laden…" />}><IdentityList kind="groups" /></Suspense>;
}
