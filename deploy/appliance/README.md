# MCOP single-container appliance

Dit is de primaire owner-facing distributie van MCOP: één immutable image, één
container, één hostpoort en één beheereenheid. PostgreSQL, de API, de typed
PowerShellworker en de webapp blijven intern van elkaar geïsoleerde processen.

Gebruik bij een nieuwe installatie het bestand `deploy/appliance/env.example`.

## Persistente paden

- `${MCOP_APPDATA_PATH}/postgres` → PostgreSQL 18 PGDATA-parent;
- `${MCOP_APPDATA_PATH}/exports` → gecontroleerde exports;
- `${MCOP_APPDATA_PATH}/keys` → ASP.NET Data Protection-keyring;
- `${MCOP_SECRETS_PATH}` → acht read-only startupsecretbronnen plus de
  afzonderlijke owner-controlbron.

De paden zijn compatibel met de eerdere Unraid-compose. Stop de oude stack
volledig voordat dezelfde PostgreSQL-map aan de appliance wordt gekoppeld. Eén
persistente map mag nooit door beide topologieën tegelijk worden geopend.

## Image bouwen

De appliance wordt samengesteld uit drie reeds geteste, immutable componentimages:

```bash
docker build -f apps/appliance/Dockerfile \
  --build-arg MCOP_API_IMAGE=mcop-api:<tag> \
  --build-arg MCOP_WEB_IMAGE=mcop-web:<tag> \
  --build-arg MCOP_WORKER_IMAGE=mcop-worker:<tag> \
  --build-arg MCOP_PRODUCT_VERSION=<version> \
  --build-arg MCOP_BUILD_COMMIT=<full-commit> \
  --build-arg MCOP_BUILD_TIME=<utc> \
  -t mcop-appliance:<tag> .
```

De Next.js-component moet met `MCOP_API_PROXY_TARGET=http://127.0.0.1:8080` zijn gebouwd.

## Configureren en starten

Kopieer `deploy/appliance/env.example` naar een bestand buiten de repository, vul uitsluitend
niet-geheime instellingen in en maak de genoemde secretfiles afzonderlijk aan.
De secretsdirectory is `0700` en ieder bronbestand `0400`; bij lokale Compose
blijft de hosteigenaar behouden. Startup weigert ruimere bestandspermissies,
staget als root en distribueert daarna alleen procesgebonden `0400`-kopieën.
Gebruik altijd een immutable imagetag of digest:

```dotenv
MCOP_APPLIANCE_IMAGE=mcop-appliance:<immutable-tag>
MCOP_APPDATA_PATH=/srv/mcop
MCOP_SECRETS_PATH=/srv/mcop/secrets
MCOP_WORKER_IMAGE_DIGEST=sha256:<exacte-64-hex-appliance-image-id>
```

Leid `MCOP_WORKER_IMAGE_DIGEST` af met
`docker image inspect <immutable-tag> --format '{{.Id}}'`. Het is exact de
`sha256:<64 lowercase hex>` image-ID van de appliance die wordt gestart, niet
een tag, componentimagedigest of placeholder. Startup weigert iedere andere
vorm en readiness vergelijkt de workerregistratie met exact dezelfde waarde.

De acht startupsecretbronnen zijn PostgreSQL-wachtwoord, worker-HMAC,
data-encryptiesleutel, bootstrap-token en de vier platform-/providerclientsecrets.
Een lege `platform-oidc-client-secret` samen met lege OIDC tenant- en client-ID
betekent bewust **niet geconfigureerd**. Zodra één echte OIDC-waarde aanwezig is,
moeten tenant-ID, client-ID en een niet-lege leesbare secretfile samen geldig
zijn; een gedeeltelijke configuratie stopt de API fail-fast.

`live-write-control.json` is geen negende startupsecret. De volledige
ownerdirectory wordt read-only gekoppeld op `/run/mcop-owner-ingress/source`.
Een root-watcher leest daar exact `live-write-control.json` en publiceert bij
een bestandstechnisch veilige bron atomisch
`/run/mcop/api-control/live_write_control` als
`root:1654` met modus `0440`. Vervang de hostbron via een atomische rename;
rename of verwijder het definitieve bestand om toestemming in te trekken. Een
ontbrekende, lege, onveilige, te grote of onleesbare bron verwijdert de
runtimekopie. De API valideert daarnaast het volledige controlschema; ook een
inhoudelijk ongeldige kopie laat live writes fail-closed.

