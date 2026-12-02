#!/usr/bin/env python3
"""Negative and positive controls for OpenAPI compatibility exceptions, with the real pinned oasdiff.

Synthetic specs only (no product contract). Each control runs scripts/check_openapi_breaking.sh with an explicit base
file, candidate file and a temporary exceptions directory, and asserts the exit code and output:

  C1 approved change only, exception bound to this comparison      -> passes; the known warning stays visible
  C2 approved change + unrelated breaking change, other endpoint   -> fails on the unrelated change
  C3 approved change + another required property, same endpoint    -> fails on the unapproved property
  C4 exception bound to a different candidate spec (inapplicable)   -> fails on the approved change itself
  C5 exception listing a change the comparison does not contain     -> rejected (stale)
  C6 one line naming two changes at once (broad line)               -> rejected
  C7 a line that oasdiff would also apply to a case-variant path    -> rejected; and the real oasdiff is shown to
     ignore both changes with that line, so the checker's model of oasdiff's matching is not weaker than the tool
"""
from __future__ import annotations

import hashlib
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CHECK = ROOT / 'scripts' / 'check_openapi_breaking.sh'

THINGS_BASE = """
  /things:
    post:
      operationId: createThing
      requestBody:
        required: true
        content:
          application/json:
            schema:
              type: object
              required: [name]
              properties:
                name: {type: string}
                note: {type: string}
      responses:
        '204': {description: created}"""
OTHERS = """
  /others:
    get:
      operationId: listOthers
      responses:
        '204': {description: listed}"""


def spec(things_required: str, things_properties: str, with_others: bool = True) -> str:
    things = (THINGS_BASE.replace('required: [name]', f'required: [{things_required}]')
              .replace('                name: {type: string}\n                note: {type: string}', things_properties))
    return ('openapi: 3.1.1\ninfo: {title: synthetic, version: 1.0.0}\npaths:' + things
            + (OTHERS if with_others else '') + '\n')


BASE = spec('name', '                name: {type: string}\n                note: {type: string}')
# Approved: new required `label`; warning: optional `note` removed.
APPROVED = spec('name, label', '                name: {type: string}\n                label: {type: string}')
UNRELATED = spec('name, label', '                name: {type: string}\n                label: {type: string}', with_others=False)
SAME_ENDPOINT = spec('name, label, color',
                     '                name: {type: string}\n                label: {type: string}\n                color: {type: string}')
LABEL = 'POST /things added the new required request property `label`'
COLOR = 'POST /things added the new required request property `color`'


def case_variant(required: str) -> str:
    """Two operations whose paths differ only in case (/things and /Things), both with the given required list."""
    one = THINGS_BASE.replace('required: [name]', f'required: [{required}]').replace(
        '                note: {type: string}', '                label: {type: string}')
    two = one.replace('/things:', '/Things:').replace('createThing', 'createThingVariant')
    return 'openapi: 3.1.1\ninfo: {title: synthetic, version: 1.0.0}\npaths:' + one + two + '\n'


def run_control(work: Path, name: str, candidate_text: str, allowed: list[str], bind_to: str | None = None,
                base_text: str = BASE) -> tuple[int, str]:
    base, candidate, exceptions = work / f'{name}-base.yaml', work / f'{name}-candidate.yaml', work / f'{name}-exceptions'
    base.write_text(base_text, encoding='utf-8')
    candidate.write_text(candidate_text, encoding='utf-8')
    exceptions.mkdir()
    bound = (bind_to if bind_to is not None else candidate_text).encode('utf-8')
    (exceptions / 'control.json').write_text(json.dumps({
        'id': f'CONTROL-{name}', 'story': 'control', 'pullRequest': 0, 'approvedBy': 'synthetic control',
        'approvedOn': '2026-12-03', 'reason': 'negative control', 'baseRef': 'synthetic',
        'baseSpecSha256': hashlib.sha256(base_text.encode('utf-8')).hexdigest(),
        'candidateSpecSha256': hashlib.sha256(bound).hexdigest(),
        'allowedErrors': allowed, 'knownWarnings': [], 'lifecycle': 'synthetic',
    }), encoding='utf-8')
    env = {**os.environ, 'OPENAPI_BASE_FILE': str(base), 'OPENAPI_CANDIDATE': str(candidate),
           'OPENAPI_EXCEPTIONS_DIR': str(exceptions), 'OASDIFF_FORMAT': 'text'}
    result = subprocess.run(['bash', str(CHECK)], env=env, capture_output=True, text=True, check=False, cwd=ROOT)
    return result.returncode, result.stdout + result.stderr


