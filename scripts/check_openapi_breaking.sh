#!/usr/bin/env bash
# Fail on breaking changes to docs/api/openapi.yaml versus a base revision (ADR-014 §5).
#
#   scripts/check_openapi_breaking.sh [BASE_REF]      # default: origin/main
#
# oasdiff (Apache-2.0) is downloaded from its GitHub release at a pinned version, verified against the
# SHA-256 below and cached outside the repository. It is never committed or installed system-wide.
set -euo pipefail

OASDIFF_VERSION="1.41.0"

base_ref="${1:-origin/main}"
root="$(git rev-parse --show-toplevel)"
spec="docs/api/openapi.yaml"

case "$(uname -s)-$(uname -m)" in
  Linux-x86_64) platform="linux_amd64"; sha256="96365453163118e6503eb71742643d9ee67f91aedbaadd1a1ce9c6213e3b71c7" ;;
  Darwin-*) platform="darwin_all"; sha256="0452671a98a290ab7c5e49b274fdc77b34c5cdb595b4305cfdb64ae011f7f1ee" ;;
  *) echo "Unsupported platform $(uname -s)-$(uname -m); add a pinned checksum first." >&2; exit 2 ;;
esac

cache="${OASDIFF_CACHE:-${RUNNER_TEMP:-${TMPDIR:-/tmp}}/oasdiff-${OASDIFF_VERSION}}"
binary="${cache}/oasdiff"
if [[ ! -x "${binary}" ]]; then
  mkdir -p "${cache}"
  archive="${cache}/oasdiff_${OASDIFF_VERSION}_${platform}.tar.gz"
  curl --fail --silent --show-error --location --proto '=https' --tlsv1.2 \
    --output "${archive}" \
    "https://github.com/oasdiff/oasdiff/releases/download/v${OASDIFF_VERSION}/oasdiff_${OASDIFF_VERSION}_${platform}.tar.gz"
  actual="$( (command -v sha256sum >/dev/null && sha256sum "${archive}" || shasum -a 256 "${archive}") | cut -d' ' -f1)"
  if [[ "${actual}" != "${sha256}" ]]; then
    echo "oasdiff checksum mismatch for ${platform}: ${actual}" >&2
    rm -f "${archive}"
    exit 2
  fi
  tar -xzf "${archive}" -C "${cache}" oasdiff
fi

workdir="$(mktemp -d)"
trap 'rm -rf "${workdir}"' EXIT

if ! git -C "${root}" cat-file -e "${base_ref}:${spec}" 2>/dev/null; then
  echo "Base ${base_ref} has no ${spec}; nothing to compare." >&2
  exit 0
fi
git -C "${root}" show "${base_ref}:${spec}" > "${workdir}/base.yaml"

echo "oasdiff ${OASDIFF_VERSION}: ${spec} (${base_ref} → working tree)"
"${binary}" breaking "${workdir}/base.yaml" "${root}/${spec}" --fail-on ERR --format "${OASDIFF_FORMAT:-text}"
echo "No breaking changes at ERR level."
