"use client";

import { useQuery } from "@tanstack/react-query";
import { ArrowRight } from "lucide-react";
import Link from "next/link";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { StatusBadge } from "@/components/ui/status-badge";
import { ApiError, apiFetch, type FindingCollection } from "@/lib/api/client";
import { InlineLoading } from "@/components/ui/loading-indicators";

export function ObjectFindingPanel({ objectId }: { objectId: string }) {
  const findings = useQuery({
    queryKey: ["object-findings", objectId],
    queryFn: () => apiFetch<FindingCollection>("/api/v1/findings?pageSize=200"),
  });
  if (findings.error instanceof ApiError) {
    return <ProblemPanel problem={findings.error.problem} actionLabel="Opnieuw laden" onAction={() => void findings.refetch()} />;
  }

  const items = findings.data?.items.filter((item) => item.targetObjectId === objectId && item.status !== "resolved") ?? [];
  return (
    <Card>
      <CardHeader title="Actieve findings" description="Tenantgescopete governance-evidence voor dit object." />
      <CardContent>
        {findings.isPending ? <InlineLoading label="Objectfindings laden…" /> : null}
        {!findings.isPending && items.length === 0 ? (
          <p className="text-sm text-muted">Geen actieve findings voor dit object. Dit is alleen een healthclaim wanneer de relevante regels volledig verifieerbaar waren.</p>
        ) : null}
        {items.length > 0 ? (
          <ul className="divide-y">
            {items.map((finding) => (
              <li key={finding.id} className="flex flex-wrap items-center gap-3 py-4">
                <div className="min-w-0 flex-1">
                  <p className="font-medium">{finding.title}</p>
                  <p className="mt-1 font-mono text-xs text-muted">{finding.ruleCode} · {finding.status}</p>
                </div>
                <StatusBadge tone={finding.severity === "high" || finding.severity === "critical" ? "danger" : "attention"}>{finding.severity}</StatusBadge>
                <Link className="inline-flex items-center gap-1 font-medium text-brand hover:underline" href={`/security/findings/${finding.id}`}>Evidence <ArrowRight size={15} aria-hidden="true" /></Link>
              </li>
            ))}
          </ul>
        ) : null}
      </CardContent>
    </Card>
  );
}