def case_variant_control(work: Path) -> int:
    base_text, candidate_text = case_variant('name'), case_variant('name, label')
    line = 'POST /things the request property `label` became required'
    code, output = run_control(work, 'C7', candidate_text, [line], base_text=base_text)
    rejected = code == 1 and 'would also ignore other changes' in output
    # Parity: the real oasdiff, given that single line, ignores both ERR changes (so rejecting it is required).
    tool_dir = work / 'C7-tool'
    tool_dir.mkdir()
    binary = subprocess.run(['bash', str(CHECK), '--binary-into', str(tool_dir)], capture_output=True, text=True,
                            check=True, cwd=ROOT).stdout.strip()
    ignore = work / 'C7-ignore.txt'
    ignore.write_text(line + '\n', encoding='utf-8')
    raw = json.loads(subprocess.run([binary, 'breaking', str(work / 'C7-base.yaml'), str(work / 'C7-candidate.yaml'),
                                     '--format', 'json'], capture_output=True, text=True, check=True).stdout or '[]')
    left = json.loads(subprocess.run([binary, 'breaking', str(work / 'C7-base.yaml'), str(work / 'C7-candidate.yaml'),
                                      '--format', 'json', '--err-ignore', str(ignore)],
                                     capture_output=True, text=True, check=True).stdout or '[]')
    parity = sum(c['level'] == 3 for c in raw) == 2 and sum(c['level'] == 3 for c in left) == 0
    ok = rejected and parity
    print(f'{"ok  " if ok else "FAIL"} C7: exit {code} (expected 1); real oasdiff ignores both case variants: {parity}')
    if not ok:
        print(output)
    return 0 if ok else 1


def main() -> int:
    controls = [
        ('C1', APPROVED, [LABEL], None, 0, ['beyond the approved exception', 'removed the request property `note`']),
        ('C2', UNRELATED, [LABEL], None, 1, ['api-path-removed']),
        ('C3', SAME_ENDPOINT, [LABEL], None, 1, ['`color`']),
        ('C4', APPROVED, [LABEL], SAME_ENDPOINT, 1, ['does not apply', '`label`']),
        ('C5', APPROVED, [LABEL, COLOR], None, 1, ['does not match exactly one ERR change']),
        ('C6', SAME_ENDPOINT, [f'{LABEL} added the new required request property `color`'], None, 1,
         ['does not match exactly one ERR change']),
    ]
    failures = 0
    with tempfile.TemporaryDirectory(prefix='openapi-controls-') as temp:
        for name, candidate, allowed, bind_to, expected_code, expected_output in controls:
            code, output = run_control(Path(temp), name, candidate, allowed, bind_to)
            ok = code == expected_code and all(text in output for text in expected_output)
            # A failing control must fail at ERR level or by rejection, never because the tool is missing.
            ok = ok and 'Unsupported platform' not in output and 'checksum mismatch' not in output
            failures += 0 if ok else 1
            print(f'{"ok  " if ok else "FAIL"} {name}: exit {code} (expected {expected_code})')
            if not ok:
                print(output)
        failures += case_variant_control(Path(temp))
    print('All OpenAPI exception controls passed.' if failures == 0 else f'{failures} control(s) failed.')
    return 0 if failures == 0 else 1


if __name__ == '__main__':
    sys.exit(main())
