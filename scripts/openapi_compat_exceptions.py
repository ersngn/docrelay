#!/usr/bin/env python3
"""Owner-approved, narrowly scoped OpenAPI compatibility exceptions for scripts/check_openapi_breaking.sh.

An exception is a JSON manifest in docs/api/compatibility-exceptions/. It applies only to the exact comparison it was
approved for: the SHA-256 of the base spec AND of the candidate spec must both match. Once the approved change has been
merged (the base then differs), or as soon as the candidate spec changes again, it no longer applies. It is never a
wildcard: each allowed line must equal, exactly, one ERR change of the raw comparison
("<METHOD> <path> <oasdiff message>"), and the lines are handed to oasdiff's own --err-ignore option, whose matching
(path equality plus substring containment) is re-checked here so that no other change can be ignored. Warnings are never
ignored and stay visible. No third-party dependency.

  select <base.yaml> <candidate.yaml> <exceptions-dir>       print the applicable manifest path (or nothing)
  ignore-file <manifest> <oasdiff-json> <out-err-ignore>      validate the scope and write the --err-ignore file
"""
from __future__ import annotations

import hashlib
import json
import re
import sys
from pathlib import Path

ERR_LEVEL = 3
REQUIRED_KEYS = ('id', 'story', 'pullRequest', 'approvedBy', 'approvedOn', 'reason', 'baseRef', 'baseSpecSha256',
                 'candidateSpecSha256', 'allowedErrors', 'knownWarnings', 'lifecycle')
LINE = re.compile(r'^(GET|PUT|POST|DELETE|OPTIONS|HEAD|PATCH|TRACE) (/\S*) (\S.*)$')
SHA256 = re.compile(r'^[0-9a-f]{64}$')


# The narrowness limit: an exception lists at most this many ERR findings.
MAX_ALLOWED_ERRORS = 3
# Owner-approved exemptions from the limit. Each is bound to ONE manifest: its id, the exact base and candidate spec
# fingerprints and its exact findings, in order; any difference (another manifest, another comparison, one more, one fewer
# or another finding) falls back to the limit. Remove an entry together with its manifest.
# CR-W01-01 (W01, owner approval 2026-12-09): the four ListWorkspaces list-item properties the directory grant cannot read.
LIMIT_EXEMPTIONS = {
    'CR-W01-01': (
        'd398f07095200f1791f6ee76527613973c8f8c22af1cd18bafed7ac7c1eb4ca8',
        'e25c4460be0e9ce7d59e19f8b577b814387b153e3f95c71fcf0d9efeb1f791b8',
        (
            'GET /workspaces removed the required property `items/items/billingCountry` from the response with the `200` status',
            'GET /workspaces removed the required property `items/items/currency` from the response with the `200` status',
            'GET /workspaces removed the required property `items/items/timeZone` from the response with the `200` status',
            'GET /workspaces removed the required property `items/items/version` from the response with the `200` status',
        ),
    ),
}


class ExceptionError(Exception):
    pass


def sha256_file(path: str | Path) -> str:
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def _no_duplicate_keys(pairs: list[tuple[str, object]]) -> dict:
    keys = [key for key, _ in pairs]
    if len(set(keys)) != len(keys):
        raise ValueError('duplicate keys')
    return dict(pairs)


