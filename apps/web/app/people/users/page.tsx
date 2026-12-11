import { Suspense } from "react";
import { IdentityList } from "@/features/identity/identity-list";
import { PanelLoading } from "@/components/ui/loading-indicators";

export default function UsersPage() {
  return <Suspense fallback={<PanelLoading label="Gebruikers laden…" />}><IdentityList kind="users" /></Suspense>;
}
