#!/usr/bin/env bash
# Paste into the Claude Code cloud environment setup script; review first.
# No repository-specific credentials or service startup here.
set -euo pipefail
for tool in git python3 node npm; do command -v "$tool" >/dev/null || { echo "Missing $tool; provision it in the cloud environment" >&2; exit 1; }; done
if ! command -v dotnet >/dev/null || ! dotnet --list-sdks | grep -q '^10\.'; then
  echo 'Provisioning .NET 10 SDK from Microsoft (SDK pin will be set by F01)'
  tmp="$(mktemp)"; trap 'rm -f "$tmp"' EXIT
  curl --fail --location --silent --show-error https://dot.net/v1/dotnet-install.sh -o "$tmp"
  bash "$tmp" --channel 10.0 --install-dir "$HOME/.dotnet"
  # F01 must ensure exact global.json version is available. Session PATH may not inherit this shell.
  echo 'If dotnet is not on PATH in the session: export PATH="$HOME/.dotnet:$PATH"'
  "$HOME/.dotnet/dotnet" --list-sdks
else
  dotnet --list-sdks
fi
node --version; npm --version; python3 --version
if command -v docker >/dev/null && docker info >/dev/null 2>&1; then
  docker compose version || echo 'Docker compose unavailable; fix before integration tests'
else
  echo 'Docker daemon unavailable here: run integration tests in verified CI/local runner; do not bypass.'
fi
