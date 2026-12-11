-- Microsoft Cloud Operations Platform logical persistence specification.
-- PostgreSQL 18 target. This file is normative at the logical level, not an executable production migration.
-- Implementation migrations may split tables/indexes but must preserve the invariants and tenant boundaries below.

CREATE EXTENSION IF NOT EXISTS pgcrypto;
CREATE EXTENSION IF NOT EXISTS pg_trgm;

CREATE SCHEMA IF NOT EXISTS platform;
CREATE SCHEMA IF NOT EXISTS inventory;
CREATE SCHEMA IF NOT EXISTS operations;
CREATE SCHEMA IF NOT EXISTS governance;
CREATE SCHEMA IF NOT EXISTS intelligence;
CREATE SCHEMA IF NOT EXISTS audit;

-- -----------------------------------------------------------------------------
-- PLATFORM / TENANT / AUTHORIZATION
-- -----------------------------------------------------------------------------

CREATE TABLE platform.tenants (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  external_tenant_id text NOT NULL,
  display_name text NOT NULL,
  primary_domain text,
  environment text NOT NULL CHECK (
    environment IN ('development','test','acceptance','sandbox','production','unknown')
  ),
  cloud text NOT NULL DEFAULT 'public',
  mode text NOT NULL DEFAULT 'read-only' CHECK (mode IN ('read-only','planning','change')),
  status text NOT NULL DEFAULT 'active' CHECK (status IN ('active','suspended','disabled')),
  encryption_context_id text NOT NULL,
  data_residency text NOT NULL,
  time_zone text NOT NULL DEFAULT 'Europe/Brussels',
  settings jsonb NOT NULL DEFAULT '{}'::jsonb,
  row_version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (external_tenant_id)
);

CREATE TABLE platform.platform_users (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  external_subject text,
  email text NOT NULL,
  display_name text NOT NULL,
  status text NOT NULL DEFAULT 'active' CHECK (status IN ('invited','active','disabled','locked','deleted')),
  auth_source text NOT NULL CHECK (auth_source IN ('bootstrapLocal','entraOidc','recovery')),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  last_login_at timestamptz,
  UNIQUE NULLS NOT DISTINCT (auth_source, external_subject),
  UNIQUE (email)
);

CREATE TABLE platform.sessions (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  actor_id uuid NOT NULL REFERENCES platform.platform_users(id),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  authentication_method text NOT NULL,
  session_hash text NOT NULL UNIQUE,
  tenant_context_version bigint NOT NULL DEFAULT 1,
  tenant_switched_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  last_seen_at timestamptz NOT NULL DEFAULT now(),
  idle_expires_at timestamptz NOT NULL,
  absolute_expires_at timestamptz NOT NULL,
  revoked_at timestamptz
);
CREATE INDEX ix_sessions_actor_expiry
  ON platform.sessions(actor_id, revoked_at, idle_expires_at);

CREATE TABLE platform.role_assignments (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  platform_user_id uuid NOT NULL REFERENCES platform.platform_users(id),
  tenant_id uuid REFERENCES platform.tenants(id),
  role_code text NOT NULL,
  scope jsonb NOT NULL DEFAULT '{}'::jsonb,
  assigned_by uuid REFERENCES platform.platform_users(id),
  created_at timestamptz NOT NULL DEFAULT now(),
  expires_at timestamptz,
  UNIQUE NULLS NOT DISTINCT (platform_user_id, tenant_id, role_code, scope)
);
CREATE INDEX ix_role_assignments_actor_scope ON platform.role_assignments(platform_user_id, tenant_id, role_code);

CREATE TABLE platform.tenant_access_grants (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  actor_id uuid NOT NULL REFERENCES platform.platform_users(id),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  status text NOT NULL CHECK (status IN ('active','expired','revoked','suspended')),
  delegation_model text NOT NULL CHECK (delegation_model IN ('direct','gdap','lighthouse')),
  domain_scopes jsonb NOT NULL,
  action_scopes jsonb NOT NULL,
  resource_scopes jsonb NOT NULL,
  relationship_reference text,
  customer_approved_at timestamptz,
  expires_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (actor_id, tenant_id)
);
CREATE INDEX ix_tenant_access_grants_active
  ON platform.tenant_access_grants(tenant_id, status, expires_at);

CREATE TABLE platform.delegated_admin_relationships (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  model text NOT NULL CHECK (model IN ('gdap','lighthouse')),
  external_relationship_id text NOT NULL,
  managing_tenant_reference text NOT NULL,
  status text NOT NULL CHECK (status IN ('active','pending','expired','revoked')),
  role_scopes jsonb NOT NULL,
  resource_scopes jsonb NOT NULL,
  customer_approved_at timestamptz,
  expires_at timestamptz,
  last_verified_at timestamptz NOT NULL,
  UNIQUE (tenant_id, model, external_relationship_id)
);

