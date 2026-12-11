#!/usr/bin/env bash
set -euo pipefail
umask 077

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repository_root"

for tool in docker python3 sha256sum; do
  command -v "$tool" >/dev/null || { echo "Vereiste tool ontbreekt: $tool" >&2; exit 1; }
done

if docker inspect --type container MCOP >/dev/null 2>&1; then
  echo "Standalone contractgate weigert een bestaande container MCOP te gebruiken of te verwijderen." >&2
  exit 1
fi

test_id="mcop-standalone-contract-${$}"
temporary_root="$(mktemp -d "/tmp/${test_id}.XXXXXX")"
backup="$temporary_root/backup"
image="postgres:18.4-bookworm@sha256:1961f96e6029a02c3812d7cb329a3b03a3ac2bb067058dec17b0f5596aca9296"
postgres_volume="${test_id}-postgres"
export_volume="${test_id}-exports"
keyring_volume="${test_id}-keyring"
secret_volume="${test_id}-secrets"
created_container_id=""

cleanup() {
  local current_id
  current_id="$(docker inspect --type container --format '{{.Id}}' MCOP 2>/dev/null || true)"
  if [[ -n "$created_container_id" && "$current_id" == "$created_container_id" ]]; then
    docker rm --force MCOP >/dev/null 2>&1 || true
  elif [[ -n "$current_id" ]]; then
    echo "Contractgate laat een onverwachte container MCOP bewust ongemoeid." >&2
  fi
  for volume in "$postgres_volume" "$export_volume" "$keyring_volume" "$secret_volume"; do
    docker volume rm "$volume" >/dev/null 2>&1 || true
  done
  case "$temporary_root" in
    /tmp/mcop-standalone-contract-*) rm -rf -- "$temporary_root" ;;
    *) echo "Weiger onverwacht contracttest-cleanuppad: $temporary_root" >&2 ;;
  esac
}
trap cleanup EXIT

for volume in "$postgres_volume" "$export_volume" "$keyring_volume" "$secret_volume"; do
  docker volume create "$volume" >/dev/null
done
MSYS_NO_PATHCONV=1 docker run --rm --network none \
  --mount "source=$secret_volume,target=/run/secrets" \
  --entrypoint bash "$image" -c \
  "printf '%s' 'standalone-data-encryption-key-v1' > /run/secrets/data_encryption_key"

wait_mcop_healthy() {
  for _ in $(seq 1 60); do
    [[ "$(docker inspect --format '{{.State.Health.Status}}' MCOP)" == "healthy" ]] && return 0
    sleep 1
  done
  echo "Fixturecontainer MCOP werd niet tijdig healthy." >&2
  return 1
}

start_mcop() {
  local rootfs_mode="$1"
  local rootfs_arguments=()
  [[ "$rootfs_mode" != "hardened" ]] || rootfs_arguments+=(--read-only)
  MSYS_NO_PATHCONV=1 docker run --detach --name MCOP --network none --restart unless-stopped \
    "${rootfs_arguments[@]}" --security-opt no-new-privileges=true --cap-drop ALL \
    --cap-add CHOWN --cap-add DAC_OVERRIDE --cap-add FOWNER --cap-add SETGID --cap-add SETUID \
    --pids-limit 256 \
    --tmpfs /tmp:rw,noexec,nosuid,nodev,size=32m \
    --tmpfs /run:rw,noexec,nosuid,nodev,size=32m \
    --mount "source=$postgres_volume,target=/var/lib/postgresql" \
    --mount "source=$export_volume,target=/opt/mcop/api/data/exports" \
    --mount "source=$keyring_volume,target=/opt/mcop/api/data/keys" \
    --mount "source=$secret_volume,target=/run/secrets,readonly" \
    --env POSTGRES_DB=mcop \
    --env POSTGRES_USER=mcop \
    --env POSTGRES_HOST_AUTH_METHOD=trust \
    --env PGDATA=/var/lib/postgresql/18/docker \
    --env MCOP_DATA_PROTECTION_KEY_FILE=/run/secrets/data_encryption_key \
    --health-cmd 'pg_isready --host 127.0.0.1 --username mcop --dbname mcop' \
    --health-interval 2s --health-timeout 2s --health-retries 30 \
    "$image" postgres -c listen_addresses=127.0.0.1 >/dev/null
  created_container_id="$(docker inspect --type container --format '{{.Id}}' MCOP)"
  wait_mcop_healthy
}

# De productie-migratiebron mag nog een legacy writable rootfs hebben; backup
# legt dit vast en waarschuwt. Restore wordt pas tegen de geharde target getest.
start_mcop legacy-writable

