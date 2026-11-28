#!/usr/bin/env python3
"""Fail-closed guard against committing secrets or real test data (F01 acceptance criterion).

Scans files tracked or staged in git (never untracked/ignored files). It is a cheap first line of
defence that runs locally and in CI; it does not replace GitHub secret scanning or human review.
Usage: python3 scripts/check_repo_hygiene.py [--root PATH]
Exit codes: 0 clean, 1 findings, 2 usage/environment error.
"""
from __future__ import annotations

import argparse
import fnmatch
import re
import subprocess
import sys
from pathlib import Path, PurePosixPath

# Paths that must never be committed (mirrors .gitignore and .claude/rules/data-boundaries.md).
FORBIDDEN_PATHS = [
    '.env', '.env.*', '*.pem', '*.key', '*.pfx', '*.p12', 'id_rsa*', 'id_ed25519*',
    'secrets/*', 'config/billing.local.env', 'config/billing.live.env',
    'config/mcp-local.json', 'config/mcp-figma-manual.json', 'infra/docker/local.env',
    '*paddle-webhook-payload-real*.json', 'docs/evidence/commercial/private/*',
    '*.dump', '*.sql.gz', '*.bak',
]
ALLOWED_PATHS = ['*.env.example', '.env.example', '*.example.*']

# Real customer documents must not enter the repo. Synthetic fixtures need a reviewed location.
DOCUMENT_EXTENSIONS = {'.pdf', '.doc', '.docx', '.xls', '.xlsx', '.jpg', '.jpeg', '.png', '.heic',
                       '.tif', '.tiff', '.zip', '.csv.gz'}
SYNTHETIC_FIXTURE_DIRS = ['tests/fixtures/synthetic/']
TRACKED_CSV_ALLOWED = ['docs/']  # backlog/catalog CSVs; other CSVs are treated as data

CONTENT_PATTERNS = [
    ('private key', re.compile(r'-----BEGIN (?:RSA |EC |OPENSSH |DSA |ENCRYPTED )?PRIVATE KEY-----')),
    ('AWS access key', re.compile(r'\b(?:AKIA|ASIA)[0-9A-Z]{16}\b')),
    ('GitHub token', re.compile(r'\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{36,}\b|\bgithub_pat_[A-Za-z0-9_]{40,}\b')),
    ('Paddle live key', re.compile(r'\bpdl_live_[A-Za-z0-9_]{16,}')),
    ('Slack token', re.compile(r'\bxox[baprs]-[A-Za-z0-9-]{10,}')),
    ('Stripe live key', re.compile(r'\b[rs]k_live_[A-Za-z0-9]{16,}')),
]
MAX_SCAN_BYTES = 2_000_000


def tracked_files(root: Path) -> list[str]:
    result = subprocess.run(['git', '-C', str(root), 'ls-files', '-z', '--cached'],
                            capture_output=True, check=False)
    if result.returncode != 0:
        print(f'error: {root} is not a git repository', file=sys.stderr)
        sys.exit(2)
    return [p for p in result.stdout.decode('utf-8').split('\0') if p]


def matches(path: str, patterns: list[str]) -> bool:
    name = PurePosixPath(path).name
    return any(fnmatch.fnmatch(path, p) or fnmatch.fnmatch(name, p) for p in patterns)


def path_findings(path: str) -> list[str]:
    findings = []
    if matches(path, FORBIDDEN_PATHS) and not matches(path, ALLOWED_PATHS):
        findings.append(f'{path}: forbidden secret/credential/dump path')
    lower = path.lower()
    in_fixtures = any(lower.startswith(d) for d in SYNTHETIC_FIXTURE_DIRS)
    if not in_fixtures:
        if any(lower.endswith(ext) for ext in DOCUMENT_EXTENSIONS):
            findings.append(f'{path}: document/image file outside {SYNTHETIC_FIXTURE_DIRS[0]} (possible real test data)')
        elif lower.endswith('.csv') and not any(lower.startswith(d) for d in TRACKED_CSV_ALLOWED):
            findings.append(f'{path}: CSV data file outside docs/ or synthetic fixtures')
    return findings


def content_findings(root: Path, path: str) -> list[str]:
    full = root / path
    try:
        if not full.is_file() or full.stat().st_size > MAX_SCAN_BYTES:
            return []
        text = full.read_bytes().decode('utf-8', errors='ignore')
    except OSError:
        return []
    found = []
    for label, pattern in CONTENT_PATTERNS:
        for match in pattern.finditer(text):
            line = text.count('\n', 0, match.start()) + 1
            found.append(f'{path}:{line}: {label} pattern detected (value not printed)')
    return found


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument('--root', default=str(Path(__file__).resolve().parents[1]))
    root = Path(parser.parse_args().root).resolve()

    findings = []
    files = tracked_files(root)
    for path in files:
        findings += path_findings(path)
        findings += content_findings(root, path)

    if findings:
        print('Repository hygiene check FAILED:')
        for finding in findings:
            print(f'  - {finding}')
        print('Remove the file or value, rotate any exposed secret, and use synthetic fixtures only.')
        return 1
    print(f'Repository hygiene check passed ({len(files)} tracked files).')
    return 0


if __name__ == '__main__':
    sys.exit(main())
