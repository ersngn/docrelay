#!/usr/bin/env python3
"""Aggregate CI gate (CI-OPT-01, docs/development/CI_EXECUTION_POLICY.md).

Runs after every CI job (``if: always()``) and decides the run's outcome from ``toJSON(needs)``:

* the change classification must have succeeded with a known status;
* every job the classification requires must have run and succeeded (skipped, cancelled or failed fails the gate);
* a job that is not required may be skipped; if it ran anyway it must not have failed.

A missing job entry fails the gate (the workflow and this table must agree). Usage in GitHub Actions:
  NEEDS_JSON='${{ toJSON(needs) }}' python3 scripts/ci_gate.py --summary "$GITHUB_STEP_SUMMARY"
"""

from __future__ import annotations

import argparse
import json
import os
import sys

# Job id -> the classification output that makes it required (None: always required).
REQUIREMENTS: dict[str, str | None] = {
    "hygiene": None,
    "contract": "contract",
    "backend": "backend",
    "frontend": "frontend",
    "marketing-e2e": "frontend",
    "portal-e2e": "frontend",
    "ui-components": "frontend",
}
KNOWN_STATUSES = {"classified", "fallback", "manual"}


def evaluate_candidates(needs: dict) -> tuple[bool, list[str]]:
    """Visual-candidate rendering (never merge evidence): did the classification and the rendering job succeed?"""
    classify = needs.get("classify") if isinstance(needs.get("classify"), dict) else {}
    rendering = needs.get("ui-components") if isinstance(needs.get("ui-components"), dict) else {}
    errors = []
    if classify.get("result") != "success":
        errors.append(f"change classification failed (result={classify.get('result')!r})")
    if rendering.get("result") != "success":
        errors.append(f"candidate rendering did not succeed (result={rendering.get('result')!r})")
    return not errors, errors


def evaluate(needs: dict) -> tuple[bool, list[tuple[str, str, str, str]], list[str]]:
    """(passed, rows of (job, required, result, verdict), errors)."""
    errors: list[str] = []
    classify = needs.get("classify")
    if not isinstance(classify, dict):
        return False, [], ["the classify job is missing from the gate's needs"]
    outputs = classify.get("outputs") or {}
    if classify.get("result") != "success" or outputs.get("status") not in KNOWN_STATUSES:
        return False, [], [f"change classification failed (result={classify.get('result')!r}, "
                           f"status={outputs.get('status')!r}): no job selection can be trusted"]

    rows = []
    for job, flag in REQUIREMENTS.items():
        entry = needs.get(job)
        if not isinstance(entry, dict):
            errors.append(f"job {job!r} is missing from the gate's needs")
            rows.append((job, "?", "missing", "FAIL"))
            continue
        required = flag is None or outputs.get(flag) == "true"
        result = entry.get("result")
        if required:
            verdict = "ok" if result == "success" else "FAIL"
            if verdict == "FAIL":
                errors.append(f"required job {job!r} did not succeed (result={result!r})")
        else:
            verdict = "ok" if result in ("skipped", "success") else "FAIL"
            if verdict == "FAIL":
                errors.append(f"job {job!r} was not required but ended with result={result!r}")
        rows.append((job, "required" if required else "not required", str(result), verdict))
    return not errors, rows, errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--summary")
    args = parser.parse_args(argv)
    try:
        needs = json.loads(os.environ.get("NEEDS_JSON", ""))
    except json.JSONDecodeError:
        needs = {}
    needs = needs if isinstance(needs, dict) else {}
    outputs = (needs.get("classify") or {}).get("outputs") or {}
    # CANDIDATES_REQUESTED mirrors the dispatch inputs that select the check name, so a run whose classification failed
    # in candidates mode is still reported (and fails) as candidate rendering, never under the merge-gate heading.
    if outputs.get("status") == "candidates" or os.environ.get("CANDIDATES_REQUESTED") == "true":
        # This job then carries a different check name (ci.yml), and the merge gate below is never evaluated as passed.
        rendered, errors = evaluate_candidates(needs)
        text = ("## Visual baseline candidates\n\n**Not merge evidence:** only candidate rendering ran; no `CI gate` "
                f"result exists for this run.\n\nRendering: {'succeeded' if rendered else 'FAILED'}\n"
                + "".join(f"- {e}\n" for e in errors))
        if args.summary:
            with open(args.summary, "a", encoding="utf-8") as out:
                out.write(text)
        print(text)
        for error in errors:
            print(f"::error title=Visual candidates::{error}")
        return 0 if rendered else 1

    passed, rows, errors = evaluate(needs)
    lines = ["## CI gate", "",
             f"- **Classification:** `{outputs.get('status', 'unknown')}`; scopes: backend={outputs.get('backend')}, "
             f"frontend={outputs.get('frontend')}, contract={outputs.get('contract')}",
             "", "| Job | Selection | Result | Gate |", "|---|---|---|---|"]
    lines += [f"| {job} | {required} | {result} | {verdict} |" for job, required, result, verdict in rows]
    lines += ["", f"**Gate: {'PASSED' if passed else 'FAILED'}**"] + [f"- {e}" for e in errors]
    text = "\n".join(lines) + "\n"
    if args.summary:
        with open(args.summary, "a", encoding="utf-8") as out:
            out.write(text)
    print(text)
    for error in errors:
        print(f"::error title=CI gate::{error}")
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