docker exec MCOP psql --username=mcop --dbname=mcop --set ON_ERROR_STOP=1 \
  --command 'CREATE TABLE "__EFMigrationsHistory" ("MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL);' \
  --command "INSERT INTO \"__EFMigrationsHistory\" VALUES ('20990101000001_StandaloneBackupContract', '10.0.0');" \
  --command 'CREATE SCHEMA platform;' \
  --command 'CREATE TABLE platform.tenants ("Id" uuid PRIMARY KEY, "Mode" text NOT NULL, "ConcurrencyVersion" bigint NOT NULL);' \
  --command "INSERT INTO platform.tenants VALUES ('11111111-1111-4111-8111-111111111111', 'change', 7);" \
  --command "INSERT INTO platform.tenants VALUES ('22222222-2222-4222-8222-222222222222', 'read-only', 11);" \
  --command 'CREATE TABLE platform.sessions ("Id" uuid PRIMARY KEY, "RevokedAt" timestamptz NULL);' \
  --command "INSERT INTO platform.sessions VALUES ('33333333-3333-4333-8333-333333333333', NULL);" \
  --command "INSERT INTO platform.sessions VALUES ('44444444-4444-4444-8444-444444444444', '2020-01-01T00:00:00Z');" \
  --command 'CREATE TABLE public.restore_probe (id integer PRIMARY KEY, value text NOT NULL);' \
  --command "INSERT INTO public.restore_probe VALUES (1, 'before-backup');"
docker exec MCOP bash -c \
  "printf '%s' 'standalone-export-before-backup' > /opt/mcop/api/data/exports/probe.txt; printf '%s' 'standalone-keyring-before-backup' > /opt/mcop/api/data/keys/probe.xml"

backup_output="$(bash scripts/backup-platform.sh --output "$backup" --container MCOP 2>&1)"
grep -Fq 'writable rootfs' <<<"$backup_output"
printf '%s\n' "$backup_output"

python3 - "$backup/release-manifest.json" <<'PY'
import json
import sys

with open(sys.argv[1], encoding="utf-8") as source:
    manifest = json.load(source)
assert manifest["format"] == "mcop-platform-backup-v2"
assert manifest["topology"]["kind"] == "standalone-appliance"
assert manifest["topology"]["containerName"] == "MCOP"
assert manifest["topology"]["composeProject"] is None
assert manifest["topology"]["services"] == ["MCOP"]
assert manifest["database"]["latestEfMigration"] == "20990101000001_StandaloneBackupContract"
assert manifest["runtimeImages"][0]["hardening"] == {
    "readOnlyRootfs": False,
    "privileged": False,
    "noNewPrivileges": True,
    "capDropAll": True,
}
assert manifest["sourceHardening"]["MCOP"]["readOnlyRootfs"] is False
assert manifest["recoveryFingerprints"]["dataEncryptionKey"]["algorithm"] == "sha256"
assert len(manifest["recoveryFingerprints"]["dataEncryptionKey"]["value"]) == 64
PY
(
  cd "$backup"
  sha256sum --check --strict SHA256SUMS >/dev/null
)

docker exec MCOP psql --username=mcop --dbname=mcop --set ON_ERROR_STOP=1 \
  --command "UPDATE public.restore_probe SET value = 'after-backup' WHERE id = 1;" \
  --command "UPDATE platform.tenants SET \"Mode\" = 'change', \"ConcurrencyVersion\" = 99;"
docker exec MCOP bash -c \
  'rm -f /opt/mcop/api/data/exports/probe.txt /opt/mcop/api/data/keys/probe.xml'

set +e
unhardened_output="$(bash scripts/restore-platform.sh --input "$backup" --confirm RESTORE --container MCOP 2>&1)"
unhardened_exit=$?
set -e
test "$unhardened_exit" -ne 0
grep -Fq 'read-only/non-privileged appliancegrens' <<<"$unhardened_output"
test "$(docker inspect --format '{{.State.Running}}' MCOP)" = "true"
test "$(docker exec MCOP psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command 'SELECT value FROM public.restore_probe WHERE id = 1;')" = "after-backup"

docker stop --time 30 MCOP >/dev/null
docker rm MCOP >/dev/null
created_container_id=""
start_mcop hardened

MSYS_NO_PATHCONV=1 docker run --rm --network none \
  --mount "source=$secret_volume,target=/run/secrets" \
  --entrypoint bash "$image" -c \
  "printf '%s' 'standalone-data-encryption-key-MISMATCH' > /run/secrets/data_encryption_key"
