# Contributing

Thank you for helping improve MCOP. Start with [`START_HERE.md`](START_HERE.md), then follow [`CODING_STANDARDS.md`](CODING_STANDARDS.md), the architecture documents, and the repository governance rules.

## Before opening a change

- Use synthetic tenant and customer data and placeholder identifiers.
- Do not commit secrets, certificates, tokens, live configuration, or production exports.
- Document permission and scope changes and keep Microsoft access least-privileged.
- Preserve tenant isolation, read/write separation, confirmation, approval, validation, and audit boundaries.
- Add negative tests for identity, authorization, and write-capable changes.
- Keep public APIs synchronized with OpenAPI and generated clients.

## Verify locally

Use Node.js 24.14.0, pnpm 10.34.0, .NET SDK 10.0.300 or a compatible 10.0 feature band, and Python 3.13.

```sh
pnpm install --frozen-lockfile
pnpm lint
pnpm test
pnpm build:web
dotnet restore Mcop.slnx --locked-mode
dotnet test Mcop.slnx --no-restore -c Release
python3 -m pip install -r scripts/requirements-spec-validation.txt
python3 scripts/validate-implementation-contracts.py
```

Follow the [Docker quick start](README.md#lokale-proef-met-docker) for the mock stack. To test guest access in Chromium, set `MCOP_WEB_URL=http://localhost:3000` and `MCOP_ENABLE_DEMO=true`, then run `pnpm test:e2e demo-readonly.spec.ts`. Use a disposable test database and synthetic tenant data for integration work.

## Pull requests

Keep changes focused and explain the user-visible result, security-boundary impact, tests performed, and honest limitations. Update `docs/IMPLEMENTATION_STATUS.md`, `docs/DECISIONS.md`, and `docs/OPEN_QUESTIONS.md` when their source-of-truth status changes.

By contributing, you agree that your contribution is distributed under the license selected for the repository. Until a root license is published, the source remains all rights reserved and contributions require explicit maintainer agreement.
