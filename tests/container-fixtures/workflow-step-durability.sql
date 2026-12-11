INSERT INTO platform.tenants
    ("Id", "ExternalTenantId", "DisplayName", "PrimaryDomain", "Environment", "Mode", "Cloud",
     "Status", "EncryptionContextId", "DataResidency", "CreatedAt", "ConcurrencyVersion")
VALUES
    ('70000000-0000-0000-0000-000000000001', 'workflow-upgrade-fixture', 'Workflow upgrade fixture',
     'workflow-upgrade.example', 'test', 'change', 'public', 'active',
     'tenant:70000000-0000-0000-0000-000000000001', 'tenant-cloud', CURRENT_TIMESTAMP, 1);

INSERT INTO platform.platform_users
    ("Id", "TenantId", "DisplayName", "Email", "DirectoryExternalId", "RolesJson")
VALUES
    ('70000000-0000-0000-0000-000000000002', '70000000-0000-0000-0000-000000000001',
     'Workflow upgrade actor', 'workflow-upgrade@example.invalid', 'workflow-upgrade-actor', '[]');

INSERT INTO operations.workflow_definitions
    ("Id", "Code", "Version", "Name", "Risk", "Availability", "DefinitionJson", "DefinitionHash", "CreatedAt")
VALUES
    ('70000000-0000-0000-0000-000000000010', 'WF-ONB-001', 1, 'Workflow upgrade fixture',
     'high', 'available', '{}', repeat('a', 64), CURRENT_TIMESTAMP);

INSERT INTO operations.workflow_previews
    ("Id", "TenantId", "ActorId", "WorkflowDefinitionId", "InputJson", "SnapshotJson", "StepPlanJson",
     "ImpactJson", "WarningsJson", "GuardrailsJson", "Fingerprint", "Status", "CorrelationId", "CreatedAt",
     "ExpiresAt", "ConsumedAt")
VALUES
    ('70000000-0000-0000-0000-000000000020', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000002', '70000000-0000-0000-0000-000000000010',
     '{}', '{}', '[]', '{}', '[]', '{}', repeat('b', 64), 'consumed', 'workflow-upgrade-mutating',
     CURRENT_TIMESTAMP, CURRENT_TIMESTAMP + interval '1 hour', CURRENT_TIMESTAMP),
    ('70000000-0000-0000-0000-000000000021', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000002', '70000000-0000-0000-0000-000000000010',
     '{}', '{}', '[]', '{}', '[]', '{}', repeat('c', 64), 'consumed', 'workflow-upgrade-nonmutating',
     CURRENT_TIMESTAMP, CURRENT_TIMESTAMP + interval '1 hour', CURRENT_TIMESTAMP),
    ('70000000-0000-0000-0000-000000000022', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000002', '70000000-0000-0000-0000-000000000010',
     '{}', '{}', '[]', '{}', '[]', '{}', repeat('d', 64), 'consumed', 'workflow-upgrade-terminal',
     CURRENT_TIMESTAMP, CURRENT_TIMESTAMP + interval '1 hour', CURRENT_TIMESTAMP);

INSERT INTO operations.workflow_runs
    ("Id", "TenantId", "ActorId", "WorkflowDefinitionId", "PreviewId", "Status", "CurrentStepId", "InputJson",
     "StateJson", "IdempotencyKey", "IntentHash", "CorrelationId", "CancellationReason", "CancellationRequestedAt",
     "NextAttemptAt", "ReportJson", "ReportHash", "CreatedAt", "UpdatedAt", "CompletedAt", "RowVersion")
