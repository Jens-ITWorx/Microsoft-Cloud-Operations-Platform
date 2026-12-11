import type { components } from "@mcop/api-client";

export type SessionContext = components["schemas"]["SessionContext"];
export type BuildInformation = components["schemas"]["BuildInformation"];
export type SetupStatus = components["schemas"]["SetupStatus"];
export type BootstrapAdminRequest = components["schemas"]["BootstrapAdminRequest"];
export type TenantProfileInput = components["schemas"]["TenantProfileInput"];
export type RecoveryLoginRequest = components["schemas"]["RecoveryLoginRequest"];
export type TenantContext = components["schemas"]["TenantContext"];
export type ObjectCollection = components["schemas"]["ObjectCollection"];
export type ManagedObjectDetail = components["schemas"]["ManagedObjectDetail"];
export type ManagedObjectSummary = components["schemas"]["ManagedObjectSummary"];
export type IdentityObjectDetail = components["schemas"]["IdentityObjectDetail"];
export type IdentityRelationship = components["schemas"]["IdentityRelationship"];
export type ActionDefinitionSummary = components["schemas"]["ActionDefinitionSummary"];
export type ActionPreview = components["schemas"]["ActionPreview"];
export type ActionRun = components["schemas"]["ActionRun"];
export type AuditEventCollection = components["schemas"]["AuditEventCollection"];
export type Capability = components["schemas"]["Capability"];
export type WriteReadiness = components["schemas"]["WriteReadiness"];
export type ProviderHealth = components["schemas"]["ProviderHealth"];
export type ProviderConnectRequest = components["schemas"]["ProviderConnectRequest"];
export type AuthFlowReference = components["schemas"]["AuthFlowReference"];
export type SyncRunRequest = components["schemas"]["SyncRunRequest"];
export type SyncRun = components["schemas"]["SyncRun"];
export type OperationReference = components["schemas"]["OperationReference"];
export type AzureSubscription = components["schemas"]["AzureSubscription"];
export type AzureResourceSummary = components["schemas"]["AzureResourceSummary"];
export type AzureResourceCollection = components["schemas"]["AzureResourceCollection"];
export type AzureRelationship = components["schemas"]["AzureRelationship"];
export type AzureResourceDetail = components["schemas"]["AzureResourceDetail"];
export type WorkflowDefinitionSummary = components["schemas"]["WorkflowDefinitionSummary"];
export type WorkflowPreview = components["schemas"]["WorkflowPreview"];
export type WorkflowRun = components["schemas"]["WorkflowRun"];
export type WorkflowReport = components["schemas"]["WorkflowReport"];
export type Finding = components["schemas"]["Finding"];
export type FindingCollection = components["schemas"]["FindingCollection"];
export type FindingPatch = components["schemas"]["FindingPatch"];
export type HealthScanRequest = components["schemas"]["HealthScanRequest"];
export type ProtectedObject = components["schemas"]["ProtectedObject"];
export type ProtectedObjectCreate = components["schemas"]["ProtectedObjectCreate"];
export type ChangeRecordCollection = components["schemas"]["ChangeRecordCollection"];
export type AuditIntegrity = components["schemas"]["AuditIntegrity"];
export type OperationalJob = components["schemas"]["OperationalJob"];
export type OperationalJobCollection = components["schemas"]["OperationalJobCollection"];
export type SyncRunSummary = components["schemas"]["SyncRunSummary"];
export type WorkflowRunSummary = components["schemas"]["WorkflowRunSummary"];
export type OperationsOverview = components["schemas"]["OperationsOverview"];
export type CorrelationTrace = components["schemas"]["CorrelationTrace"];
export type ExportRequest = components["schemas"]["ExportRequest"];
export type ExportRecord = components["schemas"]["ExportRecord"];
export type ExportDownloadToken = components["schemas"]["ExportDownloadToken"];
export type OperationsPlatformSnapshot = components["schemas"]["OperationsPlatformSnapshot"];
export type MaintenanceWindow = components["schemas"]["MaintenanceWindow"];
export type MaintenanceWindowCreate = components["schemas"]["MaintenanceWindowCreate"];
export type OperationalSchedule = components["schemas"]["OperationalSchedule"];
export type ScheduleCreate = components["schemas"]["ScheduleCreate"];
export type ScheduleOccurrence = components["schemas"]["ScheduleOccurrence"];
export type ApprovalRequest = components["schemas"]["ApprovalRequest"];
export type OperationalTask = components["schemas"]["OperationalTask"];
export type OperationalNotification = components["schemas"]["OperationalNotification"];
export type SavedView = components["schemas"]["SavedView"];
export type LifecyclePolicy = components["schemas"]["LifecyclePolicy"];
export type LifecycleRun = components["schemas"]["LifecycleRun"];
export type IdentityGovernanceItem = components["schemas"]["IdentityGovernanceItem"];
export type IdentityGovernanceRun = components["schemas"]["IdentityGovernanceRun"];
export type IdentityGovernanceSection = components["schemas"]["IdentityGovernanceSection"];
export type IdentityGovernanceSnapshot = components["schemas"]["IdentityGovernanceSnapshot"];
export type IdentityGovernanceSyncBatch = components["schemas"]["IdentityGovernanceSyncBatch"];
export type CollaborationProvider = components["schemas"]["CollaborationProvider"];
export type CollaborationSection = components["schemas"]["CollaborationSection"];
export type CollaborationSnapshot = components["schemas"]["CollaborationSnapshot"];
export type CollaborationSyncBatch = components["schemas"]["CollaborationSyncBatch"];
export type DeviceSnapshot = components["schemas"]["DeviceSnapshot"];
export type DeviceSyncRequest = components["schemas"]["DeviceSyncRequest"];
export type AzureGovernanceSnapshot = components["schemas"]["AzureGovernanceSnapshot"];
export type AzureGovernanceSyncRequest = components["schemas"]["AzureGovernanceSyncRequest"];
export type SecurityOperationsSnapshot = components["schemas"]["SecurityOperationsSnapshot"];
export type SecurityIncident = components["schemas"]["SecurityIncident"];
export type SecurityEvidenceMetadata = components["schemas"]["SecurityEvidenceMetadata"];
export type SecurityContainmentPreview = components["schemas"]["SecurityContainmentPreview"];
export type SecurityContainmentRun = components["schemas"]["SecurityContainmentRun"];
export type ConfigurationProfile = components["schemas"]["ConfigurationProfile"];
export type ConfigurationSnapshotMetadata = components["schemas"]["ConfigurationSnapshotMetadata"];
export type ConfigurationBaseline = components["schemas"]["ConfigurationBaseline"];
export type ConfigurationBaselineManifest = components["schemas"]["ConfigurationBaselineManifest"];
export type ConfigurationDrift = components["schemas"]["ConfigurationDrift"];
export type ConfigurationRecoveryPreview = components["schemas"]["ConfigurationRecoveryPreview"];
export type ConfigurationRecoveryRun = components["schemas"]["ConfigurationRecoveryRun"];
export type ConfigurationRecoverySnapshot = components["schemas"]["ConfigurationRecoverySnapshot"];
export type RecoveryPlaybookRun = components["schemas"]["RecoveryPlaybookRun"];
export type IntelligenceOverview = components["schemas"]["IntelligenceOverview"];
export type IntelligenceSearchPlan = components["schemas"]["IntelligenceSearchPlan"];
export type IntelligenceRun = components["schemas"]["IntelligenceRun"];
export type TenancyOverview = components["schemas"]["TenancyOverview"];
export type TenantProfileUpdate = components["schemas"]["TenantProfileUpdate"];
export type TenantSwitchResult = components["schemas"]["TenantSwitchResult"];
export type TenantComparison = components["schemas"]["TenantComparison"];
export type TenantComparisonRequest = components["schemas"]["TenantComparisonRequest"];

