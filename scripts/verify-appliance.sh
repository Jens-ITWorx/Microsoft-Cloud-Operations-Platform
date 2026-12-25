#!/usr/bin/env bash
set -euo pipefail

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repository_root"

project="${MCOP_APPLIANCE_VERIFY_PROJECT:-mcop-appliance-verify}"
[[ "$project" =~ ^mcop-[a-z0-9-]+$ ]] || { echo "Ongeldige appliance-testprojectnaam." >&2; exit 1; }
api_image="${MCOP_APPLIANCE_API_IMAGE:-mcop-m1-verify-api}"
worker_image="${MCOP_APPLIANCE_WORKER_IMAGE:-mcop-m1-verify-worker-powershell}"
web_image="${MCOP_APPLIANCE_WEB_IMAGE:-${project}-web}"
appliance_image="${MCOP_APPLIANCE_IMAGE_UNDER_TEST:-${project}:candidate}"
trivy_image="${MCOP_TRIVY_IMAGE:-aquasec/trivy:0.72.0@sha256:cffe3f5161a47a6823fbd23d985795b3ed72a4c806da4c4df16266c02accdd6f}"
trivy_cache_volume="${project}-trivy-cache"
temporary_root="$(mktemp -d "/tmp/${project}.XXXXXX")"
appdata="$temporary_root/appdata"
secrets="$temporary_root/secrets"
backup="$temporary_root/backup"
web_port="${MCOP_APPLIANCE_VERIFY_PORT:-}"

if [[ -z "$web_port" ]]; then
  web_port="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()')"
fi
[[ "$web_port" =~ ^[0-9]+$ ]] || { echo "Ongeldige appliance-testpoort." >&2; exit 1; }

export MCOP_APPLIANCE_IMAGE="$appliance_image"
export MCOP_APPDATA_PATH="$appdata"
export MCOP_SECRETS_PATH="$secrets"
export MCOP_WEB_BIND_IP=127.0.0.1
export MCOP_WEB_PORT="$web_port"
export MCOP_PUBLIC_ORIGIN="http://localhost:$web_port"
export MCOP_ALLOWED_HOSTS="localhost,127.0.0.1"
export MCOP_TRUSTED_PROXY_IPS=127.0.0.1
export MCOP_APPLIANCE_MEMORY_LIMIT="${MCOP_APPLIANCE_MEMORY_LIMIT:-6g}"
export MCOP_ENABLE_DEMO=true
export MCOP_DEMO_SCALE=4
export MCOP_PLATFORM_OIDC_TENANT_ID=11111111-1111-4111-8111-111111111111
export MCOP_PLATFORM_OIDC_CLIENT_ID=22222222-2222-4222-8222-222222222222
export MCOP_PLATFORM_OIDC_CLIENT_SECRET_FILE=/run/secrets/platform_oidc_client_secret
export MCOP_PLATFORM_OIDC_INITIAL_OPERATOR_EMAIL=
export MCOP_PLATFORM_OIDC_INITIAL_OPERATOR_DISPLAY_NAME=
export MCOP_GRAPH_PROVIDER_CLIENT_ID=33333333-3333-4333-8333-333333333333
export MCOP_GRAPH_TENANT_ID=11111111-1111-4111-8111-111111111111
export MCOP_GRAPH_PROVIDER_CLIENT_SECRET_FILE=/run/secrets/graph_provider_client_secret
export MCOP_EXCHANGE_PROVIDER_CLIENT_ID=44444444-4444-4444-8444-444444444444
export MCOP_EXCHANGE_TENANT_ID=11111111-1111-4111-8111-111111111111
export MCOP_EXCHANGE_PROVIDER_CLIENT_SECRET_FILE=/run/secrets/exchange_provider_client_secret
export MCOP_AZURE_PROVIDER_CLIENT_ID=55555555-5555-4555-8555-555555555555
export MCOP_AZURE_TENANT_ID=11111111-1111-4111-8111-111111111111
export MCOP_AZURE_PROVIDER_CLIENT_SECRET_FILE=/run/secrets/azure_provider_client_secret

