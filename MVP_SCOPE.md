# MVP Scope

> **Scope authority:** alleen dit document en expliciete MVP-catalog entries zijn releaseblokkerend. Alle P2+ domeindocumenten zijn toekomstcontracten, geen opdracht om ze nu te bouwen.

## Doel
Een eerste bruikbare productiegeschikte versie die de volledige beheercyclus bewijst: verbinden, inventariseren, zoeken, begrijpen, voorbereiden, uitvoeren, valideren en auditen.

## Epics

### 1. Platformfundament
- monorepo en ontwikkelomgeving;
- Docker Compose;
- PostgreSQL en migraties;
- API, web en PowerShellworker;
- healthchecks;
- structured logging;
- correlation IDs;
- config en secrets;
- bootstrapadministrator;
- rollen: Platform Admin, Cloud Admin, Helpdesk, Auditor.

### 2. First-run
Wizard:
1. platformadmin instellen;
2. tenantprofiel;
3. Graphverbinding;
4. Exchangeverbinding;
5. Azureverbinding;
6. capability- en permissioncheck;
7. protected objects;
8. syncplanning;
9. veilige standaardmodus;
10. eerste inventaris en health scan.

### 3. Command Center
- providerstatus;
- tenantcontext;
- sync freshness;
- kritieke findings;
- recente mislukte jobs;
- geplande of lopende workflows;
- snelle taken;
- geen decoratieve grafieken.

### 4. Universeel zoeken
Zoekt in:
- gebruikers;
- groepen;
- mailboxen;
- Azure-resources;
- acties.

Ondersteunt naam, UPN, e-mail, alias, object-ID, resource-ID en gedeeltelijke zoektermen.

### 5. Gebruikers
Overzicht:
- accountstatus;
- type;
- bron cloud/hybrid;
- usage location;
- manager;
- licenties;
- groepen;
- mailbox;
- laatste sign-in indien beschikbaar;
- freshness.

Acties:
- blokkeren/activeren;
- sessies intrekken;
- gebruikslocatie wijzigen;
- basisprofiel aanpassen;
- licentie beheren;
- groepslidmaatschap beheren.

### 6. Groepen
- zoeken en lijst;
- type, owners en leden;
- gebruik voor licensing;
- relaties;
- leden toevoegen/verwijderen;
- protected groups.

### 7. Licenties
- SKU-overzicht;
- toegewezen en beschikbaar;
- per gebruiker;
- toekennen/verwijderen;
- gebruikslocatievalidatie;
- serviceplaninformatie read-only;
- bulk-CSV-flow;
- finding voor provisioning errors.

### 8. Exchange
Mailboxpagina:
- type;
- primary SMTP en aliassen;
- quota en gebruik;
- forwardingmetadata;
- Full Access, Send As en Send on Behalf;
- automatic replies read-only of veilig beheerbaar.

Acties:
- delegatie toevoegen/verwijderen;
- alias toevoegen/verwijderen;
- forwarding uitschakelen;
- omzetting naar shared mailbox uitsluitend in offboarding en met strenge checks.

### 9. Azure
- subscriptions en context;
- resource groups;
- algemene resources;
- VM-status;
- tags en basisrelaties.

Acties:
- VM start;
- stop/deallocate;
- restart;
- on-demand refresh;
- kritieke bevestiging bij productieobjecten.

### 10. Onboarding
Input:
- persoonsgegevens;
- UPN;
- usage location;
- afdeling;
- functie;
- manager;
- licentieprofiel;
- groepen.

Stappen:
- preflight;
- account;
- profiel;
- licenties;
- groepen;
- mailboxwait;
- validatie;
- rapport.

### 11. Offboarding
Input:
- gebruiker;
- uitvoermodus nu/gepland-placeholder;
- mailboxkeuze;
- delegate;
- optionele interne of beleidsmatig toegestane forwarding;
- optioneel automatisch antwoord;
- groepenbeleid;
- licentiekeuze.

Stappen:
- evidence snapshot;
- protected check;
- account blokkeren;
- sessies;
- rollen read-onlycontrole;
- eigenaarschapcheck;
- mailboxconversie/delegatie/forwarding/automatisch antwoord volgens gekozen beleid;
- groepen;
- licenties;
- validatie;
- rapport.

Geen hard delete in MVP.

### 12. Bulklicenties
- CSV upload;
- mapping;
- validatie;
- previewtabel;
- individuele selectie;
- fouten groeperen;
- maximale batchgrootte;
- uitvoering;
- hervatten;
- export resultaat.

### 13. Health en findings
MVP-regels:
- accounts zonder usage location maar met licentie-intentie;
- gebruikers zonder manager;
- groepen zonder owner;
- privileged of protected accounts in bulkselectie;
- licentieprovisioning errors;
- mailbox externe forwarding;
- Azure resources zonder owner-tag;
- unattached disks/public IP wanneer betrouwbaar detecteerbaar;
- providerpermissions onvoldoende;
- stale inventory.

### 14. Audit
Voor iedere write:
- actor;
- tenant;
- action;
- object;
- before;
- proposed;
- result;
- risk;
- provider;
- timestamp;
- correlation ID;
- validation.

### 15. Mocktenant
Realistische fixtures en simulatieresponses voor alle MVP-domeinen, inclusief success, partial failure, throttling, stale preview en permission denied.

## MVP-gates
- Geen nieuw domein toevoegen voordat kernflows end-to-end werken.
- Geen visuele workflowbuilder.
- Geen AI.
- Geen multi-tenant UI.
- Geen destructive delete.
- Geen mobiele app.