Daarna:

```bash
docker compose -p mcop-live-pilot \
  --env-file /srv/mcop/config/.env \
  -f deploy/appliance/compose.yaml up -d --wait
```

De Compose-projectnaam is alleen voor lokale verificatie of een generieke
Dockerhost. De eigenaargerichte Unraid-installatie heet als zelfstandige
DockerMan-container exact `MCOP`.

De gastdemo staat in de appliance standaard aan met
`MCOP_ENABLE_DEMO=true` en `MCOP_DEMO_SCALE=4`. Zij seedt uitsluitend de
fictieve enterprise-demo tijdens gecontroleerde startup en blijft centraal
strikt read-only. Demo-provisioning, demo-login en demoactiviteit voltooien of
vervangen de echte owner-first-run nooit; een lege ownerinstallatie blijft dus
expliciet te configureren.

In de appliance is de directe BFF→API-peer altijd loopback en blijft
`MCOP_TRUSTED_PROXY_IPS=127.0.0.1`. Nginx Proxy Manager bereikt alleen de
webpoort en is geen API-peer. De gepubliceerde hostpoort is uitsluitend een
reverse-proxy-upstream: bind hem aan loopback bij een host-native proxy,
firewall hem tot exact de proxybron of routeer web en proxy over een besloten
custom proxynet. Stel de poort nooit rechtstreeks aan LAN-clients of internet
bloot.

`healthy` betekent dat PostgreSQL, API, workerproces en web tegelijk actief zijn.
Providerhealth blijft een afzonderlijke functionele status: een tijdelijke
Microsoft-storing mag de lokale platformreadiness niet maskeren. De container
heeft standaard een read-only rootfilesystem, begrensde tijdelijke mounts en
procesgebonden geheugenlimieten binnen de appliance-cap.

`/health/live` bewijst uitsluitend dat het API-proces verzoeken kan verwerken.
`/health/ready` controleert daarnaast databaseconnectiviteit, migratiestatus,
keyring en een transactionele audit-writeprobe, plus verse in-memory heartbeats
van alle API-hosted loops en de geregistreerde typed worker/catalogus. De worker
vervangt pas na een geslaagde gesigneerde API-heartbeat atomisch zijn lokale
heartbeatbestand. De appliance-healthcheck vereist zowel volledige API-readiness
als een bestand jonger dan `MCOP_WORKER_HEARTBEAT_MAX_AGE_SECONDS`.

Als een vereist proces stopt, schrijft de supervisor de servicenaam, het
proces-ID en de exitstatus naar de containerlog. De overige applicatieprocessen
krijgen samen vijf seconden om af te sluiten. PostgreSQL krijgt vervolgens
dertig seconden voor een fast shutdown en bij een time-out maximaal acht
seconden voor een immediate shutdown. In dat laatste geval voert PostgreSQL
bij de volgende start crash recovery uit. De bestaande restartpolicy kan de
appliance daarna opnieuw starten. Raadpleeg bij herhaalde uitval eerst de
melding `Vereist MCOP-proces gestopt` en de voorafgaande servicelog.

## Verifiëren

De verplichte appliancegate bouwt het uiteindelijke artifact en bewijst onder
meer de enige service/hostpoort, interne runtime-identiteiten, migraties,
workerregistratie, web/BFF, restartpersistentie, backup/restore, demo-read-only
en kwetsbaarheidsscan:

```bash
MCOP_APPLIANCE_API_IMAGE=mcop-api:<tag> \
MCOP_APPLIANCE_WORKER_IMAGE=mcop-worker:<tag> \
bash scripts/verify-appliance.sh
```

De gate bouwt de webcomponent en de appliance uit de actuele bronboom; API en
worker worden via de twee expliciete imagevariabelen aangeleverd. De gate valideert de appliance als geheel.


## Backup en upgrade

Maak vóór iedere imagewissel een coherente appliancebackup en verifieer de
checksums en het releasemanifest vóór promotie. Volg de canonieke procedure in
`docs/08_operations/BACKUP_RESTORE_UPGRADE.md`. Een image-update verandert nooit
stilzwijgend de persistente database-, export- of keyringpaden.