export interface LicenseServicePlan {
  servicePlanId: string;
  servicePlanName: string;
  provisioningStatus: string;
  appliesTo: string;
}

export interface LicenseSku {
  skuId: string;
  skuPartNumber: string;
  capabilityStatus: string;
  appliesTo: string;
  enabledUnits: number;
  consumedUnits: number;
  availableUnits: number;
  warningUnits: number;
  suspendedUnits: number;
  lockedOutUnits: number;
  servicePlans: LicenseServicePlan[];
  freshness: { state: string; collectedAt?: string | null; freshUntil?: string | null; source: string };
}

export interface UserLicenseAssignment {
  userObjectId: string;
  skuId: string;
  skuPartNumber: string;
  source: string;
  assignedByGroupObjectId?: string | null;
  assignedByGroupExternalId?: string | null;
  disabledPlanIds: string[];
  assignmentState: string;
  assignmentError?: string | null;
  servicePlans: LicenseServicePlan[];
  freshness: { state: string; collectedAt?: string | null; freshUntil?: string | null; source: string };
}

export interface LicenseInventory {
  skus: LicenseSku[];
  assignments: UserLicenseAssignment[];
  freshness: { state: string; collectedAt?: string | null; freshUntil?: string | null; source: string };
  readCapability?: Capability | null;
  writeCapability?: Capability | null;
  diagnostics: string[];
}

export interface UserLicensing {
  user: ManagedObjectSummary;
  assignments: UserLicenseAssignment[];
  availableSkus: LicenseSku[];
  freshness: { state: string; collectedAt?: string | null; freshUntil?: string | null; source: string };
  actions: ActionDefinitionSummary[];
  warnings: string[];
}

