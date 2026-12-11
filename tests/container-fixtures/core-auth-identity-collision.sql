-- This state was valid before immutable Entra object-ID binding: the initial
-- operator could be reprovisioned after a UPN/configured-email change, leaving
-- two e-mail-keyed users with the same OIDC oid.
INSERT INTO platform.tenants
    ("Id", "ExternalTenantId", "DisplayName", "PrimaryDomain", "Environment", "Mode", "Cloud",
     "Status", "EncryptionContextId", "DataResidency", "CreatedAt", "ConcurrencyVersion")
VALUES
    ('71000000-0000-0000-0000-000000000001', 'identity-collision-fixture', 'Identity collision fixture',
     'identity-collision.example', 'test', 'change', 'public', 'active',
     'tenant:71000000-0000-0000-0000-000000000001', 'tenant-cloud', CURRENT_TIMESTAMP, 1);

INSERT INTO platform.platform_users
    ("Id", "TenantId", "DisplayName", "Email", "DirectoryExternalId", "RolesJson")
VALUES
    ('71000000-0000-0000-0000-000000000002', '71000000-0000-0000-0000-000000000001',
     'Legacy operator', 'legacy.operator@example.invalid', 'A1000000-0000-0000-0000-000000000001',
     '["Cloud Administrator"]'),
    ('71000000-0000-0000-0000-000000000003', '71000000-0000-0000-0000-000000000001',
     'Current operator', 'current.operator@example.invalid', 'a1000000-0000-0000-0000-000000000001',
     '["Platform Administrator","Cloud Administrator"]'),
    ('71000000-0000-0000-0000-000000000004', '71000000-0000-0000-0000-000000000001',
     'Older duplicate operator', 'older.operator@example.invalid', 'a1000000-0000-0000-0000-000000000001',
     '["Cloud Administrator"]');

INSERT INTO platform.sessions
    ("Id", "ActorId", "TenantId", "AuthenticationMethod", "SessionHash", "CreatedAt", "LastSeenAt",
     "IdleExpiresAt", "AbsoluteExpiresAt", "RevokedAt", "TenantContextVersion", "TenantSwitchedAt")
VALUES
    ('71000000-0000-0000-0000-000000000010', '71000000-0000-0000-0000-000000000002',
     '71000000-0000-0000-0000-000000000001', 'entra-oidc', repeat('a', 64),
     CURRENT_TIMESTAMP - interval '1 hour', CURRENT_TIMESTAMP - interval '1 minute',
     CURRENT_TIMESTAMP + interval '1 hour', CURRENT_TIMESTAMP + interval '1 day', NULL, 1, NULL),
    ('71000000-0000-0000-0000-000000000011', '71000000-0000-0000-0000-000000000004',
     '71000000-0000-0000-0000-000000000001', 'entra-oidc', repeat('b', 64),
     CURRENT_TIMESTAMP - interval '3 days', CURRENT_TIMESTAMP - interval '3 days',
     CURRENT_TIMESTAMP - interval '2 days', CURRENT_TIMESTAMP - interval '1 day', NULL, 1, NULL);

INSERT INTO platform.tenant_access_grants
    ("Id", "ActorId", "TenantId", "Status", "DelegationModel", "DomainScopesJson", "ActionScopesJson",
     "ResourceScopesJson", "RelationshipReference", "CustomerApprovedAt", "ExpiresAt", "CreatedAt", "UpdatedAt")
VALUES
    ('71000000-0000-0000-0000-000000000020', '71000000-0000-0000-0000-000000000002',
     '71000000-0000-0000-0000-000000000001', 'revoked', 'direct', '["tenant"]',
     '["read","compare","plan","execute"]', '["tenant"]',
     'oidc-initial:71000000-0000-0000-0000-000000000001', CURRENT_TIMESTAMP - interval '2 days', NULL,
     CURRENT_TIMESTAMP - interval '2 days', CURRENT_TIMESTAMP - interval '1 minute'),
    ('71000000-0000-0000-0000-000000000021', '71000000-0000-0000-0000-000000000003',
     '71000000-0000-0000-0000-000000000001', 'active', 'direct', '["tenant"]',
     '["read","compare","plan","execute"]', '["tenant"]',
     'oidc-initial:71000000-0000-0000-0000-000000000001', CURRENT_TIMESTAMP - interval '1 hour', NULL,
     CURRENT_TIMESTAMP - interval '1 hour', CURRENT_TIMESTAMP - interval '1 minute'),
    ('71000000-0000-0000-0000-000000000022', '71000000-0000-0000-0000-000000000004',
     '71000000-0000-0000-0000-000000000001', 'active', 'direct', '["tenant"]',
     '["read","compare","plan","execute"]', '["tenant"]',
     'oidc-initial:71000000-0000-0000-0000-000000000001', CURRENT_TIMESTAMP - interval '3 days', NULL,
     CURRENT_TIMESTAMP - interval '3 days', CURRENT_TIMESTAMP - interval '3 days');
