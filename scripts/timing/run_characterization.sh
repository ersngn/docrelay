#!/usr/bin/env bash
# I01-T03 HTTP timing characterization (ADR-015 A4.13; I02 adds sign-in, A8.4). Local and disposable only:
#  - a new PostgreSQL container (the test suite's image) on a free loopback port, removed on exit;
#  - the repository's role bootstrap and the Migrator, with per-run passwords in password files;
#  - N API processes (Release build, Kestrel on loopback) and optionally the portal (production build) in front;
#  - the characterization client (tests/DocRelay.TimingCharacterization), then teardown.
# Synthetic accounts only; nothing leaves the machine. Never point it at a shared or production database.
#
# Usage: scripts/timing/run_characterization.sh <work-dir> <label> [--apis N] [--gateway] [--samples n] [--warmup n]
#        [--limits relaxed|approved] [--rotate-client-address] [--enforcement] [--operation registration|signin]
# --operation signin (I02): the four sign-in classes (unknown address, pending account, wrong password, success) instead
# of registration and resend.
# --enforcement: approved limits; every operation limit + 5 times per synthetic client across the API processes; the
# shared quota must admit exactly the limit per client (written to <label>.csv.truth).
# Output: <work-dir>/<label>.csv (one row per request) and the process logs under <work-dir>/logs.
set -euo pipefail

work="${1:?work directory}"; label="${2:?label}"; shift 2
apis=1; gateway=0; samples=1000; warmup=200; limits=relaxed; rotate=""; enforcement=""; operation=registration
while [ $# -gt 0 ]; do
  case "$1" in
    --apis) apis="$2"; shift 2 ;;
    --gateway) gateway=1; shift ;;
    --samples) samples="$2"; shift 2 ;;
    --warmup) warmup="$2"; shift 2 ;;
    --limits) limits="$2"; shift 2 ;;
    --rotate-client-address) rotate="--rotate-client-address"; shift ;;
    --enforcement) enforcement="--enforcement"; limits=approved; shift ;;
    --operation) operation="$2"; shift 2 ;;
    *) echo "unknown option $1" >&2; exit 2 ;;
  esac
done

