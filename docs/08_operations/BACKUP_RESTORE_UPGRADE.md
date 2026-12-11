# Backup, Restore and Upgrade

De primaire owner-facing deployment is de zelfstandige DockerMan-container `MCOP`. Gebruik daarom op Unraid eerst de expliciete `--container MCOP`-route. Compose blijft ondersteund voor een overdraagbare single-service appliance en voor de engineering-/scale-outtopologie.

Een platformbackup is één samenhangende recoveryset:

- `database.dump`: PostgreSQL custom-format dump terwijl alle applicatiewriters gestopt zijn;
- `exports.tar`: gecontroleerde exportartifacts;
- `data-protection-keys.tar`: ASP.NET keyring voor platformcookies;
- `release-manifest.json`: UTC-tijd, exacte runtime-image-ID's, feitelijke bronhardeningflags, volledige EF-migratieketen, topologie en recovery dependencies;
- `SHA256SUMS`: integriteitscontrole over alle vier artifacts.

De externe AES data-encryption key wordt nooit in de backup of logs opgenomen. Het v2-manifest bevat uitsluitend de niet-reversibele SHA-256-fingerprint. Restore vergelijkt die fingerprint met de gemounte targetkey vóór de destructieve grens en weigert een ontbrekende of afwijkende key. De worker-HMAC, provider-/OIDC-secrets, PostgreSQL-secret en deploymentconfig blijven afzonderlijke recovery dependencies en horen in een versleutelde secretsbackup.

Legacy v1-sets worden door de productierestore geweigerd omdat zij geen verifieerbare image-, schema- en AES-keybinding bevatten. Maak vóór upgrade altijd een nieuwe v2-set via het actuele backupscript.

## Primaire route: zelfstandige DockerMan-container

Vereisten:

- de container heet exact `MCOP` (hoofdlettergevoelig) en is actief/healthy;
- `MCOP` heet exact zo, is niet Compose-beheerd en is niet privileged;
- `/var/lib/postgresql`, `/opt/mcop/api/data/exports` en `/opt/mcop/api/data/keys` zijn afzonderlijk read-write gemount;
- `MCOP_DATA_PROTECTION_KEY_FILE` verwijst naar een extern, read-only gemount bestand;
- het backupdoel is leeg en staat bij voorkeur op een ander/offline medium.

Backup:

```bash
bash scripts/backup-platform.sh \
  --output /mnt/user/backups/mcop/2026-08-14T2300Z \
  --container MCOP
```

Het script inspecteert de bestaande container en exacte image, stopt `MCOP`, start tijdelijk een netwerkloze, read-only PostgreSQL-maintenancecontainer met dezelfde persistente mounts/secrets, maakt en controleert alle artifacts en hervat daarna de oorspronkelijke container. Bij een backupfout probeert het script eveneens de oorspronkelijke container veilig te hervatten en meldt het expliciet wanneer operatorinterventie nodig is. `release-manifest.json` legt per broncontainer `readOnlyRootfs`, `privileged`, `noNewPrivileges` en `capDropAll` vast.

### Migratie vanaf een legacy writable rootfs

Een bestaande non-privileged DockerMan-container kan vóór de hardening nog `ReadonlyRootfs=false` hebben of `no-new-privileges`/`cap-drop ALL` missen. Juist die bron moet vóór upgrade beschermd kunnen worden. De backuproute waarschuwt voor deze bronafwijkingen en registreert de feitelijke flags in het manifest. Zij versoepelt nooit de exacte naam, standalone-eigendom, non-privileged status, persistente mounts of externe AES-keybinding; de tijdelijke maintenancecontainer zelf is altijd netwerkloos, read-only, `no-new-privileges` en `cap-drop ALL`.

Veilige migratievolgorde:

1. maak met `--container MCOP` een v2-backup van de nog writable bron;
2. controleer checksums, manifest en recoverysecrets;
3. vervang/hermaak de DockerMan-container met dezelfde persistente mounts en secrets, maar met `--read-only`, `no-new-privileges` en `cap-drop ALL`;
4. voer restore uitsluitend tegen die geharde target uit.

`restore-platform.sh` heeft hiervoor geen override: een writable, privileged of anderszins onvoldoende geharde target wordt vóór de destructieve grens geweigerd.

Restore:

```bash
bash scripts/restore-platform.sh \
  --input /mnt/user/backups/mcop/2026-08-14T2300Z \
  --confirm RESTORE \
  --container MCOP
```

Restore valideert checksums, archiefpaden, manifest, topologie, exact image-ID, PostgreSQL-dump en AES-keyfingerprint voordat `MCOP` wordt gestopt. Daarna start opnieuw alleen een netwerkloze maintenancecontainer, vervangt de database vanuit een gegarandeerd lege `template0`-database en herstelt exports/keyring. Een fout ná deze destructieve grens laat applicatiewriters bewust gestopt.

