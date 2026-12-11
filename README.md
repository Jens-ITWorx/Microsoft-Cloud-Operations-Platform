# Microsoft Cloud Operations Platform

**Zelfgehoste beheerwerkplek voor Microsoft 365 en Azure.** Onderzoek identiteiten, apparaten, cloudresources en beveiligingssignalen vanuit één overzicht. Bekijk de impact van een wijziging, keur die bewust goed en volg de uitvoering tot in het auditlog.

[Live gastdemo](https://mcop.itworx.tech) · [Bekijk de demo](#bekijk-het-platform-zonder-account) · [Zelf hosten](#zelf-hosten) · [Bijdragen](CONTRIBUTING.md)

![MCOP-aanmeldscherm met Entra-aanmelding en veilige demo-optie](docs/assets/screenshots/mcop-sign-in.png)

## Waarom MCOP?

Microsoft-cloudbeheer is vaak verspreid over verschillende portals, scripts en losse rapporten. MCOP maakt daarvan één operationeel proces:

- **Zie wat aandacht nodig heeft** via tenantgescopeerde providerstatus, taken, bevindingen en auditintegriteit.
- **Onderzoek met context** dankzij bron, freshness, capability en source-of-authority bij ieder relevant object.
- **Voer gecontroleerd uit** met live refresh, impactanalyse, preview, bevestiging, validatie en audit.
- **Werk over domeinen heen** zonder voor iedere stap naar een ander beheerportaal te springen.
- **Behoud controle** doordat providers afzonderlijk kunnen falen en gecachete reads beschikbaar blijven.

## Bekijk het platform zonder account

Ga naar [mcop.itworx.tech](https://mcop.itworx.tech) en kies **Verken de demo-omgeving**. De demo simuleert een grotere organisatie met gebruikers, groepen, licenties, apparaten, Azure-resources, securitydata en workflows.

De demo gebruikt uitsluitend fictieve gegevens en benadert geen echte Microsoft-tenant. De status **Demo** blijft zichtbaar en alle acties zijn strikt alleen-lezen.

## Eén operationeel overzicht

Het Command Center ordent het dagelijkse werk: eerst onderzoeken, daarna beslissen en continu de uitvoerings- en auditketen bewaken.

### People & Access

Zoek en filter grote identity-inventarissen met zichtbare status, bron van waarheid en freshness. Vanuit dezelfde context ga je door naar groepen, licenties en objectdetails.

![People & Access met fictieve gebruikers en duidelijke demo-markering](docs/assets/screenshots/mcop-people-and-access.png)

### Security & Governance

Beoordeel directoryrollen, PIM, authenticatiemethoden, guests, Conditional Access, access reviews, applicaties, consent en credentiallifecycle. MCOP houdt risico, providerhealth en databeschikbaarheid bewust van elkaar gescheiden.

![Security & Governance met capabilitydiagnose en fictieve governanceobjecten](docs/assets/screenshots/mcop-security-governance.png)

### Automation & Operations

Versioned workflows maken impact en beschikbaarheid vooraf zichtbaar. Een echte uitvoering gebruikt een bevroren targetset en doorloopt bevestiging, persistente verwerking, validatie en rapportage.

![Workflowcatalogus met onboarding, offboarding en operationele contracten](docs/assets/screenshots/mcop-workflows.png)

## Wat je vanuit MCOP beheert

| Domein | Dagelijks gebruik |
| --- | --- |
| People & Access | Gebruikers, groepen, licenties en identitycontext onderzoeken |
| Collaboration & Messaging | Teams-, SharePoint-, OneDrive- en Exchange-inventaris overzien |
| Devices | Intune-apparaten, compliance en operationele context opvolgen |
| Azure | Subscriptions, resources, costcontext en governance samenbrengen |
| Security & Governance | Privileged access, policies, applicatierisico en findings beoordelen |
| Automation & Operations | Onboarding, offboarding, bulkacties, jobs en approvals opvolgen |
| Reports | Validatie, change records en append-only audit raadplegen |
| Platformbeheer | Tenants, providers, capabilities en beschermde objecten beheren |

## Veilig handelen is het productcontract

MCOP start read-only. Een live wijziging is pas mogelijk wanneer de actor en tenant kloppen, de provider actueel is, de capability beschikbaar is en alle guardrails slagen.

`live refresh → capabilitycheck → impact & preview → bevestiging → typed execution → validatie → audit`

Platformaanmelding en Microsoft-providertoegang zijn afzonderlijke securitygrenzen. Er is geen stille fallback naar een krachtigere identity en de browser ontvangt geen provider-tokens of secretwaarden. Kritieke acties zoals hard delete, device wipe en roltoekenning vallen buiten de MVP.

## Zelf hosten

### Lokale proef met Docker

Installeer Docker met Compose v2 en Python 3. Gebruik een nieuwe checkout zonder bestaande tenantconfiguratie. Maak de drie lokale testsecrets aan en start de mockstack.

```sh
python3 -c 'from pathlib import Path; import secrets; d=Path("secrets"); d.mkdir(exist_ok=True); [(d/n).write_text(secrets.token_hex(32)) for n in ("postgres-password", "worker-hmac", "data-protection-key") if not (d/n).exists()]'
docker compose up --build --wait --wait-timeout 240
```

Open <http://localhost:3000/login> en kies **Verken de demo-omgeving**. De proefstack gebruikt PostgreSQL, de API, de webapp en een PowerShellworker met fictieve gegevens. Een echte Microsoft-tenant of Microsoft-aanmelding is daarvoor overbodig.

### Appliance

De [appliancehandleiding](deploy/appliance/README.md) beschrijft de installatie van één container met PostgreSQL, API, worker en webapp. Gebruik aparte secretbestanden en persistente opslag voor de database, exports en sleutelring. De [reverse-proxyvoorbeelden](deploy/reverse-proxy/) tonen de benodigde instellingen voor HTTPS.

## Ontwikkeling en documentatie

- [Bijdragen en lokaal testen](CONTRIBUTING.md)
- [Architectuur](ARCHITECTURE.md) en [MVP-scope](MVP_SCOPE.md)
- [OpenAPI](openapi/mcop-mvp.openapi.yaml) en [beveiligingsbeleid](SECURITY.md)

## Licentie

De broncode is beschikbaar onder de [MIT-licentie](LICENSE). Productnamen en logo's dienen ter identificatie. Microsoft-productnamen verwijzen naar de ondersteunde diensten.

---

MCOP is ontwikkeld door **[ITWorx.tech](https://www.itworx.tech)**.