export interface MailboxSummary {
  id: string;
  externalId: string;
  displayName: string;
  mailboxType: string;
  primarySmtpAddress: string;
  totalItemSizeBytes?: number | null;
  prohibitSendQuotaBytes?: number | null;
  externalForwardingEnabled: boolean;
  freshness: { state: string; collectedAt?: string | null; freshUntil?: string | null; source: string };
}

export interface MailboxDelegation {
  relationshipId: string;
  permissionType: "FullAccess" | "SendAs" | "SendOnBehalf" | string;
  projectionType: "direct" | "group" | string;
  trusteeObjectId: string;
  trusteeDisplayName: string;
  trusteeObjectType: string;
  trusteeExternalId: string;
  freshness: { state: string; collectedAt?: string | null; freshUntil?: string | null; source: string };
}

export interface MailboxCollection {
  items: MailboxSummary[];
  page: { nextCursor?: string | null; count: number };
  freshness: { state: string; collectedAt?: string | null; freshUntil?: string | null; source: string };
  readCapability?: Capability | null;
  diagnostics: string[];
}

export interface MailboxDetail {
  mailbox: MailboxSummary;
  aliases: string[];
  quota: Record<string, unknown>;
  archive: Record<string, unknown>;
  forwarding: Record<string, unknown>;
  automaticReply: Record<string, unknown>;
  delegations: MailboxDelegation[];
  actions: ActionDefinitionSummary[];
  warnings: string[];
}

export interface BulkLicenseRow {
  rowNumber: number;
  operation: string;
  targetObjectId?: string | null;
  skuId?: string | null;
  included: boolean;
  status: string;
  currentState: Record<string, unknown>;
  proposedState: Record<string, unknown>;
  impact: Record<string, unknown>;
  warnings: string[];
  blockers: string[];
  actionPreviewId?: string | null;
  actionRunId?: string | null;
  resultCode?: string | null;
  resultMessage?: string | null;
}

export interface BulkLicenseRun {
  id: string;
  status: string;
  sourceName: string;
  sourceHash: string;
  mapping: Record<string, string>;
  counts: Record<string, number>;
  previewFingerprint?: string | null;
  canarySize: number;
  chunkSize: number;
  stopFailureThreshold: number;
  rows: BulkLicenseRow[];
  createdAt: string;
  updatedAt: string;
  completedAt?: string | null;
  correlationId: string;
}

export interface Problem {
  type?: string;
  title: string;
  status: number;
  code: string;
  detail: string;
  correlationId?: string;
  recoveryActions?: unknown[];
}

let csrfToken: string | null = null;
let csrfRefresh: Promise<void> | null = null;

/** Bovengrens per API-aanroep; zonder deze grens blijft een hangende request de UI oneindig laden. */
const REQUEST_TIMEOUT_MS = 30_000;

export class ApiError extends Error {
  constructor(public readonly problem: Problem) {
    super(problem.detail);
    this.name = "ApiError";
  }
}

/** Transportfouten zijn geen HTTP-antwoord; ze krijgen status 0 zodat retrybeleid ze apart kan behandelen. */
export function isTransportProblem(problem: Problem): boolean {
  return problem.status === 0;
}

function transportProblem(cause: unknown): Problem {
  const aborted = cause instanceof DOMException && cause.name === "TimeoutError";
  return aborted
    ? {
        title: "Verzoek duurde te lang",
        status: 0,
        code: "network.timeout",
        detail: "De API antwoordde niet binnen de veilige tijdslimiet. Controleer de verbinding en probeer opnieuw.",
      }
    : {
        title: "Geen verbinding met MCOP",
        status: 0,
        code: "network.unavailable",
        detail: "De API is niet bereikbaar. Controleer de netwerkverbinding en probeer opnieuw.",
      };
}

/**
 * Voert één fetch uit en normaliseert elke transportfout naar een ApiError.
 * Zonder deze normalisatie verwerpt fetch met een TypeError, die nergens in de UI
 * als ApiError wordt herkend en daardoor als permanente laadstatus blijft hangen.
 */
async function fetchOrThrow(input: string, init: RequestInit): Promise<Response> {
  try {
    return await fetch(input, { ...init, signal: init.signal ?? AbortSignal.timeout(REQUEST_TIMEOUT_MS) });
  } catch (cause) {
    if (cause instanceof DOMException && cause.name === "AbortError") throw cause;
    throw new ApiError(transportProblem(cause));
  }
}