CREATE TABLE platform.user_preferences (
  platform_user_id uuid PRIMARY KEY REFERENCES platform.platform_users(id) ON DELETE CASCADE,
  locale text NOT NULL DEFAULT 'nl-BE',
  time_zone text NOT NULL DEFAULT 'Europe/Brussels',
  theme text NOT NULL DEFAULT 'system' CHECK (theme IN ('light','dark','system')),
  density text NOT NULL DEFAULT 'comfortable' CHECK (density IN ('compact','comfortable')),
  preferences jsonb NOT NULL DEFAULT '{}'::jsonb,
  row_version bigint NOT NULL DEFAULT 1,
  updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE platform.saved_views (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  owner_id uuid NOT NULL REFERENCES platform.platform_users(id),
  domain_code text NOT NULL,
  name text NOT NULL,
  filter_definition jsonb NOT NULL,
  column_definition jsonb NOT NULL DEFAULT '{}'::jsonb,
  sort_definition jsonb NOT NULL DEFAULT '[]'::jsonb,
  is_shared boolean NOT NULL DEFAULT false,
  row_version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, owner_id, domain_code, name)
);

CREATE TABLE platform.feature_flags (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid REFERENCES platform.tenants(id),
  code text NOT NULL,
  enabled boolean NOT NULL DEFAULT false,
  configuration jsonb NOT NULL DEFAULT '{}'::jsonb,
  owner text NOT NULL,
  expires_at timestamptz,
  row_version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE NULLS NOT DISTINCT (tenant_id, code)
);

-- A provider connection describes configuration and health, not a user's token cache.
CREATE TABLE platform.provider_connections (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  provider_code text NOT NULL,
  auth_mode text NOT NULL CHECK (auth_mode IN ('delegated','application','managedIdentity','mock','worker-zone')),
  status text NOT NULL CHECK (
    status IN ('notConfigured','connecting','connected','degraded','unavailable',
               'reauthenticationRequired','incompatible','disabled')
  ),
  configuration jsonb NOT NULL DEFAULT '{}'::jsonb,
  health jsonb NOT NULL DEFAULT '{}'::jsonb,
  module_or_api_versions jsonb NOT NULL DEFAULT '{}'::jsonb,
  last_health_at timestamptz,
  last_success_at timestamptz,
  row_version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tenant_id, provider_code, auth_mode)
);

-- Transient OAuth/OIDC/device-code/consent state. Secret values are application-encrypted.
CREATE TABLE platform.provider_auth_flows (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  provider_connection_id uuid NOT NULL REFERENCES platform.provider_connections(id) ON DELETE CASCADE,
  actor_id uuid NOT NULL REFERENCES platform.platform_users(id),
  flow_type text NOT NULL CHECK (flow_type IN ('oidc','authorizationCodePkce','deviceCode','adminConsent')),
  state_hash text NOT NULL,
  encrypted_transient_state bytea,
  key_id text,
  status text NOT NULL CHECK (status IN ('pending','completed','expired','failed','cancelled')),
  redirect_path text,
  created_at timestamptz NOT NULL DEFAULT now(),
  expires_at timestamptz NOT NULL,
  completed_at timestamptz,
  UNIQUE (state_hash)
);
CREATE INDEX ix_provider_auth_flows_expiry ON platform.provider_auth_flows(status, expires_at);

-- Delegated/application provider session material is bound to actor, tenant, provider and resource/audience.
CREATE TABLE platform.provider_sessions (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  provider_connection_id uuid NOT NULL REFERENCES platform.provider_connections(id) ON DELETE CASCADE,
  actor_id uuid REFERENCES platform.platform_users(id),
  account_subject text,
  resource_audience text NOT NULL,
  granted_scopes text[] NOT NULL DEFAULT '{}',
  observed_roles text[] NOT NULL DEFAULT '{}',
  encrypted_token_cache bytea,
  credential_reference text,
  key_id text,
  status text NOT NULL CHECK (status IN ('active','reauthenticationRequired','expired','revoked','disabled')),
  expires_at timestamptz,
  last_used_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  CHECK (encrypted_token_cache IS NULL OR key_id IS NOT NULL),
  UNIQUE NULLS NOT DISTINCT (provider_connection_id, actor_id, account_subject, resource_audience)
);

CREATE TABLE platform.capabilities (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  provider_connection_id uuid REFERENCES platform.provider_connections(id),
  actor_id uuid REFERENCES platform.platform_users(id),
  code text NOT NULL,
  availability text NOT NULL CHECK (availability IN ('available','readOnly','unavailable','experimental')),
  reason_code text,
  explanation text,
  required_conditions jsonb NOT NULL DEFAULT '[]'::jsonb,
  observed_conditions jsonb NOT NULL DEFAULT '[]'::jsonb,
  checked_at timestamptz NOT NULL,
  valid_until timestamptz,
  UNIQUE NULLS NOT DISTINCT (tenant_id, actor_id, code)
);
CREATE INDEX ix_capabilities_tenant_actor ON platform.capabilities(tenant_id, actor_id, code);

CREATE TABLE platform.protected_objects (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  object_id uuid,
  selector jsonb,
  protection_level text NOT NULL CHECK (protection_level IN ('observe','strongConfirm','blockBulk','blockWrite','immutable')),
  blocked_actions text[] NOT NULL DEFAULT '{}',
  reason text NOT NULL,
  immutable boolean NOT NULL DEFAULT false,
  created_by uuid REFERENCES platform.platform_users(id),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  CHECK ((object_id IS NOT NULL) <> (selector IS NOT NULL))
);
CREATE INDEX ix_protected_objects_tenant ON platform.protected_objects(tenant_id, protection_level);

-- -----------------------------------------------------------------------------
-- INVENTORY / SEARCH / HISTORY
-- -----------------------------------------------------------------------------

