# Architecture Blueprint

> **Specification v2:** gebruik naast dit overzicht de detailed architecture onder `docs/01_architecture/`, in het bijzonder het hybride provider-executionmodel.

## 1. Doelarchitectuur

```text
Browser
  ↓ HTTPS
Next.js webinterface
  ↓
ASP.NET Core Platform API
  ├── Domain services
  ├── Capability engine
  ├── Workflow engine
  ├── Action orchestrator
  ├── Policy/finding engine
  ├── Audit service
  ├── Inventory/query service
  └── Background scheduler
  ↓
PostgreSQL + database-backed job queue
  ↓
Execution Router
  ├── .NET provider executor
  │   ├── Microsoft Graph / delta
  │   ├── Azure Resource Graph / ARM
  │   └── other official REST APIs
  └── Isolated PowerShell 7 Worker
      ├── Exchange Online
      ├── Teams/product-specific cmdlets
      ├── selected Az operations
      └── future hybrid providers
  ↓
Microsoft cloud APIs and modules
```

## 2. Deployable components
- `web`: Next.js frontend.
- `api`: ASP.NET Core API en background services.
- `worker-powershell`: geïsoleerde PowerShell 7 uitvoeringscontainer voor productspecifieke operations.
- `.NET provider executor`: hosted background executor in de API voor Graph/Azure/REST operations; later afzonderlijk schaalbaar.
- `postgres`: relationele persistentie.
- optioneel `reverse-proxy`: alleen wanneer niet via bestaande reverse proxy gepubliceerd.
- `mock-provider`: logisch onderdeel of profiel, geen extra productiecontainer vereist.

## 3. Belangrijkste architectuurregel
De browser kan nooit willekeurige PowerShelltekst uitvoeren. De API maakt jobs aan op basis van vooraf geregistreerde, typed en allowlisted action contracts. De worker accepteert alleen bekende action IDs, gestructureerde parameters en een ondertekend of intern geauthenticeerd jobcontract.

## 4. Lagen

### Presentation
Routes, objectpagina’s, formulieren, datatabellen, command palette, wizardflows, status- en foutpresentatie.

### Application
Use cases, autorisatie, capabilitychecks, previews, workflowcoördinatie, action orchestration en query services.

### Domain
Managed objects, relationships, findings, actions, workflows, changes, jobs, policies, protected objects en tenantcontext.

### Infrastructure
PostgreSQL, Microsoft providers, workertransport, encryptie, logging, caching, export en file storage.

## 5. Providercontract
Iedere provider implementeert conceptueel:
- connect/disconnect;
- capability discovery;
- permission diagnostics;
- health;
- inventory collectors;
- object fetchers;
- action handlers;
- validators;
- error normalization;
- throttling en retrymetadata.

Providerfouten worden vertaald naar een intern foutmodel met categorie, menselijke boodschap, hersteladvies, technische details en correlation ID.

## 6. PowerShell-worker
- PowerShell 7.
- Moduleversies gepind en centraal beheerd.
- Geen interactive shell vanuit UI.
- Geen `Invoke-Expression`.
- Geen onbeperkte scriptupload.
- Constrained action registry.
- JSON-invoer en JSON-uitvoer.
- Gestructureerde streams voor progress, warning, evidence en result.
- Parameterallowlists en schema-validatie.
- Time-outs, cancellation en heartbeat.
- Secret redaction.
- Pester-contracttests.
- Worker image version zichtbaar in UI.

## 7. Jobmodel
Statussen:
`Queued → Claimed → Running → WaitingExternal → Validating → Succeeded | PartiallySucceeded | Failed | Cancelled`

Eigenschappen:
- tenantcontext;
- actor;
- action/workflowversie;
- parameters;
- idempotency key;
- risk;
- previewhash;
- stale-checkversie;
- retries;
- heartbeat;
- progress;
- output references;
- correlation ID.

## 8. Workflowmodel
Een workflowdefinitie is versioneerbaar en bevat typed stappen:
- input;
- query;
- validation;
- condition;
- action;
- approval placeholder;
- wait/poll;
- manual checkpoint;
- export;
- notification;
- compensation.

Workflowruns bewaren per stap input, toestand, resultaat, retries en evidence. Hervatten na restart is verplicht.

## 9. Inventaris en synchronisatie
MVP gebruikt polling:
- initiële volledige sync tijdens first-run;
- configureerbare incrementele sync per provider;
- on-demand refresh per object;
- live read vóór write-acties;
- snapshots voor relevante configuraties.

Iedere record bevat `source`, `collectedAt`, `freshUntil`, `isLive`, `syncRunId` en eventueel `etag/version`.

## 10. Database
PostgreSQL-tabellen of aggregates:
- tenants;
- platform_users;
- roles;
- provider_connections;
- capabilities;
- managed_objects;
- object_properties;
- relationships;
- sync_runs;
- action_definitions;
- action_runs;
- workflow_definitions;
- workflow_runs;
- workflow_steps;
- jobs;
- findings;
- exceptions;
- protected_objects;
- change_records;
- audit_events;
- saved_views;
- user_preferences;
- export_records;
- secrets_metadata.

Grote ruwe providerpayloads worden beperkt opgeslagen en krijgen retentie. Zoekbare kernvelden worden genormaliseerd; aanvullende data kan JSONB gebruiken.

## 11. Authenticatie
MVP-voorkeur:
- webappauth via Entra OIDC wanneer configuratie haalbaar is;
- veilige lokale bootstrapadmin als fallback;
- providerlogin apart, delegated en tijdelijk;
- app-only identities pas voor specifieke geplande taken na MVP.

Geen hergebruik van browserlogin als onbeperkte workeridentity.

## 12. Autorisatie
Combinatie van:
- platformrol;
- tenantscope;
- domeinscope;
- Microsoft capability;
- action risk;
- protected-objectbeleid;
- huidige modus;
- eventuele toekomstige approval.

## 13. Configuratie en secrets
- `.env.example` bevat alleen namen en uitleg.
- Docker secrets of gemounte secretbestanden hebben voorkeur.
- Encryptiesleutel buiten database.
- Gevoelige databasevelden application-level encrypted.
- Configuratie via database en versioneerbare defaults.
- Geen secrets in exports, logs of audit-before/after.

## 14. Observability
- structured JSON logging;
- correlation IDs door browser, API en worker;
- health endpoints per component;
- provider health apart;
- job metrics;
- syncduur en freshness;
- retry/throttlingmetrics;
- audit los van operationele logs;
- diagnostisch support bundle met redaction.

## 15. Resilience
- provider circuit breakers;
- exponential backoff en Retry-After;
- bounded parallelism;
- checkpoints;
- idempotency;
- optimistic concurrency;
- cancellation;
- gedeeltelijke successen;
- dead-letterstatus voor handmatige opvolging;
- de rest van het platform blijft bruikbaar bij één defecte provider.

## 16. Repository
```text
/
├── apps/
│   ├── web/
│   ├── api/
│   └── worker-powershell/
├── packages/
│   ├── contracts/
│   ├── ui/
│   └── config/
├── tests/
│   ├── integration/
│   ├── browser/
│   └── fixtures/
├── deploy/
│   ├── docker/
│   └── unraid/
├── docs/
├── scripts/
├── .github/ or .gitea/
├── docker-compose.yml
├── .env.example
└── README.md
```