public_origin_parts() {
  local origin="$1"
  case "$origin" in
    http://*|https://*) ;;
    *) echo "Ongeldige appliance-testorigin: $origin" >&2; return 1 ;;
  esac
  MCOP_VERIFY_PUBLIC_SCHEME="${origin%%://*}"
  MCOP_VERIFY_PUBLIC_AUTHORITY="${origin#*://}"
  MCOP_VERIFY_PUBLIC_AUTHORITY="${MCOP_VERIFY_PUBLIC_AUTHORITY%/}"
  case "$MCOP_VERIFY_PUBLIC_AUTHORITY" in
    ""|*/*|*\?*|*\#*|*@*)
      echo "Appliance-testorigin moet één exacte origin zijn." >&2
      return 1
      ;;
  esac
}

assert_internal_web_ready() {
  local target_container="$1"
  public_origin_parts "$MCOP_PUBLIC_ORIGIN"
  local status body
  status="$(docker exec "$target_container" curl --silent --show-error --max-time 3 \
    --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
    --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
    --output /dev/null \
    --write-out '%{http_code}' \
    http://127.0.0.1:3000/)"
  test "$status" = "200"
  body="$(docker exec "$target_container" curl --silent --show-error --max-time 3 \
    --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
    --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
    http://127.0.0.1:3000/)"
  grep --fixed-strings --quiet '<html lang="nl"' <<<"$body"
}

assert_published_web_ready() {
  public_origin_parts "$MCOP_PUBLIC_ORIGIN"
  local status body
  status="$(curl --silent --show-error --max-time 3 \
    --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
    --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
    --output /dev/null \
    --write-out '%{http_code}' \
    "http://127.0.0.1:${web_port}/")"
  test "$status" = "200"
  body="$(curl --silent --show-error --max-time 3 \
    --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
    --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
    "http://127.0.0.1:${web_port}/")"
  grep --fixed-strings --quiet '<html lang="nl"' <<<"$body"
}

compose=(
  docker compose
  --project-name "$project"
  --file deploy/appliance/compose.yaml
  --file deploy/appliance/compose.verify.yaml
)

clear_with_root_helper() {
  local target="$1"
  case "$target" in
    "$temporary_root"|"$temporary_root"/*) ;;
    *) echo "Weiger onverwacht root-cleanuppad: $target" >&2; return 1 ;;
  esac
  if docker image inspect "$appliance_image" >/dev/null 2>&1; then
    docker run --rm \
      --user 0:0 \
      --network none \
      --read-only \
      --mount "type=bind,src=$target,dst=/target" \
      --entrypoint /usr/bin/find \
      "$appliance_image" \
      /target -mindepth 1 -delete
  else
    find "$target" -mindepth 1 -delete
  fi
}

cleanup() {
  "${compose[@]}" down --volumes --remove-orphans >/dev/null 2>&1 || true
  docker rm --force "${project}-invalid-digest" >/dev/null 2>&1 || true
  docker rm --force "${project}-invalid-proxy" >/dev/null 2>&1 || true
  docker rm --force "${project}-invalid-origin" >/dev/null 2>&1 || true
  case "$temporary_root" in
    /tmp/mcop-appliance-verify.*|/tmp/${project}.*)
      clear_with_root_helper "$temporary_root" >/dev/null 2>&1 || true
      rmdir -- "$temporary_root" >/dev/null 2>&1 || true
      ;;
    *) echo "Weiger onverwacht appliance-cleanuppad: $temporary_root" >&2 ;;
  esac
}
trap cleanup EXIT

mkdir -p "$appdata/postgres" "$appdata/exports" "$appdata/keys" "$secrets"
chmod 0700 "$temporary_root" "$secrets"
openssl rand -hex 32 > "$secrets/postgres-password"
openssl rand -hex 32 > "$secrets/worker-hmac"
openssl rand -hex 32 > "$secrets/data-encryption-key"
openssl rand -hex 32 > "$secrets/bootstrap-token"
openssl rand -hex 32 > "$secrets/platform-oidc-client-secret"
openssl rand -hex 32 > "$secrets/graph-provider-client-secret"
openssl rand -hex 32 > "$secrets/exchange-provider-client-secret"
openssl rand -hex 32 > "$secrets/azure-provider-client-secret"
cp deploy/pilot/pilot-control.example.json "$secrets/live-write-control.json"
chmod 0400 "$secrets"/*

for component_image in "$api_image" "$worker_image"; do
  docker image inspect "$component_image" >/dev/null
done

web_build_arguments=(
  --file apps/web/Dockerfile
  --build-arg MCOP_API_PROXY_TARGET=http://127.0.0.1:8080
  --tag "$web_image"
)
if [[ -n "${MCOP_DOCKER_GATEWAY:-}" ]]; then
  web_build_arguments+=(
    --network host
    --build-arg "HTTPS_PROXY=http://${MCOP_DOCKER_GATEWAY}:4873"
    --build-arg "https_proxy=http://${MCOP_DOCKER_GATEWAY}:4873"
  )
fi
docker build "${web_build_arguments[@]}" .

build_commit="$(git rev-parse HEAD 2>/dev/null || printf 'release-artifact')"
build_time="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
product_version="$(python3 -c 'import json; print(json.load(open("eng/release.json", encoding="utf-8"))["productVersion"])')"
docker build \
  --file apps/appliance/Dockerfile \
  --build-arg "MCOP_API_IMAGE=$api_image" \
  --build-arg "MCOP_WEB_IMAGE=$web_image" \
  --build-arg "MCOP_WORKER_IMAGE=$worker_image" \
  --build-arg "MCOP_PRODUCT_VERSION=$product_version" \
  --build-arg "MCOP_BUILD_COMMIT=$build_commit" \
  --build-arg "MCOP_BUILD_TIME=$build_time" \
  --tag "$appliance_image" \
  .

appliance_image_id="$(docker image inspect "$appliance_image" --format '{{.Id}}')"
[[ "$appliance_image_id" =~ ^sha256:[0-9a-f]{64}$ ]] || {
  echo "De gebouwde appliance heeft geen geldige immutable image-ID." >&2
  exit 1
}
export MCOP_WORKER_IMAGE_DIGEST="$appliance_image_id"
test "$(docker image inspect "$appliance_image" --format '{{index .Config.Labels "org.opencontainers.image.version"}}')" = "$product_version"
test "$(docker image inspect "$appliance_image" --format '{{index .Config.Labels "org.opencontainers.image.revision"}}')" = "$build_commit"

invalid_digest_container="${project}-invalid-digest"
docker create \
  --name "$invalid_digest_container" \
  --env MCOP_PROFILE=live \
  --env MCOP_WORKER_IMAGE_DIGEST=appliance-local \
  "$appliance_image" >/dev/null
docker start --attach "$invalid_digest_container" >"$temporary_root/invalid-digest.log" 2>&1 || true
test "$(docker inspect "$invalid_digest_container" --format '{{.State.ExitCode}}')" != "0"
grep --fixed-strings --quiet \
  'MCOP_WORKER_IMAGE_DIGEST moet de exacte sha256-image-ID van de appliance bevatten.' \
  "$temporary_root/invalid-digest.log"
docker rm "$invalid_digest_container" >/dev/null

invalid_proxy_container="${project}-invalid-proxy"
docker create \
  --name "$invalid_proxy_container" \
  --env MCOP_PROFILE=live \
  --env "MCOP_WORKER_IMAGE_DIGEST=$appliance_image_id" \
  --env MCOP_PUBLIC_ORIGIN=https://mcop.example.test \
  --env MCOP_TRUSTED_PROXY_IPS=192.0.2.10 \
  "$appliance_image" >/dev/null
docker start --attach "$invalid_proxy_container" >"$temporary_root/invalid-proxy.log" 2>&1 || true
test "$(docker inspect "$invalid_proxy_container" --format '{{.State.ExitCode}}')" != "0"
grep --fixed-strings --quiet \
  'De appliance vereist 127.0.0.1 in MCOP_TRUSTED_PROXY_IPS voor de interne web-BFF/API-grens.' \
  "$temporary_root/invalid-proxy.log"
docker rm "$invalid_proxy_container" >/dev/null

invalid_origin_container="${project}-invalid-origin"
docker create \
  --name "$invalid_origin_container" \
  --env MCOP_PROFILE=live \
  --env "MCOP_WORKER_IMAGE_DIGEST=$appliance_image_id" \
  --env MCOP_PUBLIC_ORIGIN=http://mcop.example.test \
  --env MCOP_TRUSTED_PROXY_IPS=127.0.0.1 \
  "$appliance_image" >/dev/null
docker start --attach "$invalid_origin_container" >"$temporary_root/invalid-origin.log" 2>&1 || true
test "$(docker inspect "$invalid_origin_container" --format '{{.State.ExitCode}}')" != "0"
grep --fixed-strings --quiet \
  'Live appliance vereist MCOP_PUBLIC_ORIGIN als één exacte HTTPS-origin.' \
  "$temporary_root/invalid-origin.log"
docker rm "$invalid_origin_container" >/dev/null

test "$("${compose[@]}" config --services | wc -l | tr -d ' ')" = "1"
test "$("${compose[@]}" config --services)" = "mcop"
"${compose[@]}" config --quiet
"${compose[@]}" up --detach --wait --wait-timeout 300

container_id="$("${compose[@]}" ps --quiet mcop)"
test -n "$container_id"
test "$(docker ps --quiet --filter "label=com.docker.compose.project=$project" | wc -l | tr -d ' ')" = "1"
test "$(docker inspect "$container_id" --format '{{.State.Health.Status}}')" = "healthy"
test "$(docker inspect "$container_id" --format '{{.HostConfig.ReadonlyRootfs}}')" = "true"
docker inspect "$container_id" | python3 -c '
import json, sys
container = json.load(sys.stdin)[0]
host = container["HostConfig"]
config = container["Config"]
assert host["Init"] is True
assert host["Memory"] == 6 * 1024**3
assert host["NanoCpus"] == 4_000_000_000
assert host["PidsLimit"] == 768
assert host["ShmSize"] == 256 * 1024**2
assert config["StopTimeout"] == 60
assert host["RestartPolicy"]["Name"] == "unless-stopped"
assert host["CapDrop"] == ["ALL"]
# Compose can return Linux capability names with the CAP_ prefix.
cap_add = {capability.removeprefix("CAP_") for capability in host["CapAdd"]}
assert cap_add == {"CHOWN", "DAC_OVERRIDE", "FOWNER", "KILL", "SETGID", "SETUID"}, cap_add
assert any(option.startswith("no-new-privileges") for option in host["SecurityOpt"])
tmpfs = host["Tmpfs"]
assert set(tmpfs) == {"/tmp", "/run", "/opt/mcop/web/apps/web/.next/cache"}
for path in ("/tmp", "/run"):
    options = set(tmpfs[path].split(","))
    # Docker uses a read-write tmpfs when no access mode is specified.
    assert "ro" not in options and {"noexec", "nosuid", "nodev"}.issubset(options), (path, options)
'
test "$(docker inspect "$container_id" --format '{{range $port, $bindings := .NetworkSettings.Ports}}{{if $bindings}}{{$port}} {{end}}{{end}}')" = "3000/tcp "
test "$(docker inspect "$container_id" --format '{{index .Config.Labels "net.unraid.docker.webui"}}')" = "https://mcop.itworx.tech"
test "$(docker inspect "$container_id" --format '{{index .Config.Labels "net.unraid.docker.icon"}}')" = "https://mcop.itworx.tech/icon.png"
test "$(docker inspect "$container_id" --format '{{range .Config.Env}}{{println .}}{{end}}' | sed -n 's/^MCOP_WORKER_IMAGE_DIGEST=//p')" = "$appliance_image_id"
test "$(docker inspect "$container_id" --format '{{range .Config.Env}}{{println .}}{{end}}' | sed -n 's/^MCOP_ENABLE_DEMO=//p')" = "true"
test "$(docker inspect "$container_id" --format '{{range .Config.Env}}{{println .}}{{end}}' | sed -n 's/^MCOP_DEMO_SCALE=//p')" = "4"

for process in api worker web; do
  pid="$(docker exec "$container_id" cat "/run/mcop/${process}.pid")"
  case "$process" in
    api) expected_uid=1654; expected_home=/tmp/mcop-api ;;
    worker) expected_uid=10001; expected_home=/tmp/mcop-worker ;;
    web) expected_uid=1000; expected_home=/tmp/mcop-web ;;
  esac
  test "$(docker exec "$container_id" awk '/^Uid:/{print $2}' "/proc/${pid}/status")" = "$expected_uid"
  # The root supervisor intentionally lacks CAP_SYS_PTRACE across service UIDs.
  test "$(docker exec --user "$expected_uid:$expected_uid" "$container_id" \
    sh -ec "tr '\\000' '\\n' < /proc/${pid}/environ | sed -n 's/^HOME=//p'")" = "$expected_home"
done
worker_pid="$(docker exec "$container_id" cat /run/mcop/worker.pid)"
test "$(docker exec --user 10001:10001 "$container_id" \
  sh -ec "tr '\\000' '\\n' < /proc/${worker_pid}/environ | sed -n 's/^XDG_DATA_HOME=//p'")" = '/tmp/mcop-worker/.local/share'
docker exec --user 10001:10001 \
  --env HOME=/tmp/mcop-worker \
  --env XDG_DATA_HOME=/tmp/mcop-worker/.local/share \
  "$container_id" pwsh -NoLogo -NoProfile -Command \
  '$ErrorActionPreference = "Stop"
   $module = Import-Module -Name ExchangeOnlineManagement -RequiredVersion 3.11.1 -PassThru
   $path = Join-Path $module.ModuleBase "netCore"
   $deps = Get-Content "$path/Microsoft.Exchange.Management.ExoPowershellGalleryModule.deps.json" -Raw | ConvertFrom-Json -AsHashtable
   foreach ($name in "Microsoft.Bcl.Cryptography","System.Formats.Asn1","System.IO.Pipelines","System.Text.Encodings.Web","System.Text.Json") {
     $file = [Diagnostics.FileVersionInfo]::GetVersionInfo("$path/$name.dll")
     if ($file.ProductVersion.Split("+")[0] -ne "10.0.16" -or !$deps.libraries.Contains("$name/10.0.16")) {
       throw "Unexpected Exchange dependency version for $name"
     }
   }'
postgres_pid="$(docker exec "$container_id" head -n 1 /var/lib/postgresql/18/docker/postmaster.pid)"
test "$(docker exec "$container_id" awk '/^Uid:/{print $2}' "/proc/${postgres_pid}/status")" = "999"

test "$(docker exec "$container_id" stat -c '%U:%G %a' /run/secrets)" = "root:root 700"
docker exec "$container_id" sh -c '
  for source_secret in /run/secrets/*; do
    test "$(stat -c "%a" "$source_secret")" = "400"
  done
'
source_secret_names='postgres_password worker_hmac data_encryption_key bootstrap_token platform_oidc_client_secret graph_provider_client_secret exchange_provider_client_secret azure_provider_client_secret'
api_secret_names='postgres_password worker_hmac data_encryption_key bootstrap_token platform_oidc_client_secret graph_provider_client_secret exchange_provider_client_secret azure_provider_client_secret'
for runtime_uid in 1000:1000 10001:10001 1654:1654 999:999; do
  docker exec --user "$runtime_uid" "$container_id" sh -c "
    for secret_name in $source_secret_names; do
      ! test -r \"/run/secrets/\$secret_name\"
    done
  "
done
test "$(docker exec "$container_id" stat -c '%u:%g %a' /run/mcop-owner-ingress)" = "0:0 700"
docker exec "$container_id" test -r /run/mcop-owner-ingress/source/live-write-control.json
for runtime_uid in 1000:1000 10001:10001 1654:1654 999:999; do
  docker exec --user "$runtime_uid" "$container_id" sh -c '
    ! test -r /run/mcop-owner-ingress/source/live-write-control.json
  '
done
docker exec --user 1000:1000 "$container_id" sh -c "
  for secret_name in $api_secret_names; do ! test -r \"/run/mcop/api-secrets/\$secret_name\"; done
  ! test -r /run/mcop/api-control/live_write_control
  ! test -r /run/mcop/worker-secrets/worker_hmac
  ! test -r /run/mcop/postgres-secrets/postgres_password
"
docker exec --user 10001:10001 "$container_id" sh -c "
  for secret_name in $api_secret_names; do ! test -r \"/run/mcop/api-secrets/\$secret_name\"; done
  ! test -r /run/mcop/api-control/live_write_control
  test -r /run/mcop/worker-secrets/worker_hmac
  ! test -r /run/mcop/postgres-secrets/postgres_password
"
docker exec --user 1654:1654 "$container_id" sh -c "
  for secret_name in $api_secret_names; do test -r \"/run/mcop/api-secrets/\$secret_name\"; done
  test -r /run/mcop/api-control/live_write_control
  ! test -w /run/mcop/api-control/live_write_control
  ! rm -f /run/mcop/api-control/live_write_control 2>/dev/null
  ! test -r /run/mcop/worker-secrets/worker_hmac
  ! test -r /run/mcop/postgres-secrets/postgres_password
"
docker exec --user 999:999 "$container_id" sh -c "
  for secret_name in $api_secret_names; do ! test -r \"/run/mcop/api-secrets/\$secret_name\"; done
  ! test -r /run/mcop/api-control/live_write_control
  ! test -r /run/mcop/worker-secrets/worker_hmac
  test -r /run/mcop/postgres-secrets/postgres_password
"
test "$(docker exec "$container_id" stat -c '%u:%g %a' /run/mcop/api-control)" = "0:1654 750"
test "$(docker exec "$container_id" stat -c '%u:%g %a' /run/mcop/api-control/live_write_control)" = "0:1654 440"

# Ownerwijzigingen worden zonder restart zichtbaar. Ook een gebruikelijke
# temp+rename-update en het verwijderen van de directory-entry worden gevolgd,
# zodat een eerder approved bestand nooit via een inode-gepinde filemount stale
# kan blijven doorwerken.
demo_cookie_jar="$temporary_root/demo.cookies"
public_origin_parts "$MCOP_PUBLIC_ORIGIN"
# Mock authentication gives the caller an ambient session, so its POST still
# uses the same CSRF bootstrap as the web client.
mock_csrf="$(curl --fail-with-body --silent --show-error \
  --dump-header - --output /dev/null \
  --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
  --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
  "$MCOP_PUBLIC_ORIGIN/api/v1/session" |
  awk 'tolower($1) == "x-csrf-token:" {sub(/\r$/, "", $2); print $2}')"
test -n "$mock_csrf"
curl --fail-with-body --silent --show-error \
  --request POST \
  --cookie-jar "$demo_cookie_jar" \
  --header "Origin: $MCOP_PUBLIC_ORIGIN" \
  --header "X-CSRF-Token: $mock_csrf" \
  --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
  --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
  "$MCOP_PUBLIC_ORIGIN/api/v1/auth/demo/login" >/dev/null

assert_control_status() {
  local expected_status="$1"
  curl --fail-with-body --silent --show-error \
    --cookie "$demo_cookie_jar" \
    --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
    --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
    "$MCOP_PUBLIC_ORIGIN/api/v1/write-readiness" \
    | python3 -c '
import json, sys
payload = json.load(sys.stdin)
expected = sys.argv[1]
assert payload["controlStatus"] == expected, payload
assert payload["status"] == "blocked", payload
' "$expected_status"
}

original_control_hash="$(docker exec "$container_id" sha256sum /run/mcop/api-control/live_write_control | awk '{print $1}')"
control_replacement="$secrets/.live-write-control.json.next"
cp "$secrets/live-write-control.json" "$control_replacement"
printf '\n ' >> "$control_replacement"
chmod 0400 "$control_replacement"
mv -f "$control_replacement" "$secrets/live-write-control.json"
updated_control_hash="$(sha256sum "$secrets/live-write-control.json" | awk '{print $1}')"
test "$updated_control_hash" != "$original_control_hash"
for _ in $(seq 1 20); do
  runtime_control_hash="$(docker exec "$container_id" sha256sum /run/mcop/api-control/live_write_control 2>/dev/null | awk '{print $1}' || true)"
  [[ "$runtime_control_hash" == "$updated_control_hash" ]] && break
  sleep 0.25
done
test "$(docker exec "$container_id" sha256sum /run/mcop/api-control/live_write_control | awk '{print $1}')" = "$updated_control_hash"
assert_control_status template

cp "$secrets/live-write-control.json" "$secrets/.live-write-control.json.valid"
printf '%s' '{invalid-json' > "$control_replacement"
chmod 0400 "$control_replacement"
mv -f "$control_replacement" "$secrets/live-write-control.json"
invalid_control_hash="$(sha256sum "$secrets/live-write-control.json" | awk '{print $1}')"
for _ in $(seq 1 20); do
  runtime_control_hash="$(docker exec "$container_id" sha256sum /run/mcop/api-control/live_write_control 2>/dev/null | awk '{print $1}' || true)"
  [[ "$runtime_control_hash" == "$invalid_control_hash" ]] && break
  sleep 0.25
done
test "$(docker exec "$container_id" sha256sum /run/mcop/api-control/live_write_control | awk '{print $1}')" = "$invalid_control_hash"
assert_control_status invalid

mv "$secrets/live-write-control.json" "$secrets/live-write-control.json.revoked"
for _ in $(seq 1 20); do
  if ! docker exec "$container_id" test -e /run/mcop/api-control/live_write_control; then
    break
  fi
  sleep 0.25
done
! docker exec "$container_id" test -e /run/mcop/api-control/live_write_control
assert_control_status missing

cp "$secrets/.live-write-control.json.valid" "$control_replacement"
chmod 0444 "$control_replacement"
mv -f "$control_replacement" "$secrets/live-write-control.json"
sleep 1.25
! docker exec "$container_id" test -e /run/mcop/api-control/live_write_control
assert_control_status missing

cp "$secrets/.live-write-control.json.valid" "$control_replacement"
chmod 0400 "$control_replacement"
mv -f "$control_replacement" "$secrets/live-write-control.json"
for _ in $(seq 1 20); do
  if docker exec "$container_id" test -r /run/mcop/api-control/live_write_control; then
    break
  fi
  sleep 0.25
done
test "$(docker exec "$container_id" sha256sum /run/mcop/api-control/live_write_control | awk '{print $1}')" = "$updated_control_hash"
assert_control_status template

latest_migration="$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align --command 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" DESC LIMIT 1;')"
test -n "$latest_migration"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align --command 'SELECT COUNT(*) > 0 FROM operations.worker_instances;')" = "t"
docker exec "$container_id" curl --fail --silent http://127.0.0.1:8080/health/live >/dev/null
docker exec "$container_id" curl --fail --silent http://127.0.0.1:8080/health/ready >/dev/null
docker exec "$container_id" /usr/bin/bash -c '
  heartbeat_file="${MCOP_WORKER_HEARTBEAT_FILE:-/run/mcop/worker-heartbeat/heartbeat.json}"
  max_age="${MCOP_WORKER_HEARTBEAT_MAX_AGE_SECONDS:-60}"
  test -s "$heartbeat_file"
  age=$(($(date +%s) - $(stat -c "%Y" "$heartbeat_file")))
  test "$age" -ge 0
  test "$age" -le "$max_age"
'
docker exec "$container_id" /usr/local/bin/mcop-healthcheck
assert_internal_web_ready "$container_id"
assert_published_web_ready
public_origin_parts "$MCOP_PUBLIC_ORIGIN"
curl --fail-with-body --silent --show-error \
  --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
  --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
  "http://127.0.0.1:${web_port}/api/v1/setup/status" >/dev/null

docker exec "$container_id" psql --username=mcop --dbname=mcop --set ON_ERROR_STOP=1 \
  --command 'CREATE TABLE public.appliance_restart_probe (id integer PRIMARY KEY, value text NOT NULL);' \
  --command "INSERT INTO public.appliance_restart_probe VALUES (1, 'persisted');"
docker exec "$container_id" /usr/bin/bash -c "printf '%s' 'appliance-export-v1' > /opt/mcop/api/data/exports/appliance-restart-probe.txt"
restart_count_before="$(docker inspect "$container_id" --format '{{.RestartCount}}')"
live_write_control_pid="$(docker exec "$container_id" cat /run/mcop/live-write-control.pid)"
# A stopped service cannot handle TERM. Recovery must still finish and retain the database.
web_pid="$(docker exec "$container_id" cat /run/mcop/web.pid)"
docker exec "$container_id" kill -STOP "$web_pid"
docker exec "$container_id" kill -TERM "$live_write_control_pid"
for _ in $(seq 1 120); do
  restart_count_after="$(docker inspect "$container_id" --format '{{.RestartCount}}')"
  health_after="$(docker inspect "$container_id" --format '{{if .State.Health}}{{.State.Health.Status}}{{end}}')"
  if (( restart_count_after > restart_count_before )) && [[ "$health_after" == "healthy" ]]; then
    break
  fi
  sleep 1
done
test "$(docker inspect "$container_id" --format '{{.RestartCount}}')" -gt "$restart_count_before"
test "$(docker inspect "$container_id" --format '{{.State.Health.Status}}')" = "healthy"
docker logs "$container_id" > "$temporary_root/restart.log" 2>&1
grep --fixed-strings --quiet "service=live-write-control pid=$live_write_control_pid" "$temporary_root/restart.log"
grep --fixed-strings --quiet "afsluittermijn verstreken voor serviceproces $web_pid" "$temporary_root/restart.log"
container_id="$("${compose[@]}" ps --quiet mcop)"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align --command 'SELECT value FROM public.appliance_restart_probe WHERE id = 1;')" = "persisted"
test "$(docker exec "$container_id" cat /opt/mcop/api/data/exports/appliance-restart-probe.txt)" = "appliance-export-v1"
docker exec "$container_id" curl --fail --silent http://127.0.0.1:8080/health/ready >/dev/null
docker exec "$container_id" test -s /run/mcop/worker-heartbeat/heartbeat.json

# The restore drill revokes sessions and switches the tenant to read-only.
if [[ "${MCOP_SKIP_BROWSER:-0}" != "1" ]]; then
  MCOP_WEB_URL="$MCOP_PUBLIC_ORIGIN" \
  MCOP_ENABLE_DEMO=true \
  pnpm --filter @mcop/browser-tests exec playwright test \
    --config playwright.config.ts \
    demo-readonly.spec.ts \
    visual-system.spec.ts
fi

bash scripts/backup-platform.sh \
  --output "$backup" \
  --project "$project" \
  --compose-file deploy/appliance/compose.yaml \
  --compose-file deploy/appliance/compose.verify.yaml
container_id="$("${compose[@]}" ps --quiet mcop)"
docker exec "$container_id" psql --username=mcop --dbname=mcop --set ON_ERROR_STOP=1 \
  --command "UPDATE public.appliance_restart_probe SET value = 'mutated' WHERE id = 1;"
docker exec "$container_id" rm -f /opt/mcop/api/data/exports/appliance-restart-probe.txt
bash scripts/restore-platform.sh \
  --input "$backup" \
  --confirm RESTORE \
  --project "$project" \
  --compose-file deploy/appliance/compose.yaml \
  --compose-file deploy/appliance/compose.verify.yaml
container_id="$("${compose[@]}" ps --quiet mcop)"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align --command 'SELECT value FROM public.appliance_restart_probe WHERE id = 1;')" = "persisted"
test "$(docker exec "$container_id" cat /opt/mcop/api/data/exports/appliance-restart-probe.txt)" = "appliance-export-v1"

# Production-shaped origin proof: an unqualified localhost probe now receives
# only the canonical 308 and must therefore never count as web readiness. The
# container is recreated with an HTTPS public origin; its healthcheck must
# still prove a canonical 200 response containing the stable document marker.
export MCOP_PUBLIC_ORIGIN="https://primary.mcop.example.test"
export MCOP_ALLOWED_HOSTS="primary.mcop.example.test,alias.mcop.example.test"
export MCOP_APPLIANCE_VERIFY_PROFILE=live
export MCOP_APPLIANCE_VERIFY_ALLOW_MOCK_AUTH=false
export MCOP_APPLIANCE_VERIFY_AUTO_BOOTSTRAP_MOCK=false
export MCOP_APPLIANCE_VERIFY_REQUIRE_BOOTSTRAP_TOKEN=true
"${compose[@]}" up --detach --force-recreate --wait --wait-timeout 300
container_id="$("${compose[@]}" ps --quiet mcop)"
test "$(docker inspect "$container_id" --format '{{.State.Health.Status}}')" = "healthy"
naive_web_status="$(docker exec "$container_id" curl --silent --show-error --max-time 3 \
  --output /dev/null --write-out '%{http_code}' http://127.0.0.1:3000/)"
test "$naive_web_status" = "308"
docker exec "$container_id" /usr/local/bin/mcop-healthcheck
assert_internal_web_ready "$container_id"
curl --fail-with-body --silent --show-error \
  --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
  --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
  "http://127.0.0.1:${web_port}/api/v1/setup/status" >/dev/null

# Exacte verse live-distributieproef: de verplichte maar nog lege OIDC-secretfile
# is géén gedeeltelijke OIDC-configuratie. De enterprise-gastdemo werkt al
# read-only, terwijl first-run notBootstrapped blijft en een afzonderlijke echte
# bootstraptenant kan aanmaken.
"${compose[@]}" down --volumes --remove-orphans
case "$appdata" in
  "$temporary_root"/appdata) clear_with_root_helper "$appdata" ;;
  *) echo "Weiger onverwacht appdata-cleanuppad: $appdata" >&2; exit 1 ;;
esac
mkdir -p "$appdata/postgres" "$appdata/exports" "$appdata/keys"
chmod 0600 "$secrets/platform-oidc-client-secret"
: > "$secrets/platform-oidc-client-secret"
chmod 0400 "$secrets/platform-oidc-client-secret"
export MCOP_PLATFORM_OIDC_TENANT_ID=
export MCOP_PLATFORM_OIDC_CLIENT_ID=
"${compose[@]}" up --detach --wait --wait-timeout 300
container_id="$("${compose[@]}" ps --quiet mcop)"
test "$(docker inspect "$container_id" --format '{{range .Config.Env}}{{println .}}{{end}}' | sed -n 's/^MCOP_PROFILE=//p')" = "live"
test ! -s "$secrets/platform-oidc-client-secret"
docker exec "$container_id" test ! -s /run/mcop/api-secrets/platform_oidc_client_secret

fresh_status_file="$temporary_root/fresh-live-status.json"
curl --fail-with-body --silent --show-error \
  --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
  --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
  "http://127.0.0.1:${web_port}/api/v1/setup/status" > "$fresh_status_file"
python3 -c '
import json, sys
payload = json.load(open(sys.argv[1], encoding="utf-8"))
assert payload["state"] == "notBootstrapped", payload
assert payload["nextStep"] == "bootstrap-admin", payload
assert payload["demoAvailable"] is True, payload
assert payload["platformOidcConfigured"] is False, payload
' "$fresh_status_file"

fresh_demo_headers="$temporary_root/fresh-demo.headers"
curl --fail-with-body --silent --show-error \
  --request POST \
  --dump-header "$fresh_demo_headers" \
  --header "Origin: $MCOP_PUBLIC_ORIGIN" \
  --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
  --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
  "http://127.0.0.1:${web_port}/api/v1/auth/demo/login" >/dev/null
# The loopback socket stands in for the private hop behind the TLS ingress.
# Check the Secure cookie and forward the fixture cookie on that private hop.
fresh_demo_cookie="$(python3 - "$fresh_demo_headers" <<'PY'
import sys
from pathlib import Path

headers = Path(sys.argv[1]).read_text(encoding="utf-8").splitlines()
for header in headers:
    if header.lower().startswith("set-cookie: __host-mcop-session="):
        cookie, *attributes = header.split(":", 1)[1].strip().split(";")
        flags = {attribute.strip().lower() for attribute in attributes}
        assert {"secure", "httponly", "path=/"}.issubset(flags)
        assert not any(flag.startswith("domain=") for flag in flags)
        print(cookie)
        break
else:
    raise SystemExit("Secure demosessiecookie ontbreekt.")
PY
)"
fresh_demo_session="$temporary_root/fresh-demo-session.json"
curl --fail-with-body --silent --show-error \
  --cookie "$fresh_demo_cookie" \
  --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
  --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
  "http://127.0.0.1:${web_port}/api/v1/session" > "$fresh_demo_session"
python3 -c '
import json, sys
payload = json.load(open(sys.argv[1], encoding="utf-8"))
assert payload["demo"] is True, payload
assert payload["context"]["mode"] == "read-only", payload
' "$fresh_demo_session"
fresh_demo_users="$temporary_root/fresh-demo-users.json"
curl --fail-with-body --silent --show-error \
  --cookie "$fresh_demo_cookie" \
  --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
  --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
  "http://127.0.0.1:${web_port}/api/v1/users?pageSize=1" > "$fresh_demo_users"
python3 -c '
import json, sys
payload = json.load(open(sys.argv[1], encoding="utf-8"))
assert payload["page"]["count"] >= 480, payload
' "$fresh_demo_users"

bootstrap_token="$(tr -d '\r\n' < "$secrets/bootstrap-token")"
fresh_bootstrap_response="$temporary_root/fresh-bootstrap.json"
# Throwaway administrator for this verification run; meets the setup password policy.
fresh_admin_password="Rv-$(openssl rand -hex 16)-Q7"
curl --fail-with-body --silent --show-error \
  --request POST \
  --header "Content-Type: application/json" \
  --header "Origin: $MCOP_PUBLIC_ORIGIN" \
  --header "X-MCOP-Bootstrap-Token: $bootstrap_token" \
  --header "Host: $MCOP_VERIFY_PUBLIC_AUTHORITY" \
  --header "X-Forwarded-Proto: $MCOP_VERIFY_PUBLIC_SCHEME" \
  --data '{"displayName":"Appliance Release Administrator","email":"release.admin@example.test","password":"'"$fresh_admin_password"'","bootstrapToken":null}' \
  "http://127.0.0.1:${web_port}/api/v1/setup/bootstrap-admin" > "$fresh_bootstrap_response"
python3 -c '
import json, sys
payload = json.load(open(sys.argv[1], encoding="utf-8"))
assert payload["demo"] is False, payload
assert payload["context"]["mode"] == "read-only", payload
assert payload["context"]["externalTenantId"].startswith("setup-pending-"), payload
assert "Platform Administrator" in payload["roles"], payload
' "$fresh_bootstrap_response"
test "$(docker exec "$container_id" psql --username=mcop --dbname=mcop --tuples-only --no-align --command 'SELECT "State" FROM platform.setup_state LIMIT 1;')" = "adminCreated"

docker run --rm \
  -v /var/run/docker.sock:/var/run/docker.sock \
  -v "$trivy_cache_volume:/root/.cache/trivy" \
  "$trivy_image" image \
    --db-repository ghcr.io/aquasecurity/trivy-db:2 \
    --severity HIGH,CRITICAL \
    --ignore-unfixed \
    --exit-code 1 \
    "$appliance_image"

echo "Single-container appliancegate voltooid: één service, één container, één hostpoort, migratie, worker, restart, backup/restore en final-image scan."
