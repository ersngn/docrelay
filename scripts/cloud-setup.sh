#!/usr/bin/env bash
# Paste into the Claude Code cloud environment setup script; review first.
# No repository-specific credentials or service startup here.
#
# .NET SDK provisioning follows global.json, the only place the SDK version is pinned:
# - an installed SDK is accepted only if it satisfies sdk.version and sdk.rollForward;
# - otherwise the exact global.json version is installed from Microsoft into $HOME/.dotnet;
# - the script fails with a clear message if no compatible SDK can be provided.
# global.json is located through DOCRELAY_GLOBAL_JSON (set it in this script if needed: the cloud environment's variables
# are not set while the setup script runs), else the first of the git top level, $CLAUDE_PROJECT_DIR and the working
# directory that holds DocRelay.slnx, else a bounded search for the one DocRelay clone under $HOME, /home, /workspace,
# /root (override with DOCRELAY_SEARCH_ROOTS). No match or several matches fail clearly.
set -euo pipefail
for tool in git python3 node npm; do command -v "$tool" >/dev/null || { echo "Missing $tool; provision it in the cloud environment" >&2; exit 1; }; done

# Prints the path of DocRelay's global.json; exits non-zero with a message when it cannot be determined.
locate_global_json() {
  local top dir roots
  if [ -n "${DOCRELAY_GLOBAL_JSON:-}" ]; then
    [ -f "$DOCRELAY_GLOBAL_JSON" ] || { echo "Cannot find global.json at DOCRELAY_GLOBAL_JSON ($DOCRELAY_GLOBAL_JSON)" >&2; return 1; }
    echo "$DOCRELAY_GLOBAL_JSON"; return 0
  fi
  top="$(git rev-parse --show-toplevel 2>/dev/null || true)"
  for dir in "$top" "${CLAUDE_PROJECT_DIR:-}" "$PWD"; do
    if [ -n "$dir" ] && [ -f "$dir/global.json" ] && [ -f "$dir/DocRelay.slnx" ]; then echo "$dir/global.json"; return 0; fi
  done
  read -r -a roots <<< "${DOCRELAY_SEARCH_ROOTS:-$HOME /home /workspace /root}"
  python3 -I - "${roots[@]}" <<'PY'
import os, sys
found = set()
for root in sys.argv[1:]:
    if not os.path.isdir(root):
        continue
    base = root.rstrip(os.sep).count(os.sep)
    for current, dirs, files in os.walk(root):
        dirs[:] = sorted(d for d in dirs if not d.startswith(".") and d != "node_modules")
        if "DocRelay.slnx" in files and "global.json" in files:
            found.add(os.path.realpath(os.path.join(current, "global.json")))
            dirs[:] = []
        if current.count(os.sep) - base >= 4:
            dirs[:] = []
if len(found) == 1:
    print(found.pop())
elif not found:
    sys.exit("Cannot find the DocRelay clone (global.json next to DocRelay.slnx); set DOCRELAY_GLOBAL_JSON in this script")
else:
    sys.exit("Several DocRelay clones found (" + ", ".join(sorted(found)) + "); set DOCRELAY_GLOBAL_JSON in this script")
PY
}

global_json="$(locate_global_json)"

# Prints "<version> <rollForward>" from global.json; fails on a missing version or an unsupported rollForward.
read_sdk_requirement() {
  python3 -I - "$1" <<'PY'
import json, re, sys
sdk = json.load(open(sys.argv[1], encoding="utf-8")).get("sdk", {})
version, roll = sdk.get("version", ""), sdk.get("rollForward", "latestPatch")
if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]{3}", version):
    sys.exit(f"global.json sdk.version must be a release SDK version such as 10.0.405, got {version!r}")
if roll not in ("disable", "patch", "latestPatch"):
    sys.exit(f"global.json sdk.rollForward {roll!r} is not supported by cloud-setup.sh (disable, patch, latestPatch)")
print(version, roll)
PY
}

# Reads `dotnet --list-sdks` output on stdin; prints the highest SDK that satisfies the requirement, or nothing.
# patch / latestPatch: same major.minor and feature band, patch >= required. disable: exact version only.
compatible_sdk() {
  python3 -I -c '
import re, sys
want, roll = sys.argv[1], sys.argv[2]
def key(v):
    m = re.fullmatch(r"([0-9]+)\.([0-9]+)\.([0-9])([0-9]{2})", v)
    return tuple(map(int, m.groups())) if m else None
w = key(want); best = None
for line in sys.stdin:
    v = line.split(" ", 1)[0].strip(); k = key(v)
    if k is None: continue
    ok = v == want if roll == "disable" else (k[:3] == w[:3] and k[3] >= w[3])
    if ok and (best is None or k > key(best)): best = v
if best: print(best)
' "$1" "$2"
}

# Prints "<dotnet> <sdk>" for the first dotnet (PATH, then $HOME/.dotnet) that has a compatible SDK.
find_dotnet() {
  local candidate sdk
  for candidate in "$(command -v dotnet 2>/dev/null || true)" "$HOME/.dotnet/dotnet"; do
    { [ -n "$candidate" ] && [ -x "$candidate" ]; } || continue
    sdk="$("$candidate" --list-sdks 2>/dev/null | compatible_sdk "$sdk_version" "$sdk_roll" || true)"
    if [ -n "$sdk" ]; then echo "$candidate $sdk"; return 0; fi
  done
  return 1
}

requirement="$(read_sdk_requirement "$global_json")"
sdk_version="${requirement% *}"; sdk_roll="${requirement#* }"
echo "$global_json requires .NET SDK $sdk_version (rollForward: $sdk_roll)"

if ! found="$(find_dotnet)"; then
  echo "No compatible .NET SDK installed; provisioning $sdk_version from Microsoft into \$HOME/.dotnet"
  tmp="$(mktemp)"; trap 'rm -f "$tmp"' EXIT
  if ! curl --fail --location --proto '=https' --proto-redir '=https' --tlsv1.2 --silent --show-error \
       https://dot.net/v1/dotnet-install.sh -o "$tmp" \
     || ! bash "$tmp" --version "$sdk_version" --install-dir "$HOME/.dotnet"; then
    echo "Installing .NET SDK $sdk_version failed; the global.json requirement cannot be satisfied" >&2
    exit 1
  fi
  found="$(find_dotnet)" || { echo ".NET SDK $sdk_version is still not available after installation" >&2; exit 1; }
fi
dotnet_exe="${found% *}"
dotnet_root="$(dirname "$(python3 -I -c 'import os, sys; print(os.path.realpath(sys.argv[1]))' "$dotnet_exe")")"
echo "Using .NET SDK ${found#* } from $dotnet_root"
# global.json selects the SDK only; framework-dependent apphosts take the runtime from DOTNET_ROOT or the global
# install location. Point both at the provisioned root so hosts and tests use its patched runtime.
echo "If not already set in the session: export DOTNET_ROOT=\"$dotnet_root\" PATH=\"$dotnet_root:\$PATH\""
"$dotnet_exe" --list-runtimes
node --version; npm --version; python3 --version
if command -v docker >/dev/null && docker info >/dev/null 2>&1; then
  docker compose version || echo 'Docker compose unavailable; fix before integration tests'
else
  echo 'Docker daemon unavailable here: run integration tests in verified CI/local runner; do not bypass.'
fi
