#!/usr/bin/env python3
"""Read-only environment readiness check for DocRelay Claude Code setup.
Does not install tools, contact third-party servers, or print secrets.
"""
from pathlib import Path
import json, shutil, subprocess, sys, re
root=Path(__file__).resolve().parents[1]
print("DocRelay Claude Code integration doctor (read only)")
for cmd in ["git", "claude", "dotnet", "node", "npm", "python3", "uv", "docker"]:
    print(f"{cmd:10s}: {'FOUND' if shutil.which(cmd) else 'MISSING / optional depending on phase'}")
for path in ["CLAUDE.md", ".claude/settings.json", ".claude/rules/tool-routing.md", ".claude/rules/data-boundaries.md", "docs/architecture/SAD.md", "docs/design/FIGMA_IMPLEMENTATION.md", "docs/backlog/stories.csv"]:
    print(f"{path}: {'OK' if (root/path).is_file() else 'MISSING'}")
try:
    data=json.loads((root/'.claude/settings.json').read_text())
    print(f"Claude settings JSON: VALID ({len(data.get('permissions',{}).get('deny',[]))} deny rules)")
except (FileNotFoundError,json.JSONDecodeError) as e: print(f"Claude settings JSON: ERROR ({type(e).__name__})")
for fname in ['config/mcp-local.optional.example.json','config/mcp-figma-manual.optional.example.json']:
    try:
        d=json.loads((root/fname).read_text()); print(f"{fname}: VALID ({', '.join(d.get('mcpServers',{}))})")
    except (FileNotFoundError,json.JSONDecodeError) as e:print(f"{fname}: ERROR ({type(e).__name__})")
print("Current local repository MCP status: intentionally NOT probed; run `claude mcp list` manually.")
print("No automatic remote install, token inspection, or GitHub write has occurred.")
