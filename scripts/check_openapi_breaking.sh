#!/usr/bin/env bash
# Fail on breaking changes to docs/api/openapi.yaml versus a base revision (ADR-014 §5).
#
#   scripts/check_openapi_breaking.sh [BASE_REF]      # default: origin/main
#   scripts/check_openapi_breaking.sh --binary-into DIR   # only print the path of a verified oasdiff in DIR
#
# The unfiltered comparison is always printed first. An owner-approved compatibility exception
# (docs/api/compatibility-exceptions/*.json, scripts/openapi_compat_exceptions.py) applies only when the SHA-256 of the
# base spec and of the candidate spec both equal the approved comparison; it then passes exactly its listed ERR changes
# to oasdiff --err-ignore, and every other ERR change still fails. Warnings are never ignored.
# Test overrides (used by scripts/openapi_exception_controls.py): OPENAPI_BASE_FILE, OPENAPI_CANDIDATE,
# OPENAPI_EXCEPTIONS_DIR.
# Exit 2 (never a pass) when the base is not a commit, or is the candidate commit itself with an unmodified spec.
#
# oasdiff (Apache-2.0) is downloaded from its GitHub release at a pinned version, verified against the
# SHA-256 below and cached outside the repository. It is never committed or installed system-wide. The cached archive is
# re-verified on every run and extracted into a fresh directory, so a modified cache is never executed.
set -euo pipefail

OASDIFF_VERSION="1.41.0"

root="$(git rev-parse --show-toplevel)"
spec="docs/api/openapi.yaml"

case "$(uname -s)-$(uname -m)" in
  Linux-x86_64) platform="linux_amd64"; sha256="96365453163118e6503eb71742643d9ee67f91aedbaadd1a1ce9c6213e3b71c7" ;;
  Darwin-*) platform="darwin_all"; sha256="0452671a98a290ab7c5e49b274fdc77b34c5cdb595b4305cfdb64ae011f7f1ee" ;;
  *) echo "Unsupported platform $(uname -s)-$(uname -m); add a pinned checksum first." >&2; exit 2 ;;
esac

sha256_of() { (command -v sha256sum >/dev/null && sha256sum "$1" || shasum -a 256 "$1") | cut -d' ' -f1; }

# Verified oasdiff extracted into $1: the cached archive is checked against the pinned SHA-256 on every use.
verified_oasdiff() {
  local cache archive
  cache="${OASDIFF_CACHE:-${RUNNER_TEMP:-${TMPDIR:-/tmp}}/oasdiff-${OASDIFF_VERSION}}"
  archive="${cache}/oasdiff_${OASDIFF_VERSION}_${platform}.tar.gz"
  mkdir -p "${cache}"
  if [[ ! -f "${archive}" || "$(sha256_of "${archive}")" != "${sha256}" ]]; then
    rm -f "${archive}"
    curl --fail --silent --show-error --location --proto '=https' --tlsv1.2 \
      --output "${archive}" \
      "https://github.com/oasdiff/oasdiff/releases/download/v${OASDIFF_VERSION}/oasdiff_${OASDIFF_VERSION}_${platform}.tar.gz"
    if [[ "$(sha256_of "${archive}")" != "${sha256}" ]]; then
      echo "oasdiff checksum mismatch for ${platform}" >&2
      rm -f "${archive}"
      exit 2
    fi
  fi
  tar -xzf "${archive}" -C "$1" oasdiff
  echo "$1/oasdiff"
}

if [[ "${1:-}" == "--binary-into" ]]; then
  verified_oasdiff "${2:?directory required}"
  exit 0
fi
base_ref="${1:-origin/main}"

workdir="$(mktemp -d)"
trap 'rm -rf "${workdir}"' EXIT

candidate="${OPENAPI_CANDIDATE:-${root}/${spec}}"
exceptions="${OPENAPI_EXCEPTIONS_DIR:-${root}/docs/api/compatibility-exceptions}"
# The base is resolved before oasdiff is fetched, so an unusable base fails fast and never reads as a comparison.
if [[ -n "${OPENAPI_BASE_FILE:-}" ]]; then
  cp "${OPENAPI_BASE_FILE}" "${workdir}/base.yaml"
  base_ref="${OPENAPI_BASE_FILE}"
elif ! git -C "${root}" rev-parse --quiet --verify "${base_ref}^{commit}" >/dev/null; then
  echo "Base ${base_ref} is not a commit in this checkout; refusing to skip the comparison." >&2
  exit 2
elif [[ -z "${OPENAPI_CANDIDATE:-}" \
      && "$(git -C "${root}" rev-parse "${base_ref}^{commit}")" == "$(git -C "${root}" rev-parse HEAD)" ]] \
    && git -C "${root}" diff --quiet HEAD -- "${spec}"; then
  # Comparing the candidate with itself always "passes": that is an unresolved baseline, not compatibility evidence.
  echo "Base ${base_ref} is the candidate commit itself (unmodified ${spec}); no baseline to compare against." >&2
  exit 2
elif ! git -C "${root}" cat-file -e "${base_ref}:${spec}" 2>/dev/null; then
  echo "Base ${base_ref} has no ${spec}; nothing to compare." >&2
  exit 0
else
  git -C "${root}" show "${base_ref}:${spec}" > "${workdir}/base.yaml"
fi
binary="$(verified_oasdiff "${workdir}")"

echo "oasdiff ${OASDIFF_VERSION}: ${spec} (${base_ref} → working tree)"
echo "--- Unfiltered comparison (all levels, evidence) ---"
"${binary}" breaking "${workdir}/base.yaml" "${candidate}" --format text
"${binary}" breaking "${workdir}/base.yaml" "${candidate}" --format json > "${workdir}/raw.json"
echo "--- End of unfiltered comparison ---"

manifest="$(python3 "${root}/scripts/openapi_compat_exceptions.py" select "${workdir}/base.yaml" "${candidate}" "${exceptions}")"
if [[ -z "${manifest}" ]]; then
  "${binary}" breaking "${workdir}/base.yaml" "${candidate}" --fail-on ERR --format "${OASDIFF_FORMAT:-text}"
  echo "No breaking changes at ERR level."
  exit 0
fi

python3 "${root}/scripts/openapi_compat_exceptions.py" ignore-file "${manifest}" "${workdir}/raw.json" "${workdir}/err-ignore.txt"
echo "Owner-approved compatibility exception ${manifest#"${root}"/} applies to exactly this base and candidate spec."
echo "Ignored ERR changes (each matches exactly one change above):"
sed 's/^/  /' "${workdir}/err-ignore.txt"
"${binary}" breaking "${workdir}/base.yaml" "${candidate}" --fail-on ERR --err-ignore "${workdir}/err-ignore.txt" \
  --format "${OASDIFF_FORMAT:-text}"
echo "No breaking changes at ERR level beyond the approved exception."
