# Security policy

Microsoft Cloud Operations Platform handles privileged cloud-administration workflows. Please report suspected vulnerabilities privately; do not open a public issue with exploit details, tenant identifiers, app registrations, access or refresh tokens, certificates, customer data, audit exports, or production topology.

## Reporting

Use [GitHub private vulnerability reporting](https://github.com/Jens-ITWorx/Microsoft-Cloud-Operations-Platform/security/advisories/new) or the private security contact published on the owner's profile. Include the following details.

- the affected release or commit and component;
- minimal reproduction conditions, preferably using Mock Lab;
- expected and observed behaviour and likely impact;
- whether platform authentication, provider authorization, tenant isolation, typed actions, preview/confirmation, capability checks, audit integrity, exports, or secret handling are involved.

Redact tenant- and customer-specific values. Maintainers should acknowledge a complete report within five working days and coordinate disclosure only after a fix or mitigation is available.

## Security invariants

MCOP is read-only by default. Microsoft writes require live refresh, capability and authorization checks, preview and impact analysis, confirmation, typed allowlisted execution, validation, and append-only audit. Changes must not add arbitrary PowerShell execution, silent privilege escalation, cross-tenant fallback, or fallback to a more powerful identity.

Use synthetic data in tests and examples. Never commit live `.env` files, secrets, certificates, tokens, tenant IDs, production exports, or customer data.

## Supported versions

Until the first stable release, security fixes are applied to the latest release candidate on the default branch. Older candidates and development branches are unsupported.