async function refreshCsrfToken(): Promise<void> {
  csrfRefresh ??= (async () => {
    let response: Response;
    try {
      response = await fetchOrThrow("/api/v1/session", {
        method: "GET",
        headers: { Accept: "application/json" },
        credentials: "same-origin",
        cache: "no-store",
      });
    } catch {
      // Een onbereikbare API laat het bestaande token ongeldig achter; de
      // aanroeper krijgt de transportfout van zijn eigen request te zien.
      csrfToken = null;
      return;
    }

    if (!response.ok) {
      csrfToken = null;
      return;
    }

    csrfToken = response.headers.get("X-CSRF-Token");
  })().finally(() => {
    csrfRefresh = null;
  });
  await csrfRefresh;
}

function isUnsafeMethod(method: string): boolean {
  return !["GET", "HEAD", "OPTIONS"].includes(method);
}

async function sendApiRequest(path: string, init: RequestInit, unsafe: boolean): Promise<Response> {
  const headers = new Headers(init.headers);
  headers.set("Accept", "application/json");
  if (init.body) headers.set("Content-Type", "application/json");
  if (unsafe && csrfToken) headers.set("X-CSRF-Token", csrfToken);
  const response = await fetchOrThrow(path, { ...init, headers, credentials: "same-origin" });
  const receivedToken = response.headers.get("X-CSRF-Token");
  if (receivedToken) csrfToken = receivedToken;
  return response;
}

async function readProblem(response: Response, fallback: Problem): Promise<Problem> {
  try {
    return { ...fallback, ...(await response.json()) } as Problem;
  } catch {
    return fallback;
  }
}

/**
 * Leest een geslaagd antwoord. Een onleesbare body is óók een ApiError: elke
 * fout uit apiFetch is daarmee een ApiError, waardoor `!data` in de UI altijd
 * "nog aan het laden" betekent en nooit een stille, permanente laadstatus wordt.
 */
async function readPayload<T>(response: Response): Promise<T> {
  if (response.status === 204) return undefined as T;
  try {
    return (await response.json()) as T;
  } catch {
    throw new ApiError({
      title: "Onleesbaar antwoord",
      status: response.status,
      code: "response.malformed",
      detail: "De API gaf een antwoord dat niet als geldig JSON-contract kon worden gelezen.",
    });
  }
}

export async function apiFetch<T>(path: string, init: RequestInit = {}): Promise<T> {
  const unsafe = isUnsafeMethod((init.method ?? "GET").toUpperCase());
  if (unsafe && !csrfToken) await refreshCsrfToken();
  let response = await sendApiRequest(path, init, unsafe);
  if (!response.ok) {
    const fallback: Problem = { title: "API-fout", status: response.status, code: "response.unexpected", detail: "De API gaf geen bruikbaar foutcontract terug." };
    let problem = await readProblem(response, fallback);
    if (unsafe && problem.code === "csrf.invalid") {
      csrfToken = null;
      await refreshCsrfToken();
      if (csrfToken) {
        response = await sendApiRequest(path, init, unsafe);
        if (response.ok) return readPayload<T>(response);
        problem = await readProblem(response, { ...fallback, status: response.status });
      }
    }
    throw new ApiError(problem);
  }
  return readPayload<T>(response);
}

export async function apiDownload(
  path: string,
  downloadGrant: string,
): Promise<{ blob: Blob; fileName: string }> {
  if (!csrfToken) await refreshCsrfToken();
  const sendDownload = () => {
    const headers = new Headers({
      Accept: "application/octet-stream",
      "X-Export-Download-Grant": downloadGrant,
    });
    if (csrfToken) headers.set("X-CSRF-Token", csrfToken);
    return fetchOrThrow(path, {
      method: "POST",
      headers,
      credentials: "same-origin",
    });
  };
  let response = await sendDownload();
  if (!response.ok) {
    const fallback: Problem = {
      title: "Downloadfout",
      status: response.status,
      code: "export.downloadFailed",
      detail: "De gecontroleerde download kon niet worden voltooid.",
    };
    let problem = await readProblem(response, fallback);
    if (problem.code === "csrf.invalid") {
      csrfToken = null;
      await refreshCsrfToken();
      if (csrfToken) {
        response = await sendDownload();
        if (response.ok) {
          const disposition = response.headers.get("Content-Disposition") ?? "";
          const match = /filename="?([^";]+)"?/i.exec(disposition);
          return {
            blob: await response.blob(),
            fileName: match?.[1] ?? "mcop-export.bin",
          };
        }
        problem = await readProblem(response, { ...fallback, status: response.status });
      }
    }
    throw new ApiError(problem);
  }
  const disposition = response.headers.get("Content-Disposition") ?? "";
  const match = /filename="?([^";]+)"?/i.exec(disposition);
  return {
    blob: await response.blob(),
    fileName: match?.[1] ?? "mcop-export.bin",
  };
}
