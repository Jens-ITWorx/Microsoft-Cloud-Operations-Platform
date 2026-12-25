"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowLeft, CircleAlert, Download, Pause, Play, ShieldCheck, Upload, XCircle } from "lucide-react";
import Link from "next/link";
import { FormEvent, useState } from "react";
import { ProblemPanel } from "@/components/feedback/problem-panel";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader } from "@/components/ui/card";
import { TypedConfirmation } from "@/components/ui/action-preview";
import { DataTable, DataTableCell, DataTableContainer, DataTableHead, DataTableHeaderCell, DataTableRow } from "@/components/ui/data-table";
import { StatusBadge } from "@/components/ui/status-badge";
import { SummaryStrip } from "@/components/ui/summary-strip";
import { WorkflowProgress } from "@/components/ui/workflow-progress";
import { ApiError, apiFetch, type BulkLicenseRun, type SessionContext } from "@/lib/api/client";

const sampleCsv = `user,operation,skuPartNumber,reason
mock-user-080,assign,MCOP_M365_E3,Goedgekeurde bulktoewijzing
mock-user-010,remove,MCOP_M365_E3,Controleer groepsgeërfde bron`;

export function BulkLicenseWorkflow() {
  const queryClient = useQueryClient();
  const [csv, setCsv] = useState(sampleCsv);
  const [sourceName, setSourceName] = useState("license-bulk.csv");
  const [runId, setRunId] = useState<string | null>(null);
  const [confirmationText, setConfirmationText] = useState("");
  const [canarySize, setCanarySize] = useState(1);
  const [chunkSize, setChunkSize] = useState(25);
  const [stopThreshold, setStopThreshold] = useState(5);
  const session = useQuery({ queryKey: ["session"], queryFn: () => apiFetch<SessionContext>("/api/v1/session") });
  const isDemo = session.data?.demo === true;
  const run = useQuery({
    queryKey: ["bulk-license-run", runId],
    queryFn: () => apiFetch<BulkLicenseRun>(`/api/v1/licenses/bulk/${runId}`),
    enabled: Boolean(runId),
    refetchInterval: (query) => {
      const status = query.state.data?.status;
      return status && ["running"].includes(status) ? 600 : false;
    },
  });
  const importMutation = useMutation({
    mutationFn: () => apiFetch<BulkLicenseRun>("/api/v1/licenses/bulk/imports", {
      method: "POST",
      body: JSON.stringify({ sourceName, csvText: csv }),
    }),
    onSuccess: (value) => setRunId(value.id),
  });
  const previewMutation = useMutation({
    mutationFn: () => apiFetch<BulkLicenseRun>(`/api/v1/licenses/bulk/${runId}/preview`, {
      method: "POST",
      body: JSON.stringify({ canarySize, chunkSize, stopFailureThreshold: stopThreshold }),
    }),
    onSuccess: (value) => queryClient.setQueryData(["bulk-license-run", runId], value),
  });
  const executeMutation = useMutation({
    mutationFn: () => apiFetch<BulkLicenseRun>(`/api/v1/licenses/bulk/${runId}/execute`, {
      method: "POST",
      body: JSON.stringify({
        fingerprint: run.data?.previewFingerprint,
        confirmed: true,
        confirmationText: needsStrongConfirmation(run.data) ? confirmationText : null,
      }),
    }),
    onSuccess: (value) => queryClient.setQueryData(["bulk-license-run", runId], value),
  });
  const transitionMutation = useMutation({
    mutationFn: (action: "pause" | "resume" | "cancel") =>
      apiFetch<BulkLicenseRun>(`/api/v1/licenses/bulk/${runId}/${action}`, { method: "POST" }),
    onSuccess: (value) => queryClient.setQueryData(["bulk-license-run", runId], value),
  });
  const current = run.data;
  const included = current?.counts.included ?? 0;
  const requiredText = `EXECUTE ${current?.rows.filter((row) => row.included && row.status !== "noOp").length ?? 0}`;
  const canExecute = current?.status === "previewed"
    && (!needsStrongConfirmation(current) || confirmationText === requiredText);
  const phase = !current
    ? 1
    : ["uploaded", "mapped"].includes(current.status)
      ? 2
      : current.status === "previewed"
        ? 3
        : 4;
  const error = [importMutation.error, previewMutation.error, executeMutation.error, transitionMutation.error, run.error]
    .find((item): item is ApiError => item instanceof ApiError);

  function importCsv(event: FormEvent) {
    event.preventDefault();
    importMutation.mutate();
  }

  return (
    <div className="space-y-6">
      <Link href="/licensing" className="inline-flex items-center gap-2 text-sm font-medium text-brand hover:underline"><ArrowLeft size={16} aria-hidden="true" />Terug naar licenties</Link>
      <header className="border-b pb-6">
        <p className="text-sm font-medium text-brand">Veilige bulkworkflow</p>
        <h1 className="mt-1 text-3xl font-semibold tracking-tight">Directe licenties in bulk</h1>
        <p className="mt-2 max-w-3xl text-muted">Importeer, map, valideer en preview eerst. Alleen geselecteerde geldige rijen gaan via canary en begrensde chunks door dezelfde individuele actionpipeline.</p>
      </header>

      <WorkflowProgress label="Bulkstappen" steps={[
        { id: "source", label: "Bron", detail: "CSV-limieten en bronhash", status: phase > 1 ? "succeeded" : importMutation.isPending ? "running" : "waiting" },
        { id: "validate", label: "Validatie", detail: "Live target- en capabilitychecks", status: phase > 2 ? "succeeded" : phase === 2 ? previewMutation.isPending ? "running" : "waiting" : "pending" },
        { id: "confirm", label: "Bevestiging", detail: "Bevroren targetset en canary", status: phase > 3 ? "succeeded" : phase === 3 ? executeMutation.isPending ? "running" : "waiting" : "pending" },
        { id: "execute", label: "Uitvoering", detail: "Begrensde chunks en herstel", status: phase === 4 ? current?.status === "completed" ? "succeeded" : ["cancelled", "failed", "partiallySucceeded"].includes(current?.status ?? "") ? "failed" : ["paused", "awaitingResume"].includes(current?.status ?? "") ? "waiting" : "running" : "pending" },
      ]} />

      {error ? <ProblemPanel problem={error.problem} /> : null}

      {!current ? (
        <Card>
          <CardHeader icon={<Upload aria-hidden="true" />} title="1. CSV-bron" description="Maximaal 1 MiB, 1.000 rijen en 20 kolommen. Het originele bestand wordt niet opgeslagen." />
          <CardContent>
            <form className="space-y-4" onSubmit={importCsv}>
              <label className="block"><span className="text-sm font-medium">Bronnaam</span><input value={sourceName} onChange={(event) => setSourceName(event.target.value)} required maxLength={128} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm" /></label>
              <label className="block"><span className="text-sm font-medium">CSV-inhoud</span><textarea value={csv} onChange={(event) => setCsv(event.target.value)} required rows={9} className="mt-1 w-full rounded-control border bg-surface p-3 font-mono text-sm" /></label>
              <Button type="submit" loading={importMutation.isPending}>Veilig importeren</Button>
            </form>
          </CardContent>
        </Card>
      ) : null}

      {current && ["uploaded", "mapped"].includes(current.status) ? (
        <Card>
          <CardHeader icon={<ShieldCheck aria-hidden="true" />} title="2. Mapping en validatie" description="De getoonde mapping wordt server-side toegepast; targets, permissions, protection, bronnen en capaciteit worden live gecontroleerd." />
          <CardContent className="space-y-5">
            <dl className="grid gap-3 text-sm sm:grid-cols-3">
              <Info label="Bronhash" value={current.sourceHash.slice(0, 16)} mono />
              <Info label="Rijen" value={String(current.counts.imported ?? current.rows.length)} />
              <Info label="Mapping" value={Object.entries(current.mapping).map(([key, value]) => `${key} → ${value}`).join(", ")} />
            </dl>
            <div className="grid gap-4 sm:grid-cols-3">
              <NumberField label="Canarygrootte" value={canarySize} setValue={setCanarySize} min={1} max={25} />
              <NumberField label="Chunkgrootte" value={chunkSize} setValue={setChunkSize} min={1} max={100} />
              <NumberField label="Stop na fouten" value={stopThreshold} setValue={setStopThreshold} min={1} max={100} />
            </div>
            <Button loading={previewMutation.isPending} onClick={() => previewMutation.mutate()}>Validatie en preview uitvoeren</Button>
          </CardContent>
        </Card>
      ) : null}

      {current && phase >= 3 ? (
        <>
          <SummaryStrip label="Bulksamenvatting" items={[
            { label: "Totaal", value: current.counts.total ?? current.rows.length, detail: "Geïmporteerde rijen" },
            { label: "Geselecteerd", value: included, detail: "Bevroren targetset", tone: "brand" },
            { label: "Geblokkeerd", value: current.counts.blocked ?? 0, detail: "Niet uitvoerbaar", tone: (current.counts.blocked ?? 0) > 0 ? "danger" : "success" },
            { label: "Geslaagd", value: current.counts.succeeded ?? 0, detail: "Gevalideerde resultaten", tone: "success" },
          ]} />
          <Card>
            <CardHeader title="Rijresultaten" description="Geblokkeerde, no-op en geldige rijen blijven allemaal zichtbaar en exporteerbaar." />
            <DataTableContainer className="rounded-none border-x-0 border-b-0 shadow-none">
              <DataTable className="min-w-[980px]">
                <DataTableHead><DataTableRow><DataTableHeaderCell>Rij</DataTableHeaderCell><DataTableHeaderCell>Operatie</DataTableHeaderCell><DataTableHeaderCell>Doel</DataTableHeaderCell><DataTableHeaderCell>SKU</DataTableHeaderCell><DataTableHeaderCell>Status</DataTableHeaderCell><DataTableHeaderCell>Diagnose</DataTableHeaderCell></DataTableRow></DataTableHead>
                <tbody className="divide-y">
                  {current.rows.map((row) => (
                    <DataTableRow key={row.rowNumber}>
                      <DataTableCell className="font-mono">{row.rowNumber}</DataTableCell>
                      <DataTableCell>{row.operation}</DataTableCell>
                      <DataTableCell className="font-mono text-xs">{row.targetObjectId?.slice(0, 12) ?? "Niet opgelost"}</DataTableCell>
                      <DataTableCell className="font-mono text-xs">{row.skuId?.slice(0, 12) ?? "Niet opgelost"}</DataTableCell>
                      <DataTableCell><StatusBadge tone={row.status === "succeeded" ? "success" : ["blocked", "failed"].includes(row.status) ? "danger" : ["queued", "running", "awaitingResume"].includes(row.status) ? "attention" : "neutral"}>{row.status}</StatusBadge></DataTableCell>
                      <DataTableCell><p>{row.resultMessage ?? (row.blockers.join(", ") || "Geldig")}</p>{row.warnings.length ? <p className="mt-1 text-xs text-warning">{row.warnings.join(", ")}</p> : null}</DataTableCell>
                    </DataTableRow>
                  ))}
                </tbody>
              </DataTable>
            </DataTableContainer>
          </Card>
        </>
      ) : null}

      {current?.status === "previewed" ? (
        <Card>
          <CardHeader icon={<CircleAlert aria-hidden="true" />} title="3. Bevestig bevroren targetset" description={`Er worden ${included} rijen geselecteerd. De canary bevat ${current.canarySize} rij(en); volgende chunks bevatten maximaal ${current.chunkSize}.`} />
          <CardContent className="space-y-4">
            {needsStrongConfirmation(current) ? <TypedConfirmation expected={requiredText} value={confirmationText} onChange={setConfirmationText} /> : null}
            <Button disabled={isDemo || !canExecute} loading={executeMutation.isPending} onClick={() => executeMutation.mutate()}><Play size={16} aria-hidden="true" />{isDemo ? "Uitvoering niet beschikbaar in demo" : "Canary starten"}</Button>
          </CardContent>
        </Card>
      ) : null}

      {current && phase === 4 ? (
        <Card>
          <CardHeader title="4. Uitvoeringsbesturing" description="Reeds gestarte actionjobs behouden hun eigen audittrail; pause en cancel voorkomen nieuwe chunks." />
          <CardContent className="flex flex-wrap items-center gap-3">
            <StatusBadge tone={current.status === "completed" ? "success" : current.status === "partiallySucceeded" || current.status === "pausedThreshold" ? "attention" : current.status === "cancelled" ? "danger" : "neutral"}>{current.status}</StatusBadge>
            {current.status === "running" ? <Button variant="secondary" loading={transitionMutation.isPending} onClick={() => transitionMutation.mutate("pause")}><Pause size={16} aria-hidden="true" />Pauzeren</Button> : null}
            {["paused", "pausedThreshold", "awaitingResume"].includes(current.status) ? <Button loading={transitionMutation.isPending} onClick={() => transitionMutation.mutate("resume")}><Play size={16} aria-hidden="true" />Volgende chunk</Button> : null}
            {!["completed", "partiallySucceeded", "cancelled"].includes(current.status) ? <Button variant="danger" loading={transitionMutation.isPending} onClick={() => transitionMutation.mutate("cancel")}><XCircle size={16} aria-hidden="true" />Annuleren</Button> : null}
            <a href={`/api/v1/licenses/bulk/${current.id}/export`} className="inline-flex h-10 items-center gap-2 rounded-control border bg-surface px-4 text-sm font-medium hover:bg-surface-raised"><Download size={16} aria-hidden="true" />Resultaat CSV</a>
          </CardContent>
        </Card>
      ) : null}
    </div>
  );
}

function needsStrongConfirmation(run?: BulkLicenseRun | null) {
  return Boolean(run?.rows.some((row) => row.included && row.operation === "remove"));
}

function Info({ label, value, mono = false }: { label: string; value: string; mono?: boolean }) {
  return <div><dt className="text-xs uppercase tracking-wide text-muted">{label}</dt><dd className={`mt-1 break-words ${mono ? "font-mono text-xs" : "font-medium"}`}>{value}</dd></div>;
}

function NumberField({ label, value, setValue, min, max }: { label: string; value: number; setValue: (value: number) => void; min: number; max: number }) {
  return <label><span className="text-sm font-medium">{label}</span><input type="number" min={min} max={max} value={value} onChange={(event) => setValue(Number(event.target.value))} className="mt-1 h-10 w-full rounded-control border bg-surface px-3 text-sm" /></label>;
}