VALUES
    ('70000000-0000-0000-0000-000000000030', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000002', '70000000-0000-0000-0000-000000000010',
     '70000000-0000-0000-0000-000000000020', 'running', 'create-user',
     '{"displayName":"Legacy mutating","userPrincipalName":"legacy.mutating@example.invalid","mailNickname":"legacy-mutating","usageLocation":"BE","provisionMailbox":false,"groupObjectIds":[],"licenseSkuIds":[],"reason":"upgrade fixture"}',
     '{}', 'workflow-upgrade-mutating', repeat('e', 64), 'workflow-upgrade-mutating', NULL, NULL, NULL, '{}', NULL,
     CURRENT_TIMESTAMP - interval '5 minutes', CURRENT_TIMESTAMP - interval '5 minutes', NULL, 1),
    ('70000000-0000-0000-0000-000000000031', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000002', '70000000-0000-0000-0000-000000000010',
     '70000000-0000-0000-0000-000000000021', 'running', 'preflight',
     '{"simulation":"persistentWait"}', '{}', 'workflow-upgrade-nonmutating', repeat('f', 64),
     'workflow-upgrade-nonmutating', NULL, NULL, NULL, '{}', NULL,
     CURRENT_TIMESTAMP - interval '5 minutes', CURRENT_TIMESTAMP - interval '5 minutes', NULL, 1),
    ('70000000-0000-0000-0000-000000000032', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000002', '70000000-0000-0000-0000-000000000010',
     '70000000-0000-0000-0000-000000000022', 'succeeded', 'validate-input', '{}', '{}',
     'workflow-upgrade-terminal', repeat('1', 64), 'workflow-upgrade-terminal', NULL, NULL, NULL, '{}', repeat('2', 64),
     CURRENT_TIMESTAMP - interval '10 minutes', CURRENT_TIMESTAMP - interval '9 minutes',
     CURRENT_TIMESTAMP - interval '9 minutes', 2);

INSERT INTO operations.workflow_step_runs
    ("Id", "TenantId", "WorkflowRunId", "StepId", "Type", "ActionCode", "Status", "Sequence", "Attempt",
     "InputJson", "OutputJson", "SafeMessage", "ErrorCode", "Retryable", "NextAttemptAt", "StartedAt",
     "CompletedAt", "UpdatedAt")
VALUES
    ('70000000-0000-0000-0000-000000000040', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000030', 'create-user', 'action', 'ACT-USER-006', 'running', 0, 1,
     '{}', '{}', NULL, NULL, TRUE, NULL, CURRENT_TIMESTAMP - interval '5 minutes', NULL,
     CURRENT_TIMESTAMP - interval '5 minutes'),
    ('70000000-0000-0000-0000-000000000041', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000031', 'preflight', 'validate', NULL, 'running', 0, 1,
     '{}', '{}', NULL, NULL, TRUE, NULL, CURRENT_TIMESTAMP - interval '5 minutes', NULL,
     CURRENT_TIMESTAMP - interval '5 minutes'),
    ('70000000-0000-0000-0000-000000000042', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000032', 'validate-input', 'validate', NULL, 'succeeded', 0, 1,
     '{}', '{}', 'Legacy terminal attempt', NULL, FALSE, NULL, CURRENT_TIMESTAMP - interval '10 minutes',
     CURRENT_TIMESTAMP - interval '9 minutes', CURRENT_TIMESTAMP - interval '9 minutes');

INSERT INTO operations.workflow_step_attempts
    ("Id", "TenantId", "WorkflowRunId", "WorkflowStepRunId", "Attempt", "Status", "ErrorCode", "SafeMessage",
     "EvidenceJson", "StartedAt", "CompletedAt")
VALUES
    ('70000000-0000-0000-0000-000000000050', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000030', '70000000-0000-0000-0000-000000000040', 1, 'running',
     NULL, NULL, '{}', CURRENT_TIMESTAMP - interval '5 minutes', NULL),
    ('70000000-0000-0000-0000-000000000051', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000031', '70000000-0000-0000-0000-000000000041', 1, 'running',
     NULL, NULL, '{}', CURRENT_TIMESTAMP - interval '5 minutes', NULL),
    ('70000000-0000-0000-0000-000000000052', '70000000-0000-0000-0000-000000000001',
     '70000000-0000-0000-0000-000000000032', '70000000-0000-0000-0000-000000000042', 1, 'succeeded',
     NULL, 'Legacy terminal attempt', '{}', CURRENT_TIMESTAMP - interval '10 minutes',
     CURRENT_TIMESTAMP - interval '9 minutes');
