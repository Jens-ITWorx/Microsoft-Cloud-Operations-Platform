#!/usr/bin/env bash
set -euo pipefail
umask 077

usage() {
  echo "Usage: $0 --output DIR (--container MCOP | [--project NAME] [--env-file FILE] [--compose-file FILE ...])" >&2
}

output=""
project="mcop"
project_explicit=false
compose_files=()
env_file=""
standalone_container=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --output) output="${2:-}"; shift 2 ;;
    --container) standalone_container="${2:-}"; shift 2 ;;
    --project) project="${2:-}"; project_explicit=true; shift 2 ;;
    --env-file) env_file="${2:-}"; shift 2 ;;
    --compose-file) compose_files+=("${2:-}"); shift 2 ;;
    *) usage; exit 2 ;;
  esac
done

[[ -n "$output" ]] || { usage; exit 2; }
if [[ -n "$standalone_container" ]]; then
  [[ "$standalone_container" == "MCOP" ]] || {
    echo "Standalone appliancebackup accepteert uitsluitend de exacte DockerMan-containernaam 'MCOP'." >&2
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
compose=()
services=()
topology=""
writer_services=()
standalone_container_id=""

validate_standalone_container() {
  local container_id="$1"
  docker inspect "$container_id" | python3 -c 'import json, os, pathlib, sys
record = json.load(sys.stdin)[0]
if record.get("Name") != "/MCOP":
    raise SystemExit("De geïnspecteerde container is niet exact /MCOP.")
if not record.get("State", {}).get("Running"):
    raise SystemExit("Standalone backup vereist dat container MCOP actief is.")
labels = record.get("Config", {}).get("Labels") or {}
if labels.get("com.docker.compose.project"):
    raise SystemExit("Container MCOP is Compose-beheerd; gebruik de Compose-route in plaats van --container.")
host = record.get("HostConfig") or {}
if host.get("Privileged"):
    raise SystemExit("Container MCOP is privileged; backup wordt geweigerd.")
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
  if [[ "$(docker inspect --format '{{.HostConfig.ReadonlyRootfs}}' "$standalone_container_id")" != "true" ]]; then
    echo "WAARSCHUWING: broncontainer MCOP heeft een writable rootfs. De backup wordt gemaakt als pre-hardening migratiepunt; restore vereist een read-only target." >&2
  fi
  standalone_security_options="$(docker inspect --format '{{json .HostConfig.SecurityOpt}}' "$standalone_container_id")"
  standalone_cap_drop="$(docker inspect --format '{{json .HostConfig.CapDrop}}' "$standalone_container_id")"
  if [[ "$standalone_security_options" != *"no-new-privileges"* ]]; then
    echo "WAARSCHUWING: broncontainer MCOP mist no-new-privileges. De backup wordt gemaakt als pre-hardening migratiepunt; restore vereist deze grens." >&2
  fi
  if [[ "$standalone_cap_drop" != *'"ALL"'* ]]; then
    echo "WAARSCHUWING: broncontainer MCOP mist cap-drop ALL. De backup wordt gemaakt als pre-hardening migratiepunt; restore vereist deze grens." >&2
  fi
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
  for service in "${services[@]}"; do
    container_id="$("${compose[@]}" ps --quiet "$service")"
    if [[ -z "$container_id" || "$(docker inspect --format '{{.State.Running}}' "$container_id")" != "true" ]]; then
      echo "Backup vereist een volledig draaiende doelstack; service '$service' is niet actief." >&2
      exit 1
    fi
  done
fi

output="$(realpath -m "$output")"
if [[ -e "$output" ]]; then
  [[ -d "$output" ]] || { echo "Backupdoel is geen directory: $output" >&2; exit 1; }
  if [[ -n "$(find "$output" -mindepth 1 -maxdepth 1 -print -quit 2>/dev/null)" ]]; then
    echo "Backupdoel bestaat en is niet leeg: $output" >&2
    exit 1
  fi
  rmdir "$output"
fi
mkdir -p "$(dirname "$output")"
staging="$(mktemp -d "${output}.partial.XXXXXX")"
maintenance_container=""
resume_required=false

stop_maintenance_container() {
  [[ -n "$maintenance_container" ]] || return 0
  docker stop --time 30 "$maintenance_container" >/dev/null 2>&1 || true
  docker rm --force "$maintenance_container" >/dev/null 2>&1 || true
  maintenance_container=""
}

resume_stack() {
  stop_maintenance_container
  if [[ "$resume_required" != "true" ]]; then
    return 0
  fi
  if [[ "$topology" == "standalone-appliance" ]]; then
    docker start "$standalone_container_id" >/dev/null
    wait_for_container_health "$standalone_container_id" 240
  elif [[ "$topology" == "appliance" ]]; then
    "${compose[@]}" up --detach --wait --wait-timeout 240 mcop
  else
    "${compose[@]}" up --detach --wait --wait-timeout 240 "${writer_services[@]}"
  fi
  resume_required=false
}

cleanup() {
  local exit_code=$?
  trap - EXIT INT TERM
  set +e
  resume_stack
  local resume_code=$?
  if [[ $resume_code -ne 0 ]]; then
    echo "De backup kon de oorspronkelijke stack niet herstellen; operatorinterventie is vereist." >&2
    exit_code=1
  fi
  if [[ $exit_code -ne 0 && -n "$staging" && "$staging" == "${output}.partial."* ]]; then
    rm -rf -- "$staging"
  fi
  exit "$exit_code"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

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

container_for_service() {
  local service="$1"
  if [[ "$topology" == "standalone-appliance" ]]; then
    printf '%s\n' "$standalone_container_id"
  else
    "${compose[@]}" ps --quiet "$service"
  fi
}

runtime_images="$staging/runtime-images.jsonl"
: > "$runtime_images"
for service in "${services[@]}"; do
  container_id="$(container_for_service "$service")"
  image_id="$(docker inspect --format '{{.Image}}' "$container_id")"
  image_reference="$(docker inspect --format '{{.Config.Image}}' "$container_id")"
  repo_digests="$(docker image inspect --format '{{json .RepoDigests}}' "$image_id")"
  image_version="$(docker image inspect --format '{{index .Config.Labels "org.opencontainers.image.version"}}' "$image_id")"
  image_revision="$(docker image inspect --format '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$image_id")"
  image_created="$(docker image inspect --format '{{.Created}}' "$image_id")"
  read_only_rootfs="$(docker inspect --format '{{.HostConfig.ReadonlyRootfs}}' "$container_id")"
  privileged="$(docker inspect --format '{{.HostConfig.Privileged}}' "$container_id")"
  security_options="$(docker inspect --format '{{json .HostConfig.SecurityOpt}}' "$container_id")"
  dropped_capabilities="$(docker inspect --format '{{json .HostConfig.CapDrop}}' "$container_id")"
  [[ "$image_version" == "<no value>" ]] && image_version=""
  [[ "$image_revision" == "<no value>" ]] && image_revision=""
  MCOP_BACKUP_SERVICE="$service" \
  MCOP_BACKUP_IMAGE_ID="$image_id" \
  MCOP_BACKUP_IMAGE_REFERENCE="$image_reference" \
  MCOP_BACKUP_REPO_DIGESTS="$repo_digests" \
  MCOP_BACKUP_IMAGE_VERSION="$image_version" \
  MCOP_BACKUP_IMAGE_REVISION="$image_revision" \
  MCOP_BACKUP_IMAGE_CREATED="$image_created" \
  MCOP_BACKUP_READ_ONLY_ROOTFS="$read_only_rootfs" \
  MCOP_BACKUP_PRIVILEGED="$privileged" \
  MCOP_BACKUP_SECURITY_OPTIONS="$security_options" \
  MCOP_BACKUP_DROPPED_CAPABILITIES="$dropped_capabilities" \
    python3 -c 'import json, os
digests = json.loads(os.environ["MCOP_BACKUP_REPO_DIGESTS"] or "[]") or []
security_options = json.loads(os.environ["MCOP_BACKUP_SECURITY_OPTIONS"] or "[]") or []
dropped_capabilities = json.loads(os.environ["MCOP_BACKUP_DROPPED_CAPABILITIES"] or "[]") or []
print(json.dumps({
    "service": os.environ["MCOP_BACKUP_SERVICE"],
    "reference": os.environ["MCOP_BACKUP_IMAGE_REFERENCE"],
    "imageId": os.environ["MCOP_BACKUP_IMAGE_ID"],
    "repoDigest": digests[0] if digests else None,
    "version": os.environ["MCOP_BACKUP_IMAGE_VERSION"] or None,
    "revision": os.environ["MCOP_BACKUP_IMAGE_REVISION"] or None,
    "created": os.environ["MCOP_BACKUP_IMAGE_CREATED"],
    "hardening": {
        "readOnlyRootfs": os.environ["MCOP_BACKUP_READ_ONLY_ROOTFS"].lower() == "true",
        "privileged": os.environ["MCOP_BACKUP_PRIVILEGED"].lower() == "true",
        "noNewPrivileges": any(value.startswith("no-new-privileges") for value in security_options),
        "capDropAll": "ALL" in dropped_capabilities,
    },
}, separators=(",", ":")))' >> "$runtime_images"
done

wait_for_postgres() {
  local container_id="$1"
  local attempt
  for attempt in $(seq 1 60); do
    if docker exec "$container_id" pg_isready --host 127.0.0.1 --username mcop --dbname mcop >/dev/null 2>&1; then
      return 0
    fi
    sleep 1
  done
  echo "De geïsoleerde PostgreSQL-maintenanceinstance werd niet tijdig gereed." >&2
  return 1
}

secret_fingerprint_in_container() {
  local container_id="$1"
  local variable_name="$2"
  docker exec --env "MCOP_FINGERPRINT_VARIABLE=$variable_name" "$container_id" bash -c '
    set -euo pipefail
    secret_path="$(printenv "$MCOP_FINGERPRINT_VARIABLE")"
    test -n "$secret_path" && test -f "$secret_path"
    sha256sum -- "$secret_path" | awk "{print \$1}"
  '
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
  maintenance_container="MCOP-backup-maintenance-$$-$RANDOM"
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

data_encryption_key_fingerprint=""
if [[ "$topology" == "standalone-appliance" ]]; then
  data_encryption_key_fingerprint="$(secret_fingerprint_in_container "$standalone_container_id" MCOP_DATA_PROTECTION_KEY_FILE)" || {
    echo "De gemounte externe data-encryption key kan niet veilig worden gefingerprint." >&2
    exit 1
  }
  docker stop --time 30 "$standalone_container_id" >/dev/null
  resume_required=true
  start_standalone_maintenance
  wait_for_postgres "$maintenance_container"
  database_version="$(docker exec "$maintenance_container" pg_dump --version)"
  applied_migrations="$(docker exec "$maintenance_container" psql \
    --username=mcop --dbname=mcop --tuples-only --no-align \
    --command 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId";')"
  docker exec "$maintenance_container" pg_dump \
    --username=mcop --dbname=mcop --format=custom > "$staging/database.dump.tmp"
  docker exec "$maintenance_container" bash -c \
    'exec tar -C /opt/mcop/api/data/exports -cf - .' > "$staging/exports.tar"
  docker exec "$maintenance_container" bash -c \
    'exec tar -C /opt/mcop/api/data/keys -cf - .' > "$staging/data-protection-keys.tar"
  docker exec -i "$maintenance_container" pg_restore --list \
    < "$staging/database.dump.tmp" >/dev/null
elif [[ "$topology" == "appliance" ]]; then
  "${compose[@]}" stop mcop
  resume_required=true
  maintenance_container="$("${compose[@]}" run --detach --no-deps \
    --entrypoint docker-entrypoint.sh mcop \
    postgres -c listen_addresses=127.0.0.1)"
  docker inspect "$maintenance_container" >/dev/null
  wait_for_postgres "$maintenance_container"
  data_encryption_key_fingerprint="$(secret_fingerprint_in_container "$maintenance_container" MCOP_DATA_PROTECTION_KEY_FILE)" || {
    echo "De gemounte externe data-encryption key kan niet veilig worden gefingerprint." >&2
    exit 1
  }
  database_version="$(docker exec "$maintenance_container" pg_dump --version)"
  applied_migrations="$(docker exec "$maintenance_container" psql \
    --username=mcop --dbname=mcop --tuples-only --no-align \
    --command 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId";')"
  docker exec "$maintenance_container" pg_dump \
    --username=mcop --dbname=mcop --format=custom > "$staging/database.dump.tmp"
  docker exec "$maintenance_container" bash -c \
    'exec tar -C /opt/mcop/api/data/exports -cf - .' > "$staging/exports.tar"
  docker exec "$maintenance_container" bash -c \
    'exec tar -C /opt/mcop/api/data/keys -cf - .' > "$staging/data-protection-keys.tar"
  docker exec -i "$maintenance_container" pg_restore --list \
    < "$staging/database.dump.tmp" >/dev/null
else
  "${compose[@]}" stop "${writer_services[@]}"
  resume_required=true
  data_encryption_key_fingerprint="$("${compose[@]}" run --rm -T --no-deps --entrypoint bash api -c '
    set -euo pipefail
    test -n "${MCOP_DATA_PROTECTION_KEY_FILE:-}" && test -f "$MCOP_DATA_PROTECTION_KEY_FILE"
    sha256sum -- "$MCOP_DATA_PROTECTION_KEY_FILE" | awk "{print \$1}"
  ')" || {
    echo "De gemounte externe data-encryption key kan niet veilig worden gefingerprint." >&2
    exit 1
  }
  database_version="$("${compose[@]}" exec -T postgres pg_dump --version)"
  applied_migrations="$("${compose[@]}" exec -T postgres psql \
    --username=mcop --dbname=mcop --tuples-only --no-align \
    --command 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId";')"
  "${compose[@]}" exec -T postgres pg_dump \
    --username=mcop --dbname=mcop --format=custom > "$staging/database.dump.tmp"
  "${compose[@]}" run --rm -T --no-deps --entrypoint bash api -c \
    'exec tar -C /app/data/exports -cf - .' > "$staging/exports.tar"
  "${compose[@]}" run --rm -T --no-deps --entrypoint bash api -c \
    'exec tar -C /app/data/keys -cf - .' > "$staging/data-protection-keys.tar"
  "${compose[@]}" exec -T postgres pg_restore --list \
    < "$staging/database.dump.tmp" >/dev/null
fi

[[ "$data_encryption_key_fingerprint" =~ ^[0-9a-f]{64}$ ]] || {
  echo "De data-encryption-keyfingerprint heeft geen geldige SHA-256-vorm." >&2
  exit 1
}

latest_migration="${applied_migrations##*$'\n'}"
latest_migration="${latest_migration%$'\r'}"
test -n "$latest_migration" || { echo "De actuele EF-schema-identiteit ontbreekt; backup wordt geweigerd." >&2; exit 1; }
for artifact in database.dump.tmp exports.tar data-protection-keys.tar; do
  test -s "$staging/$artifact" || { echo "Backupartifact is leeg: $artifact" >&2; exit 1; }
done
mv "$staging/database.dump.tmp" "$staging/database.dump"

resume_stack

created="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
MCOP_BACKUP_CREATED="$created" \
MCOP_BACKUP_PROJECT="$project" \
MCOP_BACKUP_TOPOLOGY="$topology" \
MCOP_BACKUP_DATABASE_VERSION="$database_version" \
MCOP_BACKUP_LATEST_MIGRATION="$latest_migration" \
MCOP_BACKUP_APPLIED_MIGRATIONS="$applied_migrations" \
MCOP_BACKUP_RUNTIME_IMAGES="$runtime_images" \
MCOP_BACKUP_DATA_KEY_FINGERPRINT="$data_encryption_key_fingerprint" \
  python3 - "$staging/release-manifest.json" <<'PY'
import json
import os
import sys

with open(os.environ["MCOP_BACKUP_RUNTIME_IMAGES"], encoding="utf-8") as source:
    images = [json.loads(line) for line in source if line.strip()]
source_revision = next((item["revision"] for item in images if item.get("revision")), "release-artifact")
manifest = {
    "format": "mcop-platform-backup-v2",
    "createdAt": os.environ["MCOP_BACKUP_CREATED"],
    "sourceCommit": source_revision,
    "topology": {
        "kind": os.environ["MCOP_BACKUP_TOPOLOGY"],
        "composeProject": None if os.environ["MCOP_BACKUP_TOPOLOGY"] == "standalone-appliance" else os.environ["MCOP_BACKUP_PROJECT"],
        "containerName": "MCOP" if os.environ["MCOP_BACKUP_TOPOLOGY"] == "standalone-appliance" else None,
        "services": [item["service"] for item in images],
    },
    "consistency": {
        "applicationWritersStopped": True,
        "databaseDump": "PostgreSQL custom format",
        "exportsAndKeyringQuiesced": True,
    },
    "database": {
        "engine": os.environ["MCOP_BACKUP_DATABASE_VERSION"],
        "name": "mcop",
        "latestEfMigration": os.environ["MCOP_BACKUP_LATEST_MIGRATION"],
        "appliedEfMigrations": os.environ["MCOP_BACKUP_APPLIED_MIGRATIONS"].splitlines(),
    },
    "runtimeImages": images,
    "sourceHardening": {item["service"]: item["hardening"] for item in images},
    "includes": ["database", "exports", "aspnet-data-protection-keys"],
    "externalRecoveryDependencies": [
        "data-encryption-key",
        "worker-hmac",
        "deployment configuration",
        "OIDC/provider reconsent",
    ],
    "recoveryFingerprints": {
        "dataEncryptionKey": {
            "algorithm": "sha256",
            "value": os.environ["MCOP_BACKUP_DATA_KEY_FINGERPRINT"],
        },
    },
}
with open(sys.argv[1], "w", encoding="utf-8", newline="\n") as target:
    json.dump(manifest, target, indent=2, ensure_ascii=False)
    target.write("\n")
PY
rm -f -- "$runtime_images"

(
  cd "$staging"
  sha256sum database.dump exports.tar data-protection-keys.tar release-manifest.json > SHA256SUMS
  sha256sum --check --strict SHA256SUMS >/dev/null
)
chmod 0700 "$staging"
chmod 0600 "$staging"/*
mv "$staging" "$output"
staging=""
echo "MCOP-backup voltooid: $output (topologie: $topology, schema: $latest_migration)"
