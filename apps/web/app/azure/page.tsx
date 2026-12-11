import { Suspense } from "react";
import { AzureResourceList } from "@/features/azure/azure-resource-list";
import { PanelLoading } from "@/components/ui/loading-indicators";

export default function AzurePage() {
  return <Suspense fallback={<PanelLoading label="Azure-resources laden…" />}><AzureResourceList /></Suspense>;
}