Een geslaagde restore:

1. zet **alle** tenants op de canonieke modus `read-only`;
2. verhoogt de `ConcurrencyVersion` van **elke** tenant, ook wanneer die al read-only was;
3. trekt alle nog actieve records in `platform.sessions` in met `RevokedAt = CURRENT_TIMESTAMP`;
4. start `MCOP`, wacht op health en vergelijkt opnieuw de volledige EF-migratieketen.

Alle gebruikers moeten dus opnieuw aanmelden. Zet change mode pas opnieuw aan na controle van audit, providers, protected objects, inventoryfreshness en alle onduidelijke/in-flight jobs en workflows.

Gebruik `--allow-image-mismatch` alleen na expliciete release-/schema-review. Deze optie versoepelt uitsluitend de image/topologievergelijking; zij omzeilt nooit checksums, schema-identiteit of AES-keybinding.

## Compose-appliance of scale-out

Voor de single-service appliance bestaat `docker compose config --services` exact uit `mcop`:

```bash
bash scripts/backup-platform.sh \
  --output /secure-backups/mcop/2026-08-14T2300Z \
  --project mcop \
  --env-file deploy/appliance/standalone.env \
  --compose-file deploy/appliance/compose.yaml

bash scripts/restore-platform.sh \
  --input /secure-backups/mcop/2026-08-14T2300Z \
  --confirm RESTORE \
  --project mcop \
  --env-file deploy/appliance/standalone.env \
  --compose-file deploy/appliance/compose.yaml
```

De generieke scale-outvariant wordt automatisch herkend wanneer minimaal `postgres` en `api` aanwezig zijn. Het script stopt dan eerst alle gevonden writers (`web`, `worker-powershell`, `api`) en laat uitsluitend PostgreSQL actief tijdens databasebackup/-restore. Herhaal `--compose-file` wanneer de deployment uit meerdere Composebestanden bestaat.

## Recoveryset bewaren en controleren

- Bewaar de voltooide directory atomisch, off-host en versleuteld.
- Houd de secretsbackup strikt gescheiden van de platformbackup.
- Controleer na transport `sha256sum --check --strict SHA256SUMS`.
- Gebruik minimaal 30 herstelpunten als veilige hobby-/kleine-productie-default, aangepast aan beschikbare opslag en RPO.
- Oefen restore periodiek op een geïsoleerde host met dezelfde immutable image en dezelfde externe AES-key.
- Schrijf secretwaarden nooit naar tickets, logs, manifests of screenshots.

## Upgrade

1. Lees release notes en controleer schema-/providercompatibiliteit.
2. Maak via de passende route een volledige v2-platformbackup en een afzonderlijke versleutelde secretsbackup.
3. Verifieer checksums, AES-keyfingerprint/provenance en vrije ruimte.
4. Pull de nieuwe appliance-image op immutable digest.
5. Voer de release-specifieke appliance-upgrade uit; de appliance-entrypoint voert migrations één keer vóór API-start uit.
6. Wacht op containerhealth en voer login-, provider-, audit-, worker-, inventory- en restartsmokes uit.
7. Houd tenants read-only zolang providerstate of onduidelijke jobs nog niet live zijn gereconcilieerd.

Voor de scale-out engineeringtopologie kan migration-only expliciet worden uitgevoerd:

```bash
docker compose --env-file deploy/docker/.env -f deploy/docker/compose.yaml \
  run --rm --no-deps \
  -e MCOP_MIGRATION_ONLY=true \
  -e MCOP_DATABASE_TARGET_MIGRATION= \
  api
```

## Rollback

- Roll applicatieimages alleen terug wanneer de release notes verklaren dat het huidige schema backward-compatible is.
- Gebruik geen handmatige down-migration op productie.
- Bij incompatibiliteit: stop writers, herstel de vóór upgrade gemaakte recoveryset plus exact bijbehorende externe secrets, start de vorige immutable image en voer alle post-restorecontroles uit.
- Replay een onduidelijke providerwrite nooit blind; herlees live state, gebruik idempotency/validation en markeer zo nodig `needsManualIntervention`.

## Bewezen contractgates

- `scripts/verify-backup-restore.sh` test de single-service Compose-appliance, inclusief checksum/provenance, afwijkende AES-key vóór destructie, lege database, read-only tenantrotatie en expliciete sessierevocation.
- `scripts/verify-standalone-backup-restore.sh` test dezelfde garanties via een echte zelfstandige container met exact de naam `MCOP` en weigert te starten wanneer die containernaam al bestaat.
- `scripts/verify-appliance.sh` is de bredere appliancegate en gebruikt dezelfde topology-aware backup/restorecontracten.

Deze lokale gates vervangen geen eigenaarsspecifieke off-site restoreoefening.