def load_manifest(path: str | Path) -> dict:
    try:
        manifest = json.loads(Path(path).read_text(encoding='utf-8'), object_pairs_hook=_no_duplicate_keys)
    except (OSError, ValueError) as error:
        raise ExceptionError(f'{path}: unreadable manifest ({error})') from error
    missing = [key for key in REQUIRED_KEYS if key not in manifest]
    if missing:
        raise ExceptionError(f'{path}: missing keys {missing}')
    for key in ('baseSpecSha256', 'candidateSpecSha256'):
        if not isinstance(manifest[key], str) or not SHA256.match(manifest[key]):
            raise ExceptionError(f'{path}: {key} must be a lowercase SHA-256')
    allowed = manifest['allowedErrors']
    if not isinstance(allowed, list) or not allowed or len(set(allowed)) != len(allowed):
        raise ExceptionError(f'{path}: allowedErrors must be a non-empty list of distinct lines')
    for line in allowed:
        if not isinstance(line, str) or not LINE.match(line) or '*' in line or '\n' in line:
            raise ExceptionError(f'{path}: allowedErrors entry is not "<METHOD> <path> <message>": {line!r}')
        # oasdiff also ignores component and security changes by message text plus these keywords; never allow them.
        if 'components' in line.lower() or 'security' in line.lower():
            raise ExceptionError(f'{path}: allowedErrors entry may not contain "components" or "security": {line!r}')
    if len(allowed) > MAX_ALLOWED_ERRORS and LIMIT_EXEMPTIONS.get(manifest['id']) != (
            manifest['baseSpecSha256'], manifest['candidateSpecSha256'], tuple(allowed)):
        raise ExceptionError(f'{path}: at most {MAX_ALLOWED_ERRORS} allowedErrors; more only for an owner-approved exemption '
                             'pinned to this manifest\'s exact comparison and findings')
    return manifest


def select(base: str, candidate: str, directory: str) -> Path | None:
    """The manifest approved for exactly this base and candidate spec, if any."""
    base_sha, candidate_sha = sha256_file(base), sha256_file(candidate)
    folder = Path(directory)
    applicable = []
    for path in sorted(folder.glob('*.json')) if folder.is_dir() else []:
        manifest = load_manifest(path)
        if manifest['baseSpecSha256'] == base_sha and manifest['candidateSpecSha256'] == candidate_sha:
            applicable.append(path)
        else:
            print(f'Compatibility exception {manifest["id"]} ({path.name}) does not apply to this comparison.',
                  file=sys.stderr)
    if len(applicable) > 1:
        raise ExceptionError(f'more than one exception applies: {[p.name for p in applicable]}')
    return applicable[0] if applicable else None


def canonical(change: dict) -> str | None:
    if not change.get('operation') or not change.get('path'):
        return None  # component or security change: never an allowed error
    return f'{change["operation"]} {change["path"]} {change["text"]}'


def ignored_by(line: str, change: dict) -> bool:
    """oasdiff 1.41.0 MatchIgnore (ApiChange, ComponentChange, SecurityChange) for one --err-ignore line."""
    lowered = line.lower()
    text = str(change.get('text', '')).lower()
    if change.get('level') != ERR_LEVEL or not text:
        return False
    if not change.get('operation') or not change.get('path'):
        # Over-approximation (safe): either keyword, whatever the change's section.
        return text in lowered and ('components' in lowered or 'security' in lowered)
    first_path = next((token for token in lowered.split() if token.startswith('/')), '')
    return (first_path != '' and first_path == change['path'].lower()
            and f'{change["operation"]} {change["path"]}'.lower() in lowered
            and text in lowered)


def ignore_lines(manifest: dict, changes: list[dict]) -> list[str]:
    """The --err-ignore lines, after proving each one ignores exactly one raw ERR change: the one it names."""
    errors = [c for c in changes if c.get('level') == ERR_LEVEL]
    for line in manifest['allowedErrors']:
        exact = [c for c in errors if canonical(c) == line]
        if len(exact) != 1:
            raise ExceptionError(f'allowed error does not match exactly one ERR change of this comparison: {line}')
        matched = [c for c in errors if ignored_by(line, c)]
        if matched != exact:
            raise ExceptionError(f'allowed error would also ignore other changes: {line}')
    return list(manifest['allowedErrors'])


def main(argv: list[str]) -> int:
    try:
        if len(argv) == 4 and argv[0] == 'select':
            chosen = select(argv[1], argv[2], argv[3])
            if chosen is not None:
                print(chosen)
            return 0
        if len(argv) == 4 and argv[0] == 'ignore-file':
            lines = ignore_lines(load_manifest(argv[1]), json.loads(Path(argv[2]).read_text(encoding='utf-8')) or [])
            Path(argv[3]).write_text(''.join(f'{line}\n' for line in lines), encoding='utf-8')
            return 0
    except ExceptionError as error:
        print(f'OpenAPI compatibility exception rejected: {error}', file=sys.stderr)
        return 1
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