set +e
mismatch_output="$(bash scripts/restore-platform.sh --input "$backup" --confirm RESTORE --container MCOP 2>&1)"
mismatch_exit=$?
set -e
test "$mismatch_exit" -ne 0
! grep -Fq 'standalone-data-encryption-key-MISMATCH' <<<"$mismatch_output"
test "$(docker inspect --format '{{.State.Running}}' MCOP)" = "true"
test "$(docker exec MCOP psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command 'SELECT value FROM public.restore_probe WHERE id = 1;')" = "after-backup"

MSYS_NO_PATHCONV=1 docker run --rm --network none \
  --mount "source=$secret_volume,target=/run/secrets" \
  --entrypoint bash "$image" -c \
  "printf '%s' 'standalone-data-encryption-key-v1' > /run/secrets/data_encryption_key"
docker stop --time 30 MCOP >/dev/null
test "$(docker inspect --format '{{.State.Running}}' MCOP)" = "false"
bash scripts/restore-platform.sh --input "$backup" --confirm RESTORE --container MCOP

test "$(docker exec MCOP psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command 'SELECT value FROM public.restore_probe WHERE id = 1;')" = "before-backup"
test "$(docker exec MCOP psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command "SELECT \"Mode\" FROM platform.tenants WHERE \"Id\" = '11111111-1111-4111-8111-111111111111';")" = "read-only"
test "$(docker exec MCOP psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command 'SELECT COUNT(*) FROM platform.tenants WHERE "Mode" <> '\''read-only'\'';')" = "0"
test "$(docker exec MCOP psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command "SELECT \"ConcurrencyVersion\" FROM platform.tenants WHERE \"Id\" = '11111111-1111-4111-8111-111111111111';")" = "8"
test "$(docker exec MCOP psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command "SELECT \"ConcurrencyVersion\" FROM platform.tenants WHERE \"Id\" = '22222222-2222-4222-8222-222222222222';")" = "12"
test "$(docker exec MCOP psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command 'SELECT COUNT(*) FROM platform.sessions WHERE "RevokedAt" IS NULL;')" = "0"
test "$(docker exec MCOP psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command "SELECT \"RevokedAt\" = '2020-01-01T00:00:00Z'::timestamptz FROM platform.sessions WHERE \"Id\" = '44444444-4444-4444-8444-444444444444';")" = "t"
test "$(docker exec MCOP bash -c 'cat /opt/mcop/api/data/exports/probe.txt')" = "standalone-export-before-backup"
test "$(docker exec MCOP bash -c 'cat /opt/mcop/api/data/keys/probe.xml')" = "standalone-keyring-before-backup"
test "$(docker inspect --format '{{.State.Health.Status}}' MCOP)" = "healthy"
test "$(docker inspect --format '{{.HostConfig.RestartPolicy.Name}}' MCOP)" = "unless-stopped"

restart_count="$(docker inspect --format '{{.RestartCount}}' MCOP)"
set +e
MSYS_NO_PATHCONV=1 docker exec --user postgres MCOP pg_ctl \
  --pgdata /var/lib/postgresql/18/docker --mode immediate --wait stop >/dev/null
pg_stop_exit=$?
set -e
# Bij immediate shutdown kan pg_ctl 1 teruggeven doordat zijn eigen verbinding
# tegelijk met PID 1 verdwijnt (Docker Desktop rapporteert soms ook de verloren
# exectransport). De daaropvolgende restartcount, health en data zijn het bewijs.
: "$pg_stop_exit"
for _ in $(seq 1 60); do
  current_restart_count="$(docker inspect --format '{{.RestartCount}}' MCOP)"
  current_health="$(docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{end}}' MCOP)"
  if (( current_restart_count > restart_count )) && [[ "$current_health" == "healthy" ]]; then
    break
  fi
  sleep 1
done
current_restart_count="$(docker inspect --format '{{.RestartCount}}' MCOP)"
current_health="$(docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{end}}' MCOP)"
if (( current_restart_count <= restart_count )) || [[ "$current_health" != "healthy" ]]; then
  docker inspect --format 'status={{.State.Status}} exit={{.State.ExitCode}} restart={{.RestartCount}} health={{if .State.Health}}{{.State.Health.Status}}{{end}} policy={{.HostConfig.RestartPolicy.Name}}' MCOP >&2
  docker logs --tail 80 MCOP >&2 || true
  echo "MCOP herstelde niet automatisch na de opzettelijke PostgreSQL-childexit." >&2
  exit 1
fi
test "$(docker exec MCOP psql --username=mcop --dbname=mcop --tuples-only --no-align \
  --command 'SELECT value FROM public.restore_probe WHERE id = 1;')" = "before-backup"

echo "Standalone backup/restore-contractgate voltooid: DockerMan-container MCOP, keybinding vóór destructie, lege database, read-only herstel, sessierevocation en automatische crashrestart."
