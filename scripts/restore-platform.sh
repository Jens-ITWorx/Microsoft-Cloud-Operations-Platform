#!/usr/bin/env bash
set -euo pipefail
umask 077

usage() {
  echo "Usage: $0 --input DIR --confirm RESTORE [--allow-image-mismatch] (--container MCOP | [--project NAME] [--env-file FILE] [--compose-file FILE ...])" >&2
}

input=""
confirmation=""
allow_image_mismatch=false
project="mcop"
project_explicit=false
compose_files=()
env_file=""
standalone_container=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --input) input="${2:-}"; shift 2 ;;
    --confirm) confirmation="${2:-}"; shift 2 ;;
    --allow-image-mismatch) allow_image_mismatch=true; shift ;;
    --container) standalone_container="${2:-}"; shift 2 ;;
    --project) project="${2:-}"; project_explicit=true; shift 2 ;;
    --env-file) env_file="${2:-}"; shift 2 ;;
    --compose-file) compose_files+=("${2:-}"); shift 2 ;;
    *) usage; exit 2 ;;
  esac
done

[[ -n "$input" && "$confirmation" == "RESTORE" ]] || { usage; exit 2; }
if [[ -n "$standalone_container" ]]; then
  [[ "$standalone_container" == "MCOP" ]] || {
    echo "Standalone appliancerestore accepteert uitsluitend de exacte DockerMan-containernaam 'MCOP'." >&2
    exit 2
  }
  if [[ "$project_explicit" == "true" || -n "$env_file" || ${#compose_files[@]} -gt 0 ]]; then
    echo "--container MCOP kan niet met Compose-opties worden gecombineerd." >&2
    exit 2
  fi
fi
[[ "$project" =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,126}$ ]] || {
  echo "Ongeldige Compose-projectnaam." >&2
  exit 2
}
for tool in docker python3 realpath sha256sum; do
  command -v "$tool" >/dev/null || { echo "Vereiste tool ontbreekt: $tool" >&2; exit 1; }
done

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repository_root"
if [[ ${#compose_files[@]} -eq 0 ]]; then
  compose_files=("docker-compose.yml")
fi
input="$(realpath "$input")"
for required in database.dump exports.tar data-protection-keys.tar release-manifest.json SHA256SUMS; do
  [[ -f "$input/$required" && ! -L "$input/$required" ]] || {
    echo "Backupbestand ontbreekt of is geen regulier bestand: $required" >&2
    exit 1
  }
done

declare -A checksum_files=()
while IFS= read -r checksum_line; do
  if [[ ! "$checksum_line" =~ ^[0-9a-fA-F]{64}[[:space:]]+[\*]?([^[:space:]]+)$ ]]; then
    echo "Ongeldige SHA256SUMS-regel." >&2
    exit 1
  fi
  checksum_name="${BASH_REMATCH[1]}"
  case "$checksum_name" in
    database.dump|exports.tar|data-protection-keys.tar|release-manifest.json) ;;
    *) echo "Niet-toegestaan bestand in SHA256SUMS: $checksum_name" >&2; exit 1 ;;
  esac
  [[ -z "${checksum_files[$checksum_name]:-}" ]] || {
    echo "Dubbele checksum-entry: $checksum_name" >&2
    exit 1
  }
  checksum_files[$checksum_name]=1
done < "$input/SHA256SUMS"
[[ ${#checksum_files[@]} -eq 4 ]] || { echo "SHA256SUMS is niet compleet." >&2; exit 1; }
(
  cd "$input"
  sha256sum --check --strict SHA256SUMS
)

python3 - "$input/exports.tar" "$input/data-protection-keys.tar" <<'PY'
import pathlib
import sys
import tarfile

for archive_path in sys.argv[1:]:
    with tarfile.open(archive_path, mode="r:*") as archive:
        for member in archive.getmembers():
            path = pathlib.PurePosixPath(member.name)
            if path.is_absolute() or ".." in path.parts:
                raise SystemExit(f"Onveilig pad in backuparchief: {member.name}")
            if member.issym() or member.islnk() or member.isdev() or member.isfifo():
                raise SystemExit(f"Niet-toegestaan archieftype in backup: {member.name}")
PY

mapfile -t manifest_values < <(python3 - "$input/release-manifest.json" <<'PY'
import json
import sys

with open(sys.argv[1], encoding="utf-8") as source:
    manifest = json.load(source)
print(manifest.get("format", ""))
print(manifest.get("topology", {}).get("kind", ""))
print(manifest.get("database", {}).get("latestEfMigration", ""))
print(json.dumps(manifest.get("database", {}).get("appliedEfMigrations", []), separators=(",", ":")))
fingerprint = manifest.get("recoveryFingerprints", {}).get("dataEncryptionKey", {})
print(fingerprint.get("algorithm", ""))
print(fingerprint.get("value", ""))
PY
)
manifest_format="${manifest_values[0]:-}"
manifest_topology="${manifest_values[1]:-}"
expected_migration="${manifest_values[2]:-}"
expected_migrations_json="${manifest_values[3]:-[]}"
data_key_fingerprint_algorithm="${manifest_values[4]:-}"
expected_data_key_fingerprint="${manifest_values[5]:-}"
manifest_format="${manifest_format%$'\r'}"
manifest_topology="${manifest_topology%$'\r'}"
expected_migration="${expected_migration%$'\r'}"
expected_migrations_json="${expected_migrations_json%$'\r'}"
data_key_fingerprint_algorithm="${data_key_fingerprint_algorithm%$'\r'}"
expected_data_key_fingerprint="${expected_data_key_fingerprint%$'\r'}"
if [[ "$manifest_format" != "mcop-platform-backup-v2" ]]; then
  echo "Niet-ondersteund backupformaat: $manifest_format" >&2
  exit 1
fi
if [[ "$manifest_format" == "mcop-platform-backup-v2" ]]; then
  MCOP_RESTORE_EXPECTED_LATEST="$expected_migration" \
  MCOP_RESTORE_EXPECTED_MIGRATIONS="$expected_migrations_json" \
    python3 -c 'import json, os
migrations = json.loads(os.environ["MCOP_RESTORE_EXPECTED_MIGRATIONS"])
if not migrations or migrations[-1] != os.environ["MCOP_RESTORE_EXPECTED_LATEST"]:
    raise SystemExit("Het v2-backupmanifest bevat geen coherente EF-schema-identiteit.")'
  if [[ "$data_key_fingerprint_algorithm" != "sha256" \
     || ! "$expected_data_key_fingerprint" =~ ^[0-9a-f]{64}$ ]]; then
    echo "Het v2-backupmanifest mist een geldige data-encryption-keyfingerprint." >&2
    exit 1
  fi
fi

compose=()
services=()
topology=""
writer_services=()
standalone_container_id=""

validate_standalone_container() {
  local container_id="$1"
  docker inspect "$container_id" | python3 -c 'import json, pathlib, sys
record = json.load(sys.stdin)[0]
if record.get("Name") != "/MCOP":
    raise SystemExit("De geïnspecteerde container is niet exact /MCOP.")
labels = record.get("Config", {}).get("Labels") or {}
if labels.get("com.docker.compose.project"):
    raise SystemExit("Container MCOP is Compose-beheerd; gebruik de Compose-route in plaats van --container.")
host = record.get("HostConfig") or {}
if not host.get("ReadonlyRootfs") or host.get("Privileged"):
    raise SystemExit("Container MCOP mist de vereiste read-only/non-privileged appliancegrens.")
if "ALL" not in (host.get("CapDrop") or []):
    raise SystemExit("Container MCOP mist cap-drop ALL.")
if not any(value.startswith("no-new-privileges") for value in (host.get("SecurityOpt") or [])):
    raise SystemExit("Container MCOP mist no-new-privileges.")
env = {}
for value in record.get("Config", {}).get("Env") or []:
    key, separator, item = value.partition("=")
    if separator:
        env[key] = item
if env.get("POSTGRES_DB", "mcop") != "mcop" or env.get("POSTGRES_USER", "mcop") != "mcop":
    raise SystemExit("Container MCOP gebruikt niet de verwachte PostgreSQL-database/user.")
pgdata = pathlib.PurePosixPath(env.get("PGDATA", "/var/lib/postgresql/18/docker"))
if not pgdata.is_absolute() or not str(pgdata).startswith("/var/lib/postgresql/"):
    raise SystemExit("Container MCOP heeft een onverwachte PGDATA-locatie.")
mounts = record.get("Mounts") or []
def require_rw(destination):
    match = next((item for item in mounts if item.get("Destination") == destination), None)
    if match is None or not match.get("RW"):
        raise SystemExit(f"Container MCOP mist de vereiste read-write mount {destination}.")
for destination in ("/var/lib/postgresql", "/opt/mcop/api/data/exports", "/opt/mcop/api/data/keys"):
    require_rw(destination)
key_path = env.get("MCOP_DATA_PROTECTION_KEY_FILE", "")
if not key_path or not pathlib.PurePosixPath(key_path).is_absolute():
    raise SystemExit("Container MCOP mist MCOP_DATA_PROTECTION_KEY_FILE.")
key_mount = next((item for item in mounts if key_path == item.get("Destination") or key_path.startswith(item.get("Destination", "").rstrip("/") + "/")), None)
if key_mount is None or key_mount.get("RW"):
    raise SystemExit("De externe data-encryption key van container MCOP is niet read-only gemount.")'
}

if [[ -n "$standalone_container" ]]; then
  standalone_container_id="$(docker inspect --type container --format '{{.Id}}' "$standalone_container" 2>/dev/null)" || {
    echo "Standalone container MCOP bestaat niet." >&2
    exit 1
  }
  validate_standalone_container "$standalone_container_id"
  topology="standalone-appliance"
  services=("MCOP")
else
  if [[ ${#compose_files[@]} -eq 0 ]]; then
    compose_files=("docker-compose.yml")
  fi
  compose=(docker compose --project-name "$project")
  if [[ -n "$env_file" ]]; then
    [[ -f "$env_file" ]] || { echo "Environmentbestand ontbreekt: $env_file" >&2; exit 1; }
    compose+=(--env-file "$(realpath "$env_file")")
  fi
  for compose_file in "${compose_files[@]}"; do
    [[ -f "$compose_file" ]] || { echo "Composebestand ontbreekt: $compose_file" >&2; exit 1; }
    compose+=(--file "$(realpath "$compose_file")")
  done
  mapfile -t services < <("${compose[@]}" config --services)
fi

has_service() {
  local expected="$1"
  local service
  for service in "${services[@]}"; do
    [[ "$service" == "$expected" ]] && return 0
  done
  return 1
}

if [[ -z "$standalone_container" ]]; then
  if [[ ${#services[@]} -eq 1 && "${services[0]}" == "mcop" ]]; then
    topology="appliance"
  elif has_service postgres && has_service api; then
    topology="scale-out"
    for service in web worker-powershell api; do
      has_service "$service" && writer_services+=("$service")
    done
  else
    echo "Niet-ondersteunde MCOP-topologie. Verwacht alleen service 'mcop' of minimaal 'postgres' en 'api'." >&2
    exit 1
  fi
  "${compose[@]}" create >/dev/null
fi
if [[ "$manifest_format" == "mcop-platform-backup-v2" ]]; then
  if [[ "$manifest_topology" != "$topology" && "$allow_image_mismatch" != "true" ]]; then
    echo "Backup- en doeltopologie verschillen ($manifest_topology versus $topology). Gebruik alleen na review --allow-image-mismatch." >&2
    exit 1
  fi
  for service in "${services[@]}"; do
    if [[ "$topology" == "standalone-appliance" ]]; then
      container_id="$standalone_container_id"
    else
      container_id="$("${compose[@]}" ps --all --quiet "$service")"
    fi
    [[ -n "$container_id" ]] || { echo "Doelcontainer ontbreekt voor service: $service" >&2; exit 1; }
    actual_image_id="$(docker inspect --format '{{.Image}}' "$container_id")"
    expected_image_id="$(python3 - "$input/release-manifest.json" "$service" <<'PY'
import json
import sys

with open(sys.argv[1], encoding="utf-8") as source:
    manifest = json.load(source)
match = next((item for item in manifest.get("runtimeImages", []) if item.get("service") == sys.argv[2]), None)
print(match.get("imageId", "") if match else "")
PY
)"
    expected_image_id="${expected_image_id%$'\r'}"
    if [[ "$actual_image_id" != "$expected_image_id" ]]; then
      if [[ "$allow_image_mismatch" != "true" ]]; then
        echo "Doelimage voor service '$service' wijkt af van het backupmanifest." >&2
        exit 1
      fi
      echo "WAARSCHUWING: expliciet toegestane image-afwijking voor service '$service'." >&2
    fi
  done
else
  echo "WAARSCHUWING: legacy v1-backup bevat geen verifieerbare image- en schema-identiteit." >&2
fi

if [[ "$topology" == "standalone-appliance" ]]; then
  standalone_image_id="$(docker inspect --format '{{.Image}}' "$standalone_container_id")"
  MSYS_NO_PATHCONV=1 docker run --rm --interactive --network none --read-only --security-opt no-new-privileges=true \
    --cap-drop ALL --entrypoint pg_restore "$standalone_image_id" --list \
    < "$input/database.dump" >/dev/null
elif [[ "$topology" == "appliance" ]]; then
  "${compose[@]}" run --rm -T --no-deps --entrypoint pg_restore mcop --list \
    < "$input/database.dump" >/dev/null
else
  "${compose[@]}" run --rm -T --no-deps --entrypoint pg_restore postgres --list \
    < "$input/database.dump" >/dev/null
fi

standalone_secret_fingerprint() {
  local variable_name="$1"
  local image_id secret_path
  image_id="$(docker inspect --format '{{.Image}}' "$standalone_container_id")"
  secret_path="$(docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$standalone_container_id" \
    | sed -n "s/^${variable_name}=//p" | tail -n 1)"
  test -n "$secret_path"
  MSYS_NO_PATHCONV=1 docker run --rm --network none --read-only \
    --security-opt no-new-privileges=true --cap-drop ALL \
    --volumes-from "$standalone_container_id" \
    --env "MCOP_FINGERPRINT_PATH=$secret_path" \
    --entrypoint bash "$image_id" -c '
      set -euo pipefail
      test -f "$MCOP_FINGERPRINT_PATH"
      sha256sum -- "$MCOP_FINGERPRINT_PATH" | awk "{print \$1}"
    '
}

target_data_key_fingerprint=""
if [[ "$manifest_format" == "mcop-platform-backup-v2" ]]; then
  if [[ "$topology" == "standalone-appliance" ]]; then
    target_data_key_fingerprint="$(standalone_secret_fingerprint MCOP_DATA_PROTECTION_KEY_FILE)" || {
      echo "De target data-encryption key kan niet veilig worden gefingerprint; restore blijft onaangeroerd." >&2
      exit 1
    }
  elif [[ "$topology" == "appliance" ]]; then
    target_data_key_fingerprint="$("${compose[@]}" run --rm -T --no-deps --entrypoint bash mcop -c '
      set -euo pipefail
      test -n "${MCOP_DATA_PROTECTION_KEY_FILE:-}" && test -f "$MCOP_DATA_PROTECTION_KEY_FILE"
      sha256sum -- "$MCOP_DATA_PROTECTION_KEY_FILE" | awk "{print \$1}"
    ')" || {
      echo "De target data-encryption key kan niet veilig worden gefingerprint; restore blijft onaangeroerd." >&2
      exit 1
    }
  else
    target_data_key_fingerprint="$("${compose[@]}" run --rm -T --no-deps --entrypoint bash api -c '
      set -euo pipefail
      test -n "${MCOP_DATA_PROTECTION_KEY_FILE:-}" && test -f "$MCOP_DATA_PROTECTION_KEY_FILE"
      sha256sum -- "$MCOP_DATA_PROTECTION_KEY_FILE" | awk "{print \$1}"
    ')" || {
      echo "De target data-encryption key kan niet veilig worden gefingerprint; restore blijft onaangeroerd." >&2
      exit 1
    }
  fi
  if [[ "$target_data_key_fingerprint" != "$expected_data_key_fingerprint" ]]; then
    echo "De target data-encryption key hoort niet bij deze backup; restore blijft onaangeroerd." >&2
    exit 1
  fi
fi

maintenance_container=""
destructive_started=false
restore_succeeded=false

stop_maintenance_container() {
  [[ -n "$maintenance_container" ]] || return 0
  docker stop --time 30 "$maintenance_container" >/dev/null 2>&1 || true
  docker rm --force "$maintenance_container" >/dev/null 2>&1 || true
  maintenance_container=""
}

cleanup() {
  local exit_code=$?
  trap - EXIT INT TERM
  set +e
  stop_maintenance_container
  if [[ $exit_code -ne 0 && "$destructive_started" == "true" && "$restore_succeeded" != "true" ]]; then
    if [[ "$topology" == "standalone-appliance" ]]; then
      docker stop --time 30 "$standalone_container_id" >/dev/null 2>&1 || true
    elif [[ "$topology" == "appliance" ]]; then
      "${compose[@]}" stop mcop >/dev/null 2>&1 || true
    else
      "${compose[@]}" stop "${writer_services[@]}" >/dev/null 2>&1 || true
    fi
    echo "Restore faalde na de destructieve grens. Applicatiewriters blijven bewust gestopt; herstel de oorzaak en voer de restore opnieuw uit." >&2
  fi
  exit "$exit_code"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

wait_for_postgres() {
  local container_id="$1"
  local attempt
  for attempt in $(seq 1 60); do
    if docker exec "$container_id" pg_isready --host 127.0.0.1 --username mcop --dbname postgres >/dev/null 2>&1; then
      return 0
    fi
    sleep 1
  done
  echo "De geïsoleerde PostgreSQL-maintenanceinstance werd niet tijdig gereed." >&2
  return 1
}

wait_for_container_health() {
  local container_id="$1"
  local timeout_seconds="$2"
  local attempt state health
  for attempt in $(seq 1 "$timeout_seconds"); do
    state="$(docker inspect --format '{{.State.Running}}' "$container_id" 2>/dev/null || true)"
    health="$(docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' "$container_id" 2>/dev/null || true)"
    if [[ "$state" == "true" && ( "$health" == "healthy" || "$health" == "none" ) ]]; then
      return 0
    fi
    [[ "$state" != "false" ]] || return 1
    sleep 1
  done
  echo "Container MCOP werd niet tijdig healthy." >&2
  return 1
}

start_standalone_maintenance() {
  local image_id pgdata postgres_db postgres_user postgres_password_file data_key_file
  image_id="$(docker inspect --format '{{.Image}}' "$standalone_container_id")"
  pgdata="$(docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$standalone_container_id" | sed -n 's/^PGDATA=//p' | tail -n 1)"
  postgres_db="$(docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$standalone_container_id" | sed -n 's/^POSTGRES_DB=//p' | tail -n 1)"
  postgres_user="$(docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$standalone_container_id" | sed -n 's/^POSTGRES_USER=//p' | tail -n 1)"
  postgres_password_file="$(docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$standalone_container_id" | sed -n 's/^POSTGRES_PASSWORD_FILE=//p' | tail -n 1)"
  data_key_file="$(docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$standalone_container_id" | sed -n 's/^MCOP_DATA_PROTECTION_KEY_FILE=//p' | tail -n 1)"
  : "${pgdata:=/var/lib/postgresql/18/docker}"
  : "${postgres_db:=mcop}"
  : "${postgres_user:=mcop}"
  maintenance_container="MCOP-restore-maintenance-$$-$RANDOM"
  local run=(docker run --detach --name "$maintenance_container" --network none
    --read-only --security-opt no-new-privileges=true --cap-drop ALL
    --cap-add CHOWN --cap-add DAC_OVERRIDE --cap-add FOWNER --cap-add SETGID --cap-add SETUID
    --pids-limit 256 --tmpfs /tmp:rw,noexec,nosuid,nodev,size=32m
    --tmpfs /run:rw,noexec,nosuid,nodev,size=32m
    --volumes-from "$standalone_container_id"
    --env "PGDATA=$pgdata" --env "POSTGRES_DB=$postgres_db" --env "POSTGRES_USER=$postgres_user")
  [[ -z "$postgres_password_file" ]] || run+=(--env "POSTGRES_PASSWORD_FILE=$postgres_password_file")
  [[ -z "$data_key_file" ]] || run+=(--env "MCOP_DATA_PROTECTION_KEY_FILE=$data_key_file")
  run+=(--entrypoint docker-entrypoint.sh "$image_id" postgres -c listen_addresses=127.0.0.1)
  MSYS_NO_PATHCONV=1 "${run[@]}" >/dev/null
  docker inspect "$maintenance_container" >/dev/null
}

destructive_started=true
if [[ "$topology" == "standalone-appliance" ]]; then
  docker stop --time 30 "$standalone_container_id" >/dev/null
  start_standalone_maintenance
  wait_for_postgres "$maintenance_container"
  postgres_exec=(docker exec "$maintenance_container")
  postgres_exec_stdin=(docker exec -i "$maintenance_container")
elif [[ "$topology" == "appliance" ]]; then
  "${compose[@]}" stop mcop
  maintenance_container="$("${compose[@]}" run --detach --no-deps \
    --entrypoint docker-entrypoint.sh mcop \
    postgres -c listen_addresses=127.0.0.1)"
  docker inspect "$maintenance_container" >/dev/null
  wait_for_postgres "$maintenance_container"
  postgres_exec=(docker exec "$maintenance_container")
  postgres_exec_stdin=(docker exec -i "$maintenance_container")
else
  "${compose[@]}" stop "${writer_services[@]}"
  "${compose[@]}" up --detach --wait --wait-timeout 120 postgres
  postgres_exec=("${compose[@]}" exec -T postgres)
  postgres_exec_stdin=("${compose[@]}" exec -T postgres)
fi

"${postgres_exec[@]}" dropdb --username=mcop --if-exists --force mcop
"${postgres_exec[@]}" createdb --username=mcop --owner=mcop --template=template0 --encoding=UTF8 mcop
"${postgres_exec_stdin[@]}" pg_restore \
  --username=mcop \
  --dbname=mcop \
  --no-owner \
  --no-privileges \
  --exit-on-error < "$input/database.dump"

restored_migrations="$("${postgres_exec[@]}" psql \
  --username=mcop --dbname=mcop --tuples-only --no-align \
  --command 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId";')"
restored_migration="${restored_migrations##*$'\n'}"
restored_migration="${restored_migration%$'\r'}"
test -n "$restored_migration" || { echo "De herstelde database bevat geen EF-schema-identiteit." >&2; exit 1; }
if [[ -n "$expected_migration" && "$restored_migration" != "$expected_migration" ]]; then
  echo "Hersteld schema wijkt af van het backupmanifest ($restored_migration versus $expected_migration)." >&2
  exit 1
fi
if [[ "$manifest_format" == "mcop-platform-backup-v2" ]]; then
  MCOP_RESTORE_EXPECTED_MIGRATIONS="$expected_migrations_json" \
  MCOP_RESTORE_ACTUAL_MIGRATIONS="$restored_migrations" \
    python3 -c 'import json, os
expected = json.loads(os.environ["MCOP_RESTORE_EXPECTED_MIGRATIONS"])
actual = os.environ["MCOP_RESTORE_ACTUAL_MIGRATIONS"].splitlines()
if actual != expected:
    raise SystemExit("De volledige herstelde EF-migratieketen wijkt af van het backupmanifest.")'
fi

# Een restore komt altijd veilig in read-only tenantmodus terug. Elke tenantcontext
# roteert, ook als de tenant al read-only was, en alle actieve sessies worden
# expliciet ingetrokken. Beide wijzigingen zijn atomair.
"${postgres_exec[@]}" psql --username=mcop --dbname=mcop --set ON_ERROR_STOP=1 \
  --command 'BEGIN; UPDATE platform.tenants SET "Mode" = '\''read-only'\'', "ConcurrencyVersion" = "ConcurrencyVersion" + 1; UPDATE platform.sessions SET "RevokedAt" = CURRENT_TIMESTAMP WHERE "RevokedAt" IS NULL; COMMIT;' \
  >/dev/null

if [[ "$topology" == "standalone-appliance" ]]; then
  docker exec -i "$maintenance_container" bash -c \
    'set -euo pipefail; find /opt/mcop/api/data/exports -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +; tar -C /opt/mcop/api/data/exports -xf -' \
    < "$input/exports.tar"
  docker exec -i "$maintenance_container" bash -c \
    'set -euo pipefail; find /opt/mcop/api/data/keys -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +; tar -C /opt/mcop/api/data/keys -xf -' \
    < "$input/data-protection-keys.tar"
  stop_maintenance_container
  docker start "$standalone_container_id" >/dev/null
  wait_for_container_health "$standalone_container_id" 240
elif [[ "$topology" == "appliance" ]]; then
  docker exec -i "$maintenance_container" bash -c \
    'set -euo pipefail; find /opt/mcop/api/data/exports -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +; tar -C /opt/mcop/api/data/exports -xf -' \
    < "$input/exports.tar"
  docker exec -i "$maintenance_container" bash -c \
    'set -euo pipefail; find /opt/mcop/api/data/keys -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +; tar -C /opt/mcop/api/data/keys -xf -' \
    < "$input/data-protection-keys.tar"
  stop_maintenance_container
  "${compose[@]}" up --detach --wait --wait-timeout 240 mcop
else
  "${compose[@]}" run --rm -T --no-deps --entrypoint bash api -c \
    'set -euo pipefail; find /app/data/exports -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +; tar -C /app/data/exports -xf -' \
    < "$input/exports.tar"
  "${compose[@]}" run --rm -T --no-deps --entrypoint bash api -c \
    'set -euo pipefail; find /app/data/keys -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +; tar -C /app/data/keys -xf -' \
    < "$input/data-protection-keys.tar"
  "${compose[@]}" up --detach --wait --wait-timeout 240
fi

if [[ "$topology" == "standalone-appliance" ]]; then
  final_migrations="$(docker exec "$standalone_container_id" psql \
    --username=mcop --dbname=mcop --tuples-only --no-align \
    --command 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId";')"
elif [[ "$topology" == "appliance" ]]; then
  running_container="$("${compose[@]}" ps --quiet mcop)"
  final_migrations="$(docker exec "$running_container" psql \
    --username=mcop --dbname=mcop --tuples-only --no-align \
    --command 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId";')"
else
  final_migrations="$("${compose[@]}" exec -T postgres psql \
    --username=mcop --dbname=mcop --tuples-only --no-align \
    --command 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId";')"
fi
final_migration="${final_migrations##*$'\n'}"
final_migration="${final_migration%$'\r'}"
if [[ -n "$expected_migration" && "$final_migration" != "$expected_migration" ]]; then
  if [[ "$topology" == "standalone-appliance" ]]; then
    docker stop --time 30 "$standalone_container_id"
  elif [[ "$topology" == "appliance" ]]; then
    "${compose[@]}" stop mcop
  else
    "${compose[@]}" stop "${writer_services[@]}"
  fi
  echo "De applicatie wijzigde het herstelde schema onverwacht; writers zijn opnieuw gestopt." >&2
  exit 1
fi
if [[ "$manifest_format" == "mcop-platform-backup-v2" ]]; then
  if ! MCOP_RESTORE_EXPECTED_MIGRATIONS="$expected_migrations_json" \
       MCOP_RESTORE_ACTUAL_MIGRATIONS="$final_migrations" \
       python3 -c 'import json, os, sys
sys.exit(0 if os.environ["MCOP_RESTORE_ACTUAL_MIGRATIONS"].splitlines() == json.loads(os.environ["MCOP_RESTORE_EXPECTED_MIGRATIONS"]) else 1)'; then
    if [[ "$topology" == "standalone-appliance" ]]; then
      docker stop --time 30 "$standalone_container_id"
    elif [[ "$topology" == "appliance" ]]; then
      "${compose[@]}" stop mcop
    else
      "${compose[@]}" stop "${writer_services[@]}"
    fi
    echo "De applicatie wijzigde de volledige herstelde migratieketen onverwacht; writers zijn opnieuw gestopt." >&2
    exit 1
  fi
fi

restore_succeeded=true
echo "MCOP-restore voltooid vanuit een lege database (topologie: $topology, schema: $final_migration). Tenantmodus is read-only en bestaande platformsessies zijn ingetrokken; valideer audit, providers en onduidelijke jobs vóór change mode."
