import { Suspense } from "react";
import { AuditConsole } from "@/features/audit/audit-console";
import { PanelLoading } from "@/components/ui/loading-indicators";

export default function AuditPage() {
  return (
    <Suspense fallback={<PanelLoading label="Audit laden…" />}>
      <AuditConsole />
    </Suspense>
  );
}
