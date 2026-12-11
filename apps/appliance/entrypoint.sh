#!/usr/bin/env bash
set -euo pipefail
umask 077

api_pid=""
worker_pid=""
web_pid=""
postgres_pid=""
live_write_control_pid=""

shutdown() {
  trap - EXIT
  trap '' TERM INT
  local pid deadline
  local -a services=("$web_pid" "$worker_pid" "$api_pid" "$live_write_control_pid")
  for pid in "${services[@]}"; do
    if [[ -n "$pid" ]] && kill -0 "$pid" 2>/dev/null; then
      kill -TERM "$pid" 2>/dev/null || true
    fi
  done
  deadline=$((SECONDS + 5))
  for pid in "${services[@]}"; do
    [[ -n "$pid" ]] || continue
    while kill -0 "$pid" 2>/dev/null; do
      if (( SECONDS >= deadline )); then
        echo "MCOP-afsluittermijn verstreken voor serviceproces $pid." >&2
        kill -KILL "$pid" 2>/dev/null || true
        break
      fi
      sleep 0.2
    done
  done
  if [[ -n "$postgres_pid" ]] && kill -0 "$postgres_pid" 2>/dev/null; then
    if ! gosu postgres pg_ctl -D "$PGDATA" -m fast -w -t 30 stop; then
      echo "PostgreSQL reageerde niet op de afsluiting; immediate shutdown aangevraagd." >&2
      gosu postgres pg_ctl -D "$PGDATA" -m immediate -w -t 8 stop || true
    fi
  fi
}
trap shutdown EXIT
trap 'exit 0' TERM INT

: "${POSTGRES_DB:=mcop}"
: "${POSTGRES_USER:=mcop}"
: "${PGDATA:=/var/lib/postgresql/18/docker}"
: "${MCOP_WORKER_ID:=worker-01}"
: "${MCOP_WORKER_IMAGE_DIGEST:=appliance-local}"
: "${MCOP_WORKER_HEARTBEAT_FILE:=/run/mcop/worker-heartbeat/heartbeat.json}"
: "${MCOP_WORKER_HEARTBEAT_MAX_AGE_SECONDS:=60}"

if [[ ! "$MCOP_WORKER_IMAGE_DIGEST" =~ ^sha256:[0-9a-f]{64}$ ]]; then
  echo "MCOP_WORKER_IMAGE_DIGEST moet de exacte sha256-image-ID van de appliance bevatten." >&2
  exit 1
