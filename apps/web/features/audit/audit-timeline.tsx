"use client";

import { useQuery } from "@tanstack/react-query";
import { CheckCircle2 } from "lucide-react";
import { ApiError, apiFetch, type AuditEventCollection } from "@/lib/api/client";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { InlineLoading } from "@/components/ui/loading-indicators";

export function AuditTimeline({ correlationId }: { correlationId: string }) {
  const audit = useQuery({ queryKey: ["audit", correlationId], queryFn: () => apiFetch<AuditEventCollection>(`/api/v1/audit/events?filter=correlationId:${encodeURIComponent(correlationId)}`) });
  if (audit.error instanceof ApiError) return <ProblemPanel problem={audit.error.problem} />;
  return (
    <section aria-labelledby="audit-heading">
      <h3 id="audit-heading" className="font-semibold">Audittijdlijn</h3>
      {!audit.data ? <InlineLoading className="mt-2" label="Auditevents laden…" /> : (
        <ol className="mt-3 space-y-3 border-l pl-4">
          {audit.data.items.map((event) => <li key={event.id} className="relative text-sm before:absolute before:-left-[1.29rem] before:top-1.5 before:size-2 before:rounded-full before:bg-success"><div className="flex items-center gap-2"><CheckCircle2 size={15} className="text-success" aria-hidden="true" /><span className="font-medium">{event.eventType}</span></div><p className="mt-1 text-muted">{event.summary}</p></li>)}
        </ol>
      )}
    </section>
  );
}
