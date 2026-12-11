# Threat Model

## Assets
- Microsoft delegated/application tokens.
- Tenant- en subscriptioncontext.
- Providerpermissions.
- Audit- en changedata.
- Persoonsgegevens.
- Protected-objectconfiguratie.
- Worker operation registry.
- Database-encryptiesleutels.
- Exportbestanden.
- Platformadministratoraccounts.

## Trust boundaries
Browser/API, API/database, API/worker, worker/Microsoft, export/user, deployment/secrets.

## Belangrijkste bedreigingen

### T1 — Arbitrary command execution via worker
Mitigaties:
- typed allowlisted operation codes;
- schema validation;
- geen Invoke-Expression;
- immutable worker image;
- non-root;
- contract tests;
- parameters nooit in commandshellstring.

### T2 — Token leakage
- server-side tokenhandling;
- encryption;
- redaction;
- korte retentie;
- geen localStorage;
- geen logs/audit;
- audience/tenant validation.

### T3 — Cross-tenant data/action
- tenant ID op alle records;
- scoped queries;
- target-context validation;
- confirmation toont tenant;
- integration tests voor tenant isolation.

### T4 — Privilege escalation
- server-side authorization;
- platformroles los van Microsoftroles;
- capabilities;
- no fallback identity;
- audit role changes.

### T5 — Stale preview / TOCTOU
- preview fingerprint;
- live refresh;
- optimistic concurrency;
- targetset freeze;
- re-confirm bij verandering.

### T6 — Bulk blast radius
- count/percentage thresholds;
- protected selection;
- canary;
- stop threshold;
- bounded batch;
- immutable target list.

### T7 — Audit tampering
- append-only access path;
- restricted DB role;
- hashes;
- backup;
- no normal delete.

### T8 — Sensitive export exfiltration
- authorization;
- classification;
- row/field redaction;
- download audit;
- short expiry;
- no public URLs.

### T9 — CSRF/session hijack
- secure SameSite cookies;
- anti-forgery;
- CSP;
- session expiry;
- reauthentication for critical operations when later supported.

### T10 — Supply-chain compromise
- pinned dependencies/modules;
- vulnerability scan;
- minimal images;
- controlled update;
- SBOM later;
- no runtime package install in production.

### T11 — Provider response injection
- structured parsing;
- output encoding;
- no raw HTML;
- size limits;
- schema validation.

### T12 — Denial of service
- rate limiting;
- queue quotas;
- bounded parallelism;
- pagination;
- upload limits;
- circuit breakers.

## Security review gate
Iedere high/critical action krijgt een mini threat review en negatieve tests vóór merge.