fi
if [[ "${MCOP_PROFILE:-mock}" != "mock" ]]; then
  public_origin="${MCOP_PUBLIC_ORIGIN:-}"
  case "$public_origin" in
    https://*) ;;
    *)
      echo "Live appliance vereist MCOP_PUBLIC_ORIGIN als één exacte HTTPS-origin." >&2
      exit 1
      ;;
  esac
  public_authority="${public_origin#https://}"
  case "$public_authority" in
    ""|*/*|*\?*|*\#*|*@*|*[[:space:]]*)
      echo "Live appliance vereist MCOP_PUBLIC_ORIGIN zonder pad, query, fragment, userinfo of witruimte." >&2
      exit 1
      ;;
  esac
  trusted_proxy_value="${MCOP_TRUSTED_PROXY_IPS:-}"
  trusted_proxy_list=",${trusted_proxy_value//[[:space:]]/},"
  if [[ "$trusted_proxy_list" != *,127.0.0.1,* ]]; then
    echo "De appliance vereist 127.0.0.1 in MCOP_TRUSTED_PROXY_IPS voor de interne web-BFF/API-grens." >&2
    exit 1
  fi
fi

export POSTGRES_DB POSTGRES_USER PGDATA MCOP_WORKER_ID MCOP_WORKER_IMAGE_DIGEST
export MCOP_WORKER_HEARTBEAT_FILE MCOP_WORKER_HEARTBEAT_MAX_AGE_SECONDS
mkdir -p "$PGDATA" /run/mcop /run/mcop/worker-heartbeat /run/postgresql \
  /run/mcop-owner-ingress \
  /tmp/mcop-api /tmp/mcop-worker /tmp/mcop-web \
  /opt/mcop/api/data/exports /opt/mcop/api/data/keys
chmod 0711 /run/mcop
chmod 0700 /run/mcop-owner-ingress
chown 10001:10001 /run/mcop/worker-heartbeat
chmod 0700 /run/mcop/worker-heartbeat
rm -f "$MCOP_WORKER_HEARTBEAT_FILE"

ensure_tree_owner() {
  local path="$1"
  local owner="$2"
  local expected
  expected="$(id -u "${owner%%:*}"):$(id -g "${owner##*:}")"
  if [[ "$(stat -c '%u:%g' "$path")" != "$expected" ]]; then
    chown -R "$owner" "$path"
  fi
}

ensure_tree_owner /var/lib/postgresql postgres:postgres
ensure_tree_owner /run/postgresql postgres:postgres
ensure_tree_owner /opt/mcop/api/data/exports mcop-api:mcop-api
ensure_tree_owner /opt/mcop/api/data/keys mcop-api:mcop-api
ensure_tree_owner /tmp/mcop-api mcop-api:mcop-api
ensure_tree_owner /tmp/mcop-worker mcop-worker:mcop-worker
ensure_tree_owner /tmp/mcop-web mcop-web:mcop-web

api_secret_dir=/run/mcop/api-secrets
api_control_dir=/run/mcop/api-control
worker_secret_dir=/run/mcop/worker-secrets
postgres_secret_dir=/run/mcop/postgres-secrets
mkdir -p "$api_secret_dir" "$api_control_dir" "$worker_secret_dir" "$postgres_secret_dir"
chown 1654:1654 "$api_secret_dir"
chown 0:1654 "$api_control_dir"
chown 10001:10001 "$worker_secret_dir"
chown 999:999 "$postgres_secret_dir"
chmod 0700 "$api_secret_dir" "$worker_secret_dir" "$postgres_secret_dir"
chmod 0750 "$api_control_dir"

while IFS= read -r -d '' mounted_secret; do
  secret_owner="$(stat -c '%u' "$mounted_secret")"
  secret_mode="$(stat -c '%a' "$mounted_secret")"
  if [[ "$secret_mode" != "400" ]]; then
    echo "Secretbron $mounted_secret moet 0400 zijn; gevonden uid=$secret_owner mode=$secret_mode." >&2
    exit 1
  fi
done < <(find /run/secrets -mindepth 1 -maxdepth 1 -type f -print0)

postgres_secret_source="${POSTGRES_PASSWORD_FILE:-${MCOP_POSTGRES_PASSWORD_FILE:-}}"
if [[ -z "$postgres_secret_source" || ! -f "$postgres_secret_source" ]]; then
  echo "PostgreSQL-secretbron ontbreekt." >&2
  exit 1
fi
install -m 0400 -o 999 -g 999 "$postgres_secret_source" "$postgres_secret_dir/postgres_password"
POSTGRES_PASSWORD_FILE="$postgres_secret_dir/postgres_password"
export POSTGRES_PASSWORD_FILE

worker_secret_source="${MCOP_WORKER_SECRET_FILE:-}"
if [[ -n "$worker_secret_source" && -f "$worker_secret_source" ]]; then
  install -m 0400 -o 10001 -g 10001 "$worker_secret_source" "$worker_secret_dir/worker_hmac"
fi

mirror_api_secret() {
  local variable_name="$1"
  local secret_name="$2"
  local source_path="${!variable_name:-}"
  [[ -n "$source_path" && -f "$source_path" ]] || return 0
  local target_path="$api_secret_dir/$secret_name"
  install -m 0400 -o 1654 -g 1654 "$source_path" "$target_path"
  printf -v "$variable_name" '%s' "$target_path"
  export "$variable_name"
}

mirror_api_secret MCOP_POSTGRES_PASSWORD_FILE postgres_password
mirror_api_secret MCOP_WORKER_SECRET_FILE worker_hmac
mirror_api_secret MCOP_DATA_PROTECTION_KEY_FILE data_encryption_key
mirror_api_secret MCOP_BOOTSTRAP_TOKEN_FILE bootstrap_token
mirror_api_secret MCOP_PLATFORM_OIDC_CLIENT_SECRET_FILE platform_oidc_client_secret
mirror_api_secret MCOP_GRAPH_PROVIDER_CLIENT_SECRET_FILE graph_provider_client_secret
mirror_api_secret MCOP_EXCHANGE_PROVIDER_CLIENT_SECRET_FILE exchange_provider_client_secret
mirror_api_secret MCOP_AZURE_PROVIDER_CLIENT_SECRET_FILE azure_provider_client_secret

# Live-writeautorisatie is geen gewoon startupsecret. De owner moet een
# vrijgave tijdens runtime onmiddellijk kunnen intrekken zonder dat een
# gecompromitteerd childproces het bestand kan vervangen. Alleen deze root-
# watcher mag daarom een atomische, group-readable kopie in de root-owned
# controldirectory publiceren. Een ontbrekende, lege, te grote of onveilig
# gemodificeerde bron verwijdert de runtimekopie meteen: de API valt dan
# fail-closed terug op controlstatus missing/invalid.
live_write_control_source="${MCOP_LIVE_WRITE_CONTROL_FILE:-}"
live_write_control_target="$api_control_dir/live_write_control"
: "${MCOP_LIVE_WRITE_CONTROL_REFRESH_SECONDS:=1}"
case "$MCOP_LIVE_WRITE_CONTROL_REFRESH_SECONDS" in
  ''|*[!0-9]*)
    echo "MCOP_LIVE_WRITE_CONTROL_REFRESH_SECONDS moet een geheel getal van 1 tot en met 30 zijn." >&2
    exit 1
    ;;
esac
if (( MCOP_LIVE_WRITE_CONTROL_REFRESH_SECONDS < 1 || MCOP_LIVE_WRITE_CONTROL_REFRESH_SECONDS > 30 )); then
  echo "MCOP_LIVE_WRITE_CONTROL_REFRESH_SECONDS moet tussen 1 en 30 liggen." >&2
  exit 1
fi

refresh_live_write_control() {
  local candidate="$api_control_dir/.live_write_control.$$"
  local source_mode source_size

  if [[ -z "$live_write_control_source" || ! -f "$live_write_control_source" || -L "$live_write_control_source" ]]; then
    rm -f -- "$candidate" "$live_write_control_target"
    return 0
  fi
  if ! source_mode="$(stat -c '%a' "$live_write_control_source" 2>/dev/null)" \
    || ! source_size="$(stat -c '%s' "$live_write_control_source" 2>/dev/null)" \
    || [[ "$source_mode" != "400" ]] \
    || [[ ! "$source_size" =~ ^[0-9]+$ ]] \
    || (( source_size < 1 || source_size > 262144 )); then
    rm -f -- "$candidate" "$live_write_control_target"
    return 0
  fi

  if ! install -m 0440 -o 0 -g 1654 "$live_write_control_source" "$candidate"; then
    rm -f -- "$candidate" "$live_write_control_target"
    return 0
  fi
  if [[ -f "$live_write_control_target" ]] && cmp --silent "$candidate" "$live_write_control_target"; then
    rm -f -- "$candidate"
  else
    mv -f -- "$candidate" "$live_write_control_target"
  fi
}

if [[ -n "$live_write_control_source" ]]; then
  MCOP_LIVE_WRITE_CONTROL_FILE="$live_write_control_target"
  export MCOP_LIVE_WRITE_CONTROL_FILE MCOP_LIVE_WRITE_CONTROL_REFRESH_SECONDS
  refresh_live_write_control
  (
    while true; do
      refresh_live_write_control
      sleep "$MCOP_LIVE_WRITE_CONTROL_REFRESH_SECONDS"
    done
  ) &
  live_write_control_pid=$!
  echo "$live_write_control_pid" > /run/mcop/live-write-control.pid
fi

# De oorspronkelijke bind-/Compose-secretbronnen zijn uitsluitend een root
# ingress-grens. Childprocessen krijgen alleen hun eigen 0400-kopie en mogen de
# voorspelbare bronpaden zelfs niet kunnen traverseren.
chmod 0700 /run/secrets

docker-entrypoint.sh postgres \
  -c listen_addresses=127.0.0.1 \
  -c "shared_buffers=${MCOP_POSTGRES_SHARED_BUFFERS:-256MB}" &
postgres_pid=$!

last_postgres_pid=""
stable_postgres_checks=0
for _ in $(seq 1 60); do
  if pg_isready --host 127.0.0.1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" >/dev/null 2>&1; then
    candidate_pid="$(head -n 1 "$PGDATA/postmaster.pid")"
    if [[ "$candidate_pid" == "$last_postgres_pid" ]] && kill -0 "$candidate_pid" 2>/dev/null; then
      stable_postgres_checks=$((stable_postgres_checks + 1))
      if [[ "$stable_postgres_checks" -ge 2 ]]; then
        postgres_pid="$candidate_pid"
        break
      fi
    else
      last_postgres_pid="$candidate_pid"
      stable_postgres_checks=0
    fi
  fi
  sleep 1
done
pg_isready --host 127.0.0.1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" >/dev/null
kill -0 "$postgres_pid" 2>/dev/null || { echo "PostgreSQL stopte tijdens startup." >&2; exit 1; }

gosu 1654:1654 env \
  HOME=/tmp/mcop-api \
  DOTNET_GCHeapHardLimit="${MCOP_API_GC_HEAP_HARD_LIMIT:-0x80000000}" \
  MCOP_MIGRATION_ONLY=true \
  dotnet /opt/mcop/api/Mcop.Api.dll

gosu 1654:1654 env \
  HOME=/tmp/mcop-api \
  DOTNET_GCHeapHardLimit="${MCOP_API_GC_HEAP_HARD_LIMIT:-0x80000000}" \
  dotnet /opt/mcop/api/Mcop.Api.dll &
api_pid=$!
echo "$api_pid" > /run/mcop/api.pid
for _ in $(seq 1 60); do
  if curl --fail --silent http://127.0.0.1:8080/health/live >/dev/null; then
    break
  fi
  kill -0 "$api_pid" 2>/dev/null || { echo "MCOP API stopte tijdens startup." >&2; exit 1; }
  sleep 1
done
curl --fail --silent http://127.0.0.1:8080/health/live >/dev/null

gosu 10001:10001 env \
  HOME=/tmp/mcop-worker \
  XDG_DATA_HOME=/tmp/mcop-worker/.local/share \
  DOTNET_GCHeapHardLimit="${MCOP_WORKER_GC_HEAP_HARD_LIMIT:-0x40000000}" \
  MCOP_WORKER_SECRET_FILE="$worker_secret_dir/worker_hmac" \
  pwsh -NoLogo -NoProfile -File /opt/mcop/worker/apps/worker-powershell/Run-Worker.ps1 &
worker_pid=$!
echo "$worker_pid" > /run/mcop/worker.pid

for _ in $(seq 1 60); do
  if curl --fail --silent http://127.0.0.1:8080/health/ready >/dev/null; then
    break
  fi
  kill -0 "$api_pid" 2>/dev/null || { echo "MCOP API stopte vóór volledige platformreadiness." >&2; exit 1; }
  kill -0 "$worker_pid" 2>/dev/null || { echo "MCOP worker stopte vóór volledige platformreadiness." >&2; exit 1; }
  sleep 1
done
curl --fail --silent http://127.0.0.1:8080/health/ready >/dev/null

cd /opt/mcop/web
gosu 1000:1000 env HOME=/tmp/mcop-web node apps/web/server.js &
web_pid=$!
echo "$web_pid" > /run/mcop/web.pid

required_processes=("$postgres_pid" "$api_pid" "$worker_pid" "$web_pid")
if [[ -n "$live_write_control_pid" ]]; then
  required_processes+=("$live_write_control_pid")
fi
status=0
stopped_pid=""
# A service may have exited while the API or worker readiness loop was running.
for pid in "${required_processes[@]}"; do
  if ! kill -0 "$pid" 2>/dev/null; then
    stopped_pid="$pid"
    wait "$pid" || status=$?
    break
  fi
done
if [[ -z "$stopped_pid" ]]; then
  wait -n -p stopped_pid "${required_processes[@]}" || status=$?
fi
case "${stopped_pid:-unknown}" in
  "$postgres_pid") service=postgres ;;
  "$api_pid") service=api ;;
  "$worker_pid") service=worker ;;
  "$web_pid") service=web ;;
  "$live_write_control_pid") service=live-write-control ;;
  *) service=unknown ;;
esac
echo "Vereist MCOP-proces gestopt: service=$service pid=${stopped_pid:-unknown} status=$status. Appliance sluit af." >&2
exit 1
