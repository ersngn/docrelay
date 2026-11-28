#!/usr/bin/env bash
# Optional: source this script from a trusted interactive shell.
# It will PROMPT for an API key and export JSON headers in memory only.
# No secrets are printed or written to the repository.
if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  echo "Source this script: source config/anytype-environment.example.sh" >&2
  exit 1
fi
read -r -s -p 'Anytype API key: ' ANYTYPE_API_KEY
echo
export ANYTYPE_MCP_HEADERS="$(ANYTYPE_API_KEY="$ANYTYPE_API_KEY" python3 -c 'import json,os;print(json.dumps({"Authorization":"Bearer "+os.environ["ANYTYPE_API_KEY"],"Anytype-Version":"2025-11-08"}))')"
unset ANYTYPE_API_KEY
export ANYTYPE_API_BASE_URL="${ANYTYPE_API_BASE_URL:-http://127.0.0.1:31009}"
echo 'Anytype MCP environment prepared for this shell. Run: claude mcp list'
