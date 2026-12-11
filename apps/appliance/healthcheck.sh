#!/usr/bin/env bash
set -euo pipefail

pg_isready --host 127.0.0.1 --username "${POSTGRES_USER:-mcop}" --dbname "${POSTGRES_DB:-mcop}" >/dev/null
curl --fail --silent http://127.0.0.1:8080/health/ready >/dev/null

public_origin="${MCOP_PUBLIC_ORIGIN:-}"
case "$public_origin" in
  http://*|https://*) ;;
  *) echo "MCOP_PUBLIC_ORIGIN is geen ondersteunde HTTP(S)-origin." >&2; exit 1 ;;
esac
public_scheme="${public_origin%%://*}"
public_authority="${public_origin#*://}"
public_authority="${public_authority%/}"
case "$public_authority" in
  ""|*/*|*\?*|*\#*|*@*)
    echo "MCOP_PUBLIC_ORIGIN moet één exacte origin zonder pad, query, fragment of userinfo zijn." >&2
    exit 1
    ;;
esac

web_body="$(mktemp /tmp/mcop-web-health.XXXXXX)"
trap 'rm -f "$web_body"' EXIT
web_status="$(curl --silent --show-error --max-time 3 \
  --header "Host: $public_authority" \
  --header "X-Forwarded-Proto: $public_scheme" \
  --output "$web_body" \
  --write-out '%{http_code}' \
  http://127.0.0.1:3000/)"
test "$web_status" = "200"
grep --fixed-strings --quiet '<html lang="nl"' "$web_body"
api_status="$(curl --silent --show-error --max-time 3 \
  --header "Host: $public_authority" \
  --header "X-Forwarded-Proto: $public_scheme" \
  --output /dev/null \
  --write-out '%{http_code}' \
  http://127.0.0.1:8080/api/v1/setup/status)"
test "$api_status" = "200"
for name in api worker web; do
  pid="$(cat "/run/mcop/$name.pid")"
  kill -0 "$pid"
done

heartbeat_file="${MCOP_WORKER_HEARTBEAT_FILE:-/run/mcop/worker-heartbeat/heartbeat.json}"
heartbeat_max_age="${MCOP_WORKER_HEARTBEAT_MAX_AGE_SECONDS:-60}"
[[ "$heartbeat_max_age" =~ ^[1-9][0-9]*$ ]]
test -s "$heartbeat_file"
heartbeat_age=$(($(date +%s) - $(stat -c '%Y' "$heartbeat_file")))
test "$heartbeat_age" -ge 0
test "$heartbeat_age" -le "$heartbeat_max_age"