CREATE TABLE inventory.sync_runs (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  provider_code text NOT NULL,
  scope text NOT NULL,
  mode text NOT NULL CHECK (mode IN ('full','delta','scoped')),
  status text NOT NULL CHECK (status IN ('queued','running','cancelRequested','succeeded','partiallySucceeded','failed','cancelled')),
  requested_by uuid REFERENCES platform.platform_users(id),
  started_at timestamptz NOT NULL DEFAULT now(),
  completed_at timestamptz,
  counts jsonb NOT NULL DEFAULT '{}'::jsonb,
  errors jsonb NOT NULL DEFAULT '[]'::jsonb,
  correlation_id text NOT NULL,
  attempt integer NOT NULL DEFAULT 0 CHECK (attempt >= 0),
  retry_of_run_id uuid REFERENCES inventory.sync_runs(id),
  cancellation_requested_at timestamptz,
  heartbeat_at timestamptz
);
CREATE INDEX ix_sync_runs_scope ON inventory.sync_runs(tenant_id, provider_code, scope, started_at DESC);
CREATE INDEX ix_sync_runs_claim ON inventory.sync_runs(status, started_at);

CREATE TABLE inventory.delta_cursors (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  provider_code text NOT NULL,
  scope text NOT NULL,
  encrypted_cursor bytea NOT NULL,
  key_id text NOT NULL,
  provider_version text,
  obtained_at timestamptz NOT NULL,
  last_used_at timestamptz,
  invalidated_at timestamptz,
  UNIQUE (tenant_id, provider_code, scope)
);

CREATE TABLE inventory.managed_objects (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  provider_code text NOT NULL,
  external_id text NOT NULL,
  object_type text NOT NULL,
  display_name text NOT NULL,
  canonical_name text,
  status text,
  source_of_authority text NOT NULL DEFAULT 'unknown' CHECK (
    source_of_authority IN ('cloud','hybridOnPremises','external','platform','unknown')
  ),
  properties jsonb NOT NULL DEFAULT '{}'::jsonb,
  risk_summary text,
  health_summary text,
  external_version text,
  normalized_fingerprint text NOT NULL,
  collection_method text NOT NULL DEFAULT 'inventory',
  coverage jsonb NOT NULL DEFAULT '{}'::jsonb,
  collected_at timestamptz NOT NULL,
  fresh_until timestamptz,
  sync_run_id uuid REFERENCES inventory.sync_runs(id),
  deleted_at timestamptz,
  row_version bigint NOT NULL DEFAULT 1,
  UNIQUE (tenant_id, provider_code, object_type, external_id)
);
CREATE INDEX ix_managed_objects_tenant_type_name ON inventory.managed_objects(tenant_id, object_type, display_name);
CREATE INDEX ix_managed_objects_canonical_name ON inventory.managed_objects(tenant_id, canonical_name);
CREATE INDEX ix_managed_objects_freshness ON inventory.managed_objects(tenant_id, object_type, fresh_until);
CREATE INDEX ix_managed_objects_properties_gin ON inventory.managed_objects USING gin(properties);

CREATE TABLE inventory.relationships (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  source_object_id uuid NOT NULL REFERENCES inventory.managed_objects(id),
  target_object_id uuid NOT NULL REFERENCES inventory.managed_objects(id),
  relationship_type text NOT NULL,
  projection_type text NOT NULL DEFAULT 'direct' CHECK (projection_type IN ('direct','transitive')),
  coverage text NOT NULL DEFAULT 'unknown' CHECK (coverage IN ('complete','partial','unknown')),
  coverage_reason text,
  attributes jsonb NOT NULL DEFAULT '{}'::jsonb,
  source_provider text NOT NULL,
  confidence numeric(5,4) NOT NULL DEFAULT 1.0 CHECK (confidence >= 0 AND confidence <= 1),
  discovered_at timestamptz NOT NULL,
  verified_at timestamptz,
  valid_until timestamptz,
  deleted_at timestamptz,
  UNIQUE (tenant_id, source_object_id, target_object_id, relationship_type, projection_type)
);
CREATE INDEX ix_relationships_source ON inventory.relationships(tenant_id, source_object_id, relationship_type);
CREATE INDEX ix_relationships_target ON inventory.relationships(tenant_id, target_object_id, relationship_type);

