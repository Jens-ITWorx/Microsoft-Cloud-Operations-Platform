"use client";

import { useQuery } from "@tanstack/react-query";
import { GitCommitHorizontal, PackageCheck } from "lucide-react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { ApiError, apiFetch, type BuildInformation } from "@/lib/api/client";
import { InlineLoading } from "@/components/ui/loading-indicators";

export function BuildInformationCard() {
  const build = useQuery({
    queryKey: ["platform", "build-information"],
    queryFn: () => apiFetch<BuildInformation>("/api/v1/platform/build-information"),
    staleTime: Number.POSITIVE_INFINITY,
  });

  return (
    <Card>
      <CardHeader icon={<PackageCheck aria-hidden="true" />} title="Release en buildbewijs" description="Server-side metadata voor support, incidentanalyse en rollbackcontrole." />
      <CardContent>
        {build.isPending ? <InlineLoading label="Buildinformatie laden…" /> : null}
        {build.error instanceof ApiError ? <ProblemPanel problem={build.error.problem} /> : null}
        {build.data ? (
          <dl className="grid gap-4 text-sm sm:grid-cols-2">
            <div><dt className="text-xs text-muted">Productrelease</dt><dd className="mt-1 font-mono font-semibold">{build.data.productVersion}</dd></div>
            <div><dt className="text-xs text-muted">Buildconfiguratie</dt><dd className="mt-1">{build.data.buildConfiguration}</dd></div>
            <div><dt className="text-xs text-muted">Commit</dt><dd className="mt-1 flex items-center gap-2 font-mono text-xs"><GitCommitHorizontal size={14} aria-hidden="true" />{build.data.commitSha}</dd></div>
            <div><dt className="text-xs text-muted">Gebouwd</dt><dd className="mt-1">{build.data.builtAt ? new Intl.DateTimeFormat("nl-BE", { dateStyle: "medium", timeStyle: "short" }).format(new Date(build.data.builtAt)) : "Lokale ontwikkelbuild"}</dd></div>
            <div><dt className="text-xs text-muted">Databaseschema</dt><dd className="mt-1 font-mono text-xs">{build.data.databaseMigration}</dd></div>
            <div><dt className="text-xs text-muted">Specificatie</dt><dd className="mt-1 font-mono">{build.data.specificationVersion}</dd></div>
          </dl>
        ) : null}
      </CardContent>
    </Card>
  );
}
