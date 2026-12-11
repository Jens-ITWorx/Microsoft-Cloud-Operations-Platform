#!/usr/bin/env bash
set -euo pipefail
umask 077

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repository_root"

project="mcop-backup-contract-${$}"
compose_file="tests/container-fixtures/backup-restore/compose.appliance.yaml"
temporary_root="$(mktemp -d "/tmp/${project}.XXXXXX")"
backup="$temporary_root/backup"
secret_root="$temporary_root/secrets"
mkdir -p "$secret_root"
printf '%s' 'contract-data-encryption-key-v1' > "$secret_root/data_encryption_key"
export MCOP_BACKUP_CONTRACT_SECRETS="$secret_root"
compose=(docker compose --project-name "$project" --file "$compose_file")

cleanup() {
  "${compose[@]}" down --volumes --remove-orphans >/dev/null 2>&1 || true
  case "$temporary_root" in
    /tmp/mcop-backup-contract-*) rm -rf -- "$temporary_root" ;;
    *) echo "Weiger onverwacht contracttest-cleanuppad: $temporary_root" >&2 ;;
  esac
}
trap cleanup EXIT

"${compose[@]}" up --detach --wait --wait-timeout 120
container_id="$("${compose[@]}" ps --quiet mcop)"
docker exec "$container_id" psql --username=mcop --dbname=mcop --set ON_ERROR_STOP=1 \
  --command 'CREATE TABLE "__EFMigrationsHistory" ("MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL);' \
  --command "INSERT INTO \"__EFMigrationsHistory\" VALUES ('20990101000000_BackupContract', '10.0.0');" \
  --command 'CREATE SCHEMA platform;' \
  --command 'CREATE TABLE platform.tenants ("Id" uuid PRIMARY KEY, "Mode" text NOT NULL, "ConcurrencyVersion" bigint NOT NULL);' \
  --command "INSERT INTO platform.tenants VALUES ('11111111-1111-4111-8111-111111111111', 'change', 7);" \
  --command "INSERT INTO platform.tenants VALUES ('22222222-2222-4222-8222-222222222222', 'read-only', 11);" \
  --command 'CREATE TABLE platform.sessions ("Id" uuid PRIMARY KEY, "RevokedAt" timestamptz NULL);' \
  --command "INSERT INTO platform.sessions VALUES ('33333333-3333-4333-8333-333333333333', NULL);" \
  --command "INSERT INTO platform.sessions VALUES ('44444444-4444-4444-8444-444444444444', '2020-01-01T00:00:00Z');" \
  --command 'CREATE TABLE public.restore_probe (id integer PRIMARY KEY, value text NOT NULL);' \
  --command "INSERT INTO public.restore_probe VALUES (1, 'before-backup');"
docker exec "$container_id" bash -c \
  "printf '%s' 'export-before-backup' > /opt/mcop/api/data/exports/probe.txt; printf '%s' 'key-before-backup' > /opt/mcop/api/data/keys/probe.xml"

bash scripts/backup-platform.sh \
  --output "$backup" \
  --project "$project" \
  --compose-file "$compose_file"

(
  cd "$backup"
  sha256sum --check --strict SHA256SUMS >/dev/null
)
python3 - "$backup/release-manifest.json" <<'PY'
import json
import sys

with open(sys.argv[1], encoding="utf-8") as source:
    manifest = json.load(source)
assert manifest["format"] == "mcop-platform-backup-v2"
assert manifest["topology"]["kind"] == "appliance"
assert manifest["topology"]["services"] == ["mcop"]
assert manifest["database"]["latestEfMigration"] == "20990101000000_BackupContract"
assert manifest["database"]["appliedEfMigrations"] == ["20990101000000_BackupContract"]
assert manifest["consistency"]["applicationWritersStopped"] is True
assert manifest["runtimeImages"][0]["imageId"].startswith("sha256:")
fingerprint = manifest["recoveryFingerprints"]["dataEncryptionKey"]
assert fingerprint["algorithm"] == "sha256"
assert len(fingerprint["value"]) == 64
PY

container_id="$("${compose[@]}" ps --quiet mcop)"
docker exec "$container_id" psql --username=mcop --dbname=mcop --set ON_ERROR_STOP=1 \
  --command "UPDATE public.restore_probe SET value = 'after-backup' WHERE id = 1;" \
  --command "UPDATE platform.tenants SET \"Mode\" = 'change', \"ConcurrencyVersion\" = 99;"
docker exec "$container_id" bash -c \
  'rm -f /opt/mcop/api/data/exports/probe.txt /opt/mcop/api/data/keys/probe.xml'

printf '%s' 'contract-data-encryption-key-MISMATCH' > "$secret_root/data_encryption_key"
set +e
mismatch_output="$(bash scripts/restore-platform.sh \
  --input "$backup" \
  --confirm RESTORE \
  --project "$project" \
  --compose-file "$compose_file" 2>&1)"
mismatch_exit=$?
set -e
test "$mismatch_exit" -ne 0
! grep -Fq 'contract-data-encryption-key-MISMATCH' <<<"$mismatch_output"
container_id="$("${compose[@]}" ps --quiet mcop)"
test "$(docker inspect "$container_id" --format '{{.State.Running}}')" = "true"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command 'SELECT value FROM public.restore_probe WHERE id = 1;')" = "after-backup"
printf '%s' 'contract-data-encryption-key-v1' > "$secret_root/data_encryption_key"

bash scripts/restore-platform.sh \
  --input "$backup" \
  --confirm RESTORE \
  --project "$project" \
  --compose-file "$compose_file"

container_id="$("${compose[@]}" ps --quiet mcop)"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command 'SELECT value FROM public.restore_probe WHERE id = 1;')" = "before-backup"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command "SELECT \"Mode\" FROM platform.tenants WHERE \"Id\" = '11111111-1111-4111-8111-111111111111';")" = "read-only"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command 'SELECT COUNT(*) FROM platform.tenants WHERE "Mode" <> '\''read-only'\'';')" = "0"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command "SELECT \"ConcurrencyVersion\" FROM platform.tenants WHERE \"Id\" = '11111111-1111-4111-8111-111111111111';")" = "8"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command "SELECT \"ConcurrencyVersion\" FROM platform.tenants WHERE \"Id\" = '22222222-2222-4222-8222-222222222222';")" = "12"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command 'SELECT COUNT(*) FROM platform.sessions WHERE "RevokedAt" IS NULL;')" = "0"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command "SELECT \"RevokedAt\" = '2020-01-01T00:00:00Z'::timestamptz FROM platform.sessions WHERE \"Id\" = '44444444-4444-4444-8444-444444444444';")" = "t"
test "$(docker exec "$container_id" bash -c 'cat /opt/mcop/api/data/exports/probe.txt')" = "export-before-backup"
test "$(docker exec "$container_id" bash -c 'cat /opt/mcop/api/data/keys/probe.xml')" = "key-before-backup"
test "$(docker inspect "$container_id" --format '{{.State.Health.Status}}')" = "healthy"

echo "Backup/restore-contractgate voltooid: één service, quiesced v2-backup, lege database, keybinding, checksums, read-only herstel en sessierevocation."