CREATE TABLE inventory.search_documents (
  object_id uuid PRIMARY KEY REFERENCES inventory.managed_objects(id) ON DELETE CASCADE,
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  object_type text NOT NULL,
  exact_terms text[] NOT NULL DEFAULT '{}',
  search_text text NOT NULL,
  search_vector tsvector GENERATED ALWAYS AS (to_tsvector('simple', coalesce(search_text,''))) STORED,
  updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_search_documents_fts ON inventory.search_documents USING gin(search_vector);
CREATE INDEX ix_search_documents_trgm ON inventory.search_documents USING gin(search_text gin_trgm_ops);
CREATE INDEX ix_search_documents_exact_terms ON inventory.search_documents USING gin(exact_terms);

CREATE TABLE inventory.snapshots (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  object_id uuid REFERENCES inventory.managed_objects(id),
  snapshot_type text NOT NULL,
  schema_version integer NOT NULL,
  captured_at timestamptz NOT NULL,
  captured_by uuid REFERENCES platform.platform_users(id),
  state jsonb NOT NULL,
  content_hash text NOT NULL,
  classification text NOT NULL CHECK (classification IN ('public','internal','confidential','restricted')),
  retention_until timestamptz,
  UNIQUE (tenant_id, snapshot_type, content_hash)
);

-- -----------------------------------------------------------------------------
-- OPERATIONS / ACTIONS / WORKFLOWS / WORKERS
-- -----------------------------------------------------------------------------

CREATE TABLE operations.worker_instances (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  worker_code text NOT NULL,
  instance_id text NOT NULL,
  status text NOT NULL CHECK (status IN ('registering','online','draining','offline','incompatible','revoked')),
  contract_version text NOT NULL,
  image_version text,
  supported_operations jsonb NOT NULL DEFAULT '{}'::jsonb,
  module_versions jsonb NOT NULL DEFAULT '{}'::jsonb,
  capabilities jsonb NOT NULL DEFAULT '{}'::jsonb,
  registered_at timestamptz NOT NULL DEFAULT now(),
  last_heartbeat_at timestamptz,
  revoked_at timestamptz,
  UNIQUE (worker_code, instance_id)
);
CREATE INDEX ix_worker_instances_health ON operations.worker_instances(status, last_heartbeat_at);

CREATE TABLE operations.worker_zones (
  code text PRIMARY KEY,
  display_name text NOT NULL,
  zone_type text NOT NULL CHECK (zone_type IN ('cloud','hybrid')),
  status text NOT NULL CHECK (status IN ('healthy','degraded','unavailable','disabled')),
  network_boundary text NOT NULL,
  trust_policy jsonb NOT NULL
);

CREATE TABLE operations.worker_tenant_assignments (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  worker_id text NOT NULL,
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  zone_code text NOT NULL REFERENCES operations.worker_zones(code),
  provider_code text NOT NULL,
  operations jsonb NOT NULL,
  active boolean NOT NULL DEFAULT true,
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (worker_id, tenant_id, provider_code)
);
CREATE INDEX ix_worker_tenant_assignments_active
  ON operations.worker_tenant_assignments(tenant_id, active);

CREATE TABLE platform.hybrid_directory_profiles (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL UNIQUE REFERENCES platform.tenants(id),
  worker_zone_code text NOT NULL REFERENCES operations.worker_zones(code),
  forest_name text NOT NULL,
  domain_name text NOT NULL,
  connector_type text NOT NULL CHECK (connector_type IN ('entra-cloud-sync','entra-connect-sync')),
  status text NOT NULL CHECK (status IN ('healthy','degraded','unavailable','disabled')),
  diagnostics jsonb NOT NULL,
  last_successful_sync_at timestamptz,
  updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE operations.worker_auth_nonces (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  worker_instance_id uuid NOT NULL REFERENCES operations.worker_instances(id) ON DELETE CASCADE,
  nonce_hash text NOT NULL,
  purpose text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  expires_at timestamptz NOT NULL,
  consumed_at timestamptz,
  UNIQUE (nonce_hash)
);

CREATE TABLE operations.action_previews (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  actor_id uuid NOT NULL REFERENCES platform.platform_users(id),
  action_code text NOT NULL,
  action_version integer NOT NULL,
  target_snapshot jsonb NOT NULL,
  parameters jsonb NOT NULL,
  current_state jsonb NOT NULL,
  proposed_state jsonb NOT NULL,
  impact jsonb NOT NULL,
  guardrails jsonb NOT NULL,
  capability_snapshot jsonb NOT NULL DEFAULT '{}'::jsonb,
  fingerprint text NOT NULL,
  status text NOT NULL CHECK (status IN ('ready','consumed','expired','stale','blocked')),
  created_at timestamptz NOT NULL DEFAULT now(),
  expires_at timestamptz NOT NULL,
  consumed_at timestamptz
);
CREATE INDEX ix_action_previews_expiry ON operations.action_previews(status, expires_at);

CREATE TABLE operations.workflow_definitions (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  code text NOT NULL,
  version integer NOT NULL,
  definition jsonb NOT NULL,
  definition_hash text NOT NULL,
  status text NOT NULL CHECK (status IN ('draft','active','deprecated','disabled')),
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (code, version)
);

CREATE TABLE operations.workflow_previews (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  actor_id uuid NOT NULL REFERENCES platform.platform_users(id),
  definition_id uuid NOT NULL REFERENCES operations.workflow_definitions(id),
  inputs jsonb NOT NULL,
  target_snapshot jsonb NOT NULL,
  planned_steps jsonb NOT NULL,
  impact jsonb NOT NULL,
  guardrails jsonb NOT NULL,
  fingerprint text NOT NULL,
  status text NOT NULL CHECK (status IN ('ready','consumed','expired','stale','blocked')),
  created_at timestamptz NOT NULL DEFAULT now(),
  expires_at timestamptz NOT NULL,
  consumed_at timestamptz
);

CREATE TABLE operations.action_runs (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  actor_id uuid NOT NULL REFERENCES platform.platform_users(id),
  preview_id uuid NOT NULL REFERENCES operations.action_previews(id),
  action_code text NOT NULL,
  action_version integer NOT NULL,
  risk text NOT NULL CHECK (risk IN ('low','medium','high','critical')),
  reversibility text NOT NULL CHECK (reversibility IN ('full','limited','compensationOnly','none')),
  status text NOT NULL CHECK (
    status IN ('queued','running','waitingExternal','validating','cancelRequested','succeeded',
               'partiallySucceeded','failed','validationUnknown','cancelled')
  ),
  reason text,
  reference text,
  idempotency_key text NOT NULL,
  correlation_id text NOT NULL,
  started_at timestamptz,
  completed_at timestamptz,
  result jsonb,
  validation jsonb,
  row_version bigint NOT NULL DEFAULT 1,
  UNIQUE (tenant_id, idempotency_key)
);

CREATE TABLE operations.workflow_runs (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  actor_id uuid NOT NULL REFERENCES platform.platform_users(id),
  definition_id uuid NOT NULL REFERENCES operations.workflow_definitions(id),
  preview_id uuid REFERENCES operations.workflow_previews(id),
  status text NOT NULL CHECK (
    status IN ('draft','previewReady','stale','confirmed','queued','running','waiting','cancelRequested',
               'compensating','blocked','expired','succeeded','partiallySucceeded','failed','cancelled',
               'needsManualIntervention')
  ),
  current_step text,
  inputs jsonb NOT NULL,
  state jsonb NOT NULL DEFAULT '{}'::jsonb,
  reason text,
  reference text,
  idempotency_key text NOT NULL,
  correlation_id text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  started_at timestamptz,
  completed_at timestamptz,
  row_version bigint NOT NULL DEFAULT 1,
  UNIQUE (tenant_id, idempotency_key)
);

CREATE TABLE operations.action_confirmations (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  actor_id uuid NOT NULL REFERENCES platform.platform_users(id),
  action_preview_id uuid REFERENCES operations.action_previews(id),
  workflow_preview_id uuid REFERENCES operations.workflow_previews(id),
  confirmation_level text NOT NULL CHECK (confirmation_level IN ('standard','strong','typed','approval')),
  typed_phrase_hash text,
  acknowledged_risks jsonb NOT NULL DEFAULT '[]'::jsonb,
  confirmed_at timestamptz NOT NULL DEFAULT now(),
  client_context jsonb NOT NULL DEFAULT '{}'::jsonb,
  CHECK (num_nonnulls(action_preview_id, workflow_preview_id) = 1)
);

CREATE TABLE operations.jobs (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  action_run_id uuid REFERENCES operations.action_runs(id),
  workflow_run_id uuid REFERENCES operations.workflow_runs(id),
  job_type text NOT NULL,
  provider_code text,
  operation_code text,
  operation_version integer,
  input jsonb NOT NULL,
  status text NOT NULL CHECK (
    status IN ('queued','leased','running','waitingExternal','waitingForAuthentication','validating',
               'cancelRequested','recovering','succeeded','partial','failed','deadLetter','cancelled')
  ),
  priority integer NOT NULL DEFAULT 100,
  attempt integer NOT NULL DEFAULT 0,
  max_attempts integer NOT NULL DEFAULT 3,
  available_at timestamptz NOT NULL DEFAULT now(),
  worker_instance_id uuid REFERENCES operations.worker_instances(id),
  lease_id text,
  leased_at timestamptz,
  lease_expires_at timestamptz,
  heartbeat_at timestamptz,
  cancellation_requested_at timestamptz,
  idempotency_key text NOT NULL,
  correlation_id text NOT NULL,
  output jsonb,
  error jsonb,
  created_at timestamptz NOT NULL DEFAULT now(),
  completed_at timestamptz,
  CHECK (num_nonnulls(action_run_id, workflow_run_id) <= 1),
  UNIQUE (tenant_id, idempotency_key)
);
CREATE INDEX ix_jobs_claim ON operations.jobs(status, priority, available_at, created_at);
CREATE INDEX ix_jobs_lease_recovery ON operations.jobs(status, lease_expires_at);

CREATE TABLE operations.job_events (
  id bigserial PRIMARY KEY,
  job_id uuid NOT NULL REFERENCES operations.jobs(id),
  sequence integer NOT NULL,
  kind text NOT NULL CHECK (kind IN ('progress','warning','evidence','diagnostic','result','error','heartbeat')),
  payload jsonb NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (job_id, sequence)
);

CREATE TABLE operations.workflow_step_runs (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  workflow_run_id uuid NOT NULL REFERENCES operations.workflow_runs(id),
  step_id text NOT NULL,
  step_type text NOT NULL,
  attempt integer NOT NULL DEFAULT 1,
  status text NOT NULL CHECK (
    status IN ('pending','ready','running','waiting','compensating','succeeded','skipped','failed','cancelled','compensated')
  ),
  input jsonb,
  output jsonb,
  error jsonb,
  evidence jsonb NOT NULL DEFAULT '[]'::jsonb,
  next_check_at timestamptz,
  started_at timestamptz,
  completed_at timestamptz,
  UNIQUE (workflow_run_id, step_id, attempt)
);
CREATE INDEX ix_workflow_steps_due ON operations.workflow_step_runs(status, next_check_at);

CREATE TABLE operations.schedules (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  schedule_type text NOT NULL CHECK (schedule_type IN ('inventory','healthScan','retention','exportCleanup','action','workflow','lifecycle')),
  name text NOT NULL,
  target_code text NOT NULL,
  target_version integer NOT NULL DEFAULT 1,
  target_id uuid,
  input jsonb NOT NULL DEFAULT '{}'::jsonb,
  timing_kind text NOT NULL CHECK (timing_kind IN ('once','interval')),
  run_at timestamptz,
  repeat_every_minutes integer,
  time_zone text NOT NULL DEFAULT 'Europe/Brussels',
  maintenance_window_id uuid,
  requires_approval boolean NOT NULL DEFAULT false,
  intent_hash text NOT NULL,
  status text NOT NULL CHECK (status IN ('active','paused','completed','cancelled')),
  enabled boolean NOT NULL DEFAULT true,
  next_run_at timestamptz,
  last_run_at timestamptz,
  row_version bigint NOT NULL DEFAULT 1,
  created_by uuid REFERENCES platform.platform_users(id),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_schedules_due ON operations.schedules(enabled, next_run_at);

CREATE TABLE operations.maintenance_windows (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  name text NOT NULL,
  starts_at timestamptz NOT NULL,
  ends_at timestamptz NOT NULL,
  time_zone text NOT NULL,
  applies_to jsonb NOT NULL DEFAULT '[]'::jsonb,
  reason text NOT NULL,
  status text NOT NULL CHECK (status IN ('active','cancelled')),
  row_version bigint NOT NULL DEFAULT 1,
  created_by uuid NOT NULL REFERENCES platform.platform_users(id),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  CHECK (ends_at > starts_at)
);

ALTER TABLE operations.schedules
  ADD CONSTRAINT fk_schedule_maintenance_window
  FOREIGN KEY (maintenance_window_id) REFERENCES operations.maintenance_windows(id);

CREATE TABLE operations.schedule_occurrences (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  schedule_id uuid NOT NULL REFERENCES operations.schedules(id),
  planned_for timestamptz NOT NULL,
  status text NOT NULL CHECK (status IN ('queued','revalidating','waitingWindow','waitingApproval','executing','succeeded','blocked','failed','cancelled')),
  attempt integer NOT NULL DEFAULT 0,
  approval_id uuid,
  action_run_id uuid REFERENCES operations.action_runs(id),
  workflow_run_id uuid REFERENCES operations.workflow_runs(id),
  failure_code text,
  safe_message text,
  correlation_id text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  started_at timestamptz,
  completed_at timestamptz,
  UNIQUE (tenant_id, schedule_id, planned_for)
);

CREATE TABLE operations.approval_requests (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  requester_id uuid NOT NULL REFERENCES platform.platform_users(id),
  approver_id uuid REFERENCES platform.platform_users(id),
  target_kind text NOT NULL CHECK (target_kind IN ('schedule','action','workflow','lifecycle')),
  target_id uuid NOT NULL,
  target_code text NOT NULL,
  target_version integer NOT NULL,
  environment text NOT NULL,
  canonical_input_hash text NOT NULL,
  target_set_hash text NOT NULL,
  preview_fingerprint text,
  intent_hash text NOT NULL,
  status text NOT NULL CHECK (status IN ('pending','approved','rejected','expired','invalidated','cancelled')),
  reason text NOT NULL,
  decision_reason text,
  created_at timestamptz NOT NULL DEFAULT now(),
  expires_at timestamptz NOT NULL,
  decided_at timestamptz
);
CREATE INDEX ix_approvals_inbox ON operations.approval_requests(tenant_id, status, expires_at);

CREATE TABLE operations.tasks (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  assignee_id uuid REFERENCES platform.platform_users(id),
  source_type text NOT NULL,
  source_id uuid NOT NULL,
  source_key text NOT NULL,
  title text NOT NULL,
  description text NOT NULL,
  priority text NOT NULL CHECK (priority IN ('low','normal','high','critical')),
  status text NOT NULL CHECK (status IN ('open','inProgress','completed','dismissed')),
  action_url text,
  due_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  completed_at timestamptz,
  UNIQUE (tenant_id, source_key)
);

CREATE TABLE operations.notifications (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  recipient_id uuid REFERENCES platform.platform_users(id),
  template_code text NOT NULL,
  template_version integer NOT NULL,
  audience jsonb NOT NULL,
  source_type text NOT NULL,
  source_id uuid NOT NULL,
  dedupe_key text NOT NULL,
  severity text NOT NULL CHECK (severity IN ('info','attention','warning','critical')),
  title text NOT NULL,
  message text NOT NULL,
  status text NOT NULL CHECK (status IN ('unread','read','archived')),
  created_at timestamptz NOT NULL DEFAULT now(),
  read_at timestamptz,
  UNIQUE (tenant_id, dedupe_key)
);

CREATE TABLE operations.lifecycle_policies (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  created_by uuid NOT NULL REFERENCES platform.platform_users(id),
  name text NOT NULL,
  scope text NOT NULL,
  inactive_days integer NOT NULL,
  repeat_every_minutes integer NOT NULL,
  enabled boolean NOT NULL DEFAULT true,
  next_run_at timestamptz NOT NULL,
  last_run_at timestamptz,
  row_version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE operations.lifecycle_runs (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  lifecycle_policy_id uuid NOT NULL REFERENCES operations.lifecycle_policies(id),
  status text NOT NULL CHECK (status IN ('queued','running','cancelRequested','succeeded','partiallySucceeded','failed','cancelled')),
  counts jsonb NOT NULL DEFAULT '{}'::jsonb,
  correlation_id text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  started_at timestamptz,
  completed_at timestamptz
);

CREATE TABLE operations.artifacts (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  artifact_type text NOT NULL CHECK (artifact_type IN ('export','report','evidence','supportBundle','workflowReport')),
  classification text NOT NULL CHECK (classification IN ('public','internal','confidential','restricted')),
  storage_provider text NOT NULL,
  storage_path text NOT NULL,
  content_type text NOT NULL,
  size_bytes bigint,
  content_hash text NOT NULL,
  encryption_key_id text,
  created_by uuid REFERENCES platform.platform_users(id),
  created_at timestamptz NOT NULL DEFAULT now(),
  expires_at timestamptz,
  deleted_at timestamptz,
  UNIQUE (tenant_id, storage_provider, storage_path)
);

CREATE TABLE operations.exports (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  requested_by uuid NOT NULL REFERENCES platform.platform_users(id),
  dataset text NOT NULL CHECK (dataset IN ('audit','changes','jobs','findings','workflows','supportBundle')),
  format text NOT NULL CHECK (format IN ('csv','json','zip')),
  purpose text NOT NULL,
  selection jsonb NOT NULL,
  fields jsonb NOT NULL,
  classification text NOT NULL CHECK (classification IN ('public','internal','confidential','restricted')),
  redaction_profile text NOT NULL,
  status text NOT NULL CHECK (status IN ('queued','running','ready','failed','expired','deleted')),
  correlation_id text NOT NULL,
  idempotency_key text NOT NULL,
  intent_hash text NOT NULL,
  storage_name text,
  content_type text,
  row_count integer,
  size_bytes bigint,
  sha256 text,
  failure_code text,
  failure_message text,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  expires_at timestamptz NOT NULL,
  completed_at timestamptz,
  UNIQUE (tenant_id, idempotency_key)
);

CREATE TABLE operations.export_download_grants (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  export_id uuid NOT NULL REFERENCES operations.exports(id) ON DELETE CASCADE,
  actor_id uuid NOT NULL REFERENCES platform.platform_users(id),
  token_hash text NOT NULL UNIQUE,
  created_at timestamptz NOT NULL DEFAULT now(),
  expires_at timestamptz NOT NULL,
  used_at timestamptz
);

CREATE TABLE operations.outbox (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid REFERENCES platform.tenants(id),
  event_type text NOT NULL,
  aggregate_type text,
  aggregate_id uuid,
  payload jsonb NOT NULL,
  occurred_at timestamptz NOT NULL DEFAULT now(),
  available_at timestamptz NOT NULL DEFAULT now(),
  claimed_at timestamptz,
  processed_at timestamptz,
  attempts integer NOT NULL DEFAULT 0,
  last_error text
);
CREATE INDEX ix_outbox_dispatch ON operations.outbox(processed_at, available_at, occurred_at);

-- -----------------------------------------------------------------------------
-- GOVERNANCE
-- -----------------------------------------------------------------------------

CREATE TABLE governance.findings (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  target_object_id uuid,
  target_type text NOT NULL,
  rule_code text NOT NULL,
  rule_version integer NOT NULL,
  fingerprint text NOT NULL,
  severity text NOT NULL CHECK (severity IN ('info','low','medium','high','critical')),
  status text NOT NULL CHECK (status IN ('new','assigned','inProgress','resolved','exception','unableToVerify','reopened')),
  title text NOT NULL,
  evidence jsonb NOT NULL,
  recommendation text,
  assigned_to uuid REFERENCES platform.platform_users(id),
  due_at timestamptz NOT NULL,
  first_detected_at timestamptz NOT NULL,
  last_detected_at timestamptz NOT NULL,
  resolved_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  row_version bigint NOT NULL DEFAULT 1,
  UNIQUE (tenant_id, fingerprint)
);
CREATE INDEX ix_findings_worklist ON governance.findings(tenant_id, status, severity, due_at);

CREATE TABLE governance.exceptions (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  finding_id uuid REFERENCES governance.findings(id),
  policy_code text,
  reason text NOT NULL,
  compensating_controls jsonb NOT NULL,
  owner_id uuid REFERENCES platform.platform_users(id),
  approver_id uuid REFERENCES platform.platform_users(id),
  starts_at timestamptz NOT NULL,
  expires_at timestamptz NOT NULL,
  review_at timestamptz NOT NULL,
  status text NOT NULL CHECK (status IN ('draft','active','expired','revoked','rejected','superseded')),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  CHECK (expires_at > starts_at)
);

CREATE TABLE governance.ownership_records (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  object_id uuid NOT NULL REFERENCES inventory.managed_objects(id),
  owner_type text NOT NULL CHECK (owner_type IN ('technical','business','security','cost','support')),
  owner_object_id uuid REFERENCES inventory.managed_objects(id),
  owner_text text,
  source text NOT NULL,
  valid_from timestamptz NOT NULL DEFAULT now(),
  valid_until timestamptz,
  row_version bigint NOT NULL DEFAULT 1,
  CHECK (num_nonnulls(owner_object_id, owner_text) = 1)
);
CREATE INDEX ix_ownership_object ON governance.ownership_records(tenant_id, object_id, owner_type);

-- -----------------------------------------------------------------------------
-- GROUNDED INTELLIGENCE
-- -----------------------------------------------------------------------------

CREATE TABLE intelligence.runs (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  actor_id uuid NOT NULL REFERENCES platform.platform_users(id),
  kind text NOT NULL CHECK (kind IN ('search','summary','diagnostic','report')),
  schema_version text NOT NULL,
  engine_mode text NOT NULL CHECK (engine_mode IN ('localDeterministic','disabled')),
  status text NOT NULL CHECK (status IN ('queued','running','succeeded','failed','cancelled')),
  input_hash text NOT NULL,
  intent jsonb NOT NULL,
  output jsonb NOT NULL,
  grounding jsonb NOT NULL,
  classification text NOT NULL CHECK (classification IN ('internal','confidential','restricted')),
  uncertainty text NOT NULL CHECK (uncertainty IN ('low','medium','high')),
  content_hash text NOT NULL,
  source_count integer NOT NULL CHECK (source_count >= 0),
  correlation_id text NOT NULL,
  row_version bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  completed_at timestamptz,
  retain_until timestamptz NOT NULL
);
CREATE INDEX ix_intelligence_runs_kind
  ON intelligence.runs(tenant_id, kind, created_at DESC);
CREATE INDEX ix_intelligence_runs_retention
  ON intelligence.runs(tenant_id, status, retain_until);

-- -----------------------------------------------------------------------------
-- AUDIT / CHANGE / INTEGRITY
-- -----------------------------------------------------------------------------

CREATE TABLE audit.events (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  sequence bigserial UNIQUE,
  occurred_at timestamptz NOT NULL DEFAULT now(),
  tenant_id uuid REFERENCES platform.tenants(id),
  actor_id uuid REFERENCES platform.platform_users(id),
  actor_type text NOT NULL DEFAULT 'user' CHECK (actor_type IN ('user','system','worker','recovery')),
  event_type text NOT NULL,
  target_type text,
  target_id text,
  action_run_id uuid REFERENCES operations.action_runs(id),
  workflow_run_id uuid REFERENCES operations.workflow_runs(id),
  job_id uuid REFERENCES operations.jobs(id),
  correlation_id text NOT NULL,
  classification text NOT NULL CHECK (classification IN ('public','internal','confidential','restricted')),
  summary text NOT NULL,
  payload text NOT NULL,
  payload_hash text NOT NULL,
  previous_event_hash text,
  event_hash text NOT NULL
);
CREATE INDEX ix_audit_events_tenant_time ON audit.events(tenant_id, occurred_at DESC);
CREATE INDEX ix_audit_events_correlation ON audit.events(correlation_id);
CREATE INDEX ix_audit_events_target ON audit.events(tenant_id, target_type, target_id, occurred_at DESC);

CREATE TABLE audit.change_records (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
  action_run_id uuid NOT NULL REFERENCES operations.action_runs(id),
  target_object_id uuid REFERENCES inventory.managed_objects(id),
  before_state jsonb,
  proposed_state jsonb NOT NULL,
  after_state jsonb,
  execution_result jsonb,
  validation_result jsonb,
  redaction_profile text,
  provider_request_ids text[] NOT NULL DEFAULT '{}',
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (action_run_id, target_object_id)
);

CREATE TABLE audit.integrity_checkpoints (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  first_sequence bigint NOT NULL,
  last_sequence bigint NOT NULL,
  event_count bigint NOT NULL,
  root_hash text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  created_by text NOT NULL,
  external_anchor_reference text,
  verification_status text NOT NULL DEFAULT 'unverified' CHECK (verification_status IN ('unverified','verified','failed')),
  CHECK (last_sequence >= first_sequence)
);

-- -----------------------------------------------------------------------------
-- LOGICAL INVARIANTS IMPLEMENTATION MUST ENFORCE
-- -----------------------------------------------------------------------------
-- 1. Every tenant-scoped query is filtered by tenant_id server-side.
-- 2. Audit append and durable action/job intent commit atomically; if audit cannot commit, provider writes fail closed.
-- 3. Tokens/credentials are encrypted or referenced, never stored in job/action/workflow payloads.
-- 4. Preview consumption and action/workflow creation are atomic and protected by expiry/fingerprint/concurrency checks.
-- 5. Worker leases, nonces and token grants are short-lived and bound to job, operation, tenant and worker instance.
-- 6. Provider results may be eventual; unknown validation state is distinct from failure or success.
-- 7. Normal application roles cannot update/delete audit.events or audit.change_records.
-- 8. Retention deletes artifacts and expired operational data through audited jobs, never silent cascade from a tenant delete.
-- 9. Terminal intelligence runs are immutable; raw prompts and secret material are never persisted.
-- 10. Platform roles and provider login never imply tenant access; an active customer-approved tenant_access_grant is also required.
-- 11. Tenant switches update platform.sessions atomically and every object/preview/run lookup re-applies the active tenant predicate.
-- 12. Workers can claim only jobs covered by a server-owned worker_tenant_assignment; a worker-supplied tenant is never trusted.
-- 13. Sovereign-cloud authority, Graph and ARM endpoints remain a fixed tuple; tokens and sessions are never reused cross-cloud.
-- 14. Hybrid directory collection is read-only and tenant-zone-bound; no Domain Admin credential, AD write or source-of-authority transfer is stored in a job.