repo="$(cd "$(dirname "$0")/../.." && pwd)"
mkdir -p "$work/logs"
umask 077
run="$(openssl rand -hex 4)"
container="docrelay-timing-$run"
free_port() { python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()'; }
pgport="$(free_port)"
pids=()

cleanup() {
  for pid in "${pids[@]:-}"; do kill "$pid" 2>/dev/null || true; done
  docker rm -f "$container" > /dev/null 2>&1 || true
  rm -rf "$work/secrets-$run"
}
trap cleanup EXIT

secrets="$work/secrets-$run"
mkdir -p "$secrets/outbound-keys" "$secrets/api-keys"
adminpw="$(openssl rand -hex 24)"
printf 'POSTGRES_USER=docrelay_admin\nPOSTGRES_DB=docrelay\nPOSTGRES_PASSWORD=%s\n' "$adminpw" > "$secrets/postgres.env"
printf '127.0.0.1:%s:docrelay:docrelay_admin:%s\n' "$pgport" "$adminpw" > "$secrets/admin.pgpass"
: > "$secrets/app.pgpass"
docker run -d --name "$container" --env-file "$secrets/postgres.env" -p "127.0.0.1:$pgport:5432" postgres:17.8-alpine > /dev/null
rm "$secrets/postgres.env"
for _ in $(seq 1 60); do
  docker exec "$container" pg_isready -h 127.0.0.1 -U docrelay_admin -d docrelay > /dev/null 2>&1 && break
  sleep 1
done
sleep 2
settings=""
for role in migrator app scheduler control mailer; do
  value="$(openssl rand -hex 24)"
  settings+="SET docrelay.${role}_password = '${value}';"$'\n'
  printf '127.0.0.1:%s:docrelay:docrelay_%s:%s\n' "$pgport" "$role" "$value" >> "$secrets/app.pgpass"
done
{ printf '%s' "$settings"; cat "$repo/infra/db/bootstrap-roles.sql"; } \
  | docker exec -i "$container" psql -q -v ON_ERROR_STOP=1 -U docrelay_admin -d docrelay -f - > /dev/null

# The API's configuration (as the CI identity-e2e job, but with the approved 60 s resend cooldown). Every setting that
# differs from a production configuration is written to <label>.settings next to the results.
export Identity__VerificationTokens__ActiveKeyVersion=1
Identity__VerificationTokens__Keys__1="$(openssl rand -base64 32)"; export Identity__VerificationTokens__Keys__1
export Identity__OutboundProtection__KeyDirectory="$secrets/outbound-keys"
# I02 (ADR-015 A8.5): the API key ring (antiforgery, session cookie). Every API process of a run shares this directory;
# the first one generates the key before the others start (they are started one at a time below).
export Api__DataProtection__KeyDirectory="$secrets/api-keys"
export Identity__Consent__TermsVersion=synthetic-terms-1
export Identity__Consent__MarketingVersion=synthetic-marketing-1
export Api__ForwardedHeaders__KnownProxies__0=127.0.0.1
export ConnectionStrings__DocRelayMigrator="Host=127.0.0.1;Port=$pgport;Database=docrelay;Username=docrelay_migrator"
export ConnectionStrings__DocRelayControl="Host=127.0.0.1;Port=$pgport;Database=docrelay;Username=docrelay_control"
export ConnectionStrings__DocRelayRuntime="Host=127.0.0.1;Port=$pgport;Database=docrelay;Username=docrelay_app"
export Logging__LogLevel__Default=Warning
if [ "$limits" = relaxed ]; then
  for op in Register VerifyEmail ResendVerification GetBusinessCsrf SignIn SignInAccount SignInAccountClient GetSignInState; do
    export "Identity__RateLimits__${op}__PermitLimit=1000000"
  done
fi

cat > "$work/$label.settings" <<SETTINGS
label=$label
commit=$(git -C "$repo" rev-parse --short HEAD) (worktree dirty: $(git -C "$repo" status --porcelain | grep -c . || true) paths)
api_processes=$apis
portal_gateway=$gateway
rate_limits=$limits (relaxed = PermitLimit 1000000 for every Identity operation; approved = D7 values)
client_address=$( [ -n "$rotate" ] && echo "rotated synthetic X-Forwarded-For per request" || echo "one loopback client" )
transport=loopback HTTP/1.1 keep-alive; X-Forwarded-Proto https from the trusted loopback proxy (no TLS, no edge)
database=postgres:17.8-alpine in Docker Desktop (local volume), one container
log_level=Warning for every category (production log levels are not decided)
issuance=approved defaults (24 h lifetime, 60 s cooldown, 3 per 15 min)
samples=$samples per class after $warmup warm-up blocks
operation=$operation
SETTINGS

PGPASSFILE="$secrets/app.pgpass" dotnet "$repo/src/Hosts/DocRelay.Migrator/bin/Release/net10.0/DocRelay.Migrator.dll" > "$work/logs/$label-migrator.log" 2>&1

portalport="$(free_port)"
origin="http://127.0.0.1:$portalport"
export Api__Csrf__AllowedOrigins__0="$origin"
# Free ports only, and every listener must be the process this run started (another local API, such as a manual-test
# instance, must never receive these requests).
expect_listener() {
  for _ in $(seq 1 60); do curl -fsS "http://127.0.0.1:$1$3" > /dev/null 2>&1 && break; sleep 1; done
  local listener; listener="$(lsof -ti "tcp:$1" -sTCP:LISTEN 2>/dev/null | head -1)"
  if [ "$listener" != "$2" ] && [ "$(ps -o ppid= -p "${listener:-0}" 2>/dev/null | tr -d ' ')" != "$2" ]; then
    echo "port $1 is not served by the process this run started; refusing to run" >&2; exit 2
  fi
}
targets=()
apiports=()
# One generating instance per deployment (ADR-015 A8.5): key generation is off by default, so the first API process opts
# in explicitly and creates the key (its first antiforgery token does); only then do the others start, without the
# opt-in.
for i in $(seq 1 "$apis"); do
  port="$(free_port)"
  generate=true; [ "$i" = 1 ] || generate=false
  (cd "$repo/src/Hosts/DocRelay.Api/bin/Release/net10.0" && PGPASSFILE="$secrets/app.pgpass" ASPNETCORE_URLS="http://127.0.0.1:$port" \
    Api__DataProtection__GenerateKeys="$generate" exec dotnet DocRelay.Api.dll) > "$work/logs/$label-api-$i.log" 2>&1 &
  pids+=("$!")
  apiports+=("$port")
  targets+=(--target "api$i=http://127.0.0.1:$port")
  expect_listener "$port" "${pids[$((i - 1))]}" /health/live
  if [ "$i" = 1 ]; then
    curl -fsS -H "X-Forwarded-Proto: https" "http://127.0.0.1:$port/api/v1/auth/csrf" > /dev/null
    ls "$secrets/api-keys"/key-*.xml > /dev/null
  fi
done

if [ "$gateway" = 1 ]; then
  (cd "$repo/apps/portal" && DOCRELAY_API_ORIGIN="http://127.0.0.1:${apiports[0]}" DOCRELAY_TERMS_VERSION=synthetic-terms-1 \
    exec node ./node_modules/next/dist/bin/next start --port "$portalport" --hostname 127.0.0.1) > "$work/logs/$label-portal.log" 2>&1 &
  pids+=("$!")
  expect_listener "$portalport" "${pids[${#pids[@]}-1]}" /en
  targets=(--target "gateway=$origin")
fi

PGPASSFILE="$secrets/admin.pgpass" DOCRELAY_E2E_THROWAWAY_DATABASE=yes \
  ConnectionStrings__DocRelayE2EAdmin="Host=127.0.0.1;Port=$pgport;Database=docrelay;Username=docrelay_admin" \
  dotnet "$repo/tests/DocRelay.TimingCharacterization/bin/Release/net10.0/DocRelay.TimingCharacterization.dll" \
  "${targets[@]}" --origin "$origin" --samples "$samples" --warmup "$warmup" --out "$work/$label.csv" --label "$label" $rotate $enforcement \
  --operation "$operation"
