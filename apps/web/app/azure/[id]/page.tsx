import { Suspense } from "react";
import { AzureResourceDetailView } from "@/features/azure/azure-resource-detail";
import { PanelLoading } from "@/components/ui/loading-indicators";

export default async function AzureResourcePage({ params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  return <Suspense fallback={<PanelLoading label="Azure-resource laden…" />}><AzureResourceDetailView id={id} /></Suspense>;
}
