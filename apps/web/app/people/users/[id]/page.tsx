import { Suspense } from "react";
import { IdentityObjectDetailView } from "@/features/identity/identity-object-detail";
import { PanelLoading } from "@/components/ui/loading-indicators";

export default async function UserPage({ params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  return <Suspense fallback={<PanelLoading label="Gebruikersdetail laden…" />}><IdentityObjectDetailView id={id} /></Suspense>;
}
