#!/usr/bin/env python3
"""Aggregate CI gate (CI-OPT-01, docs/development/CI_EXECUTION_POLICY.md).

Runs after every CI job (``if: always()``) and decides the run's outcome from ``toJSON(needs)`` and the run's request
(event, manual ``scope`` and ``visual_mode``). It fails closed:

* the classification must have succeeded and its outputs must be complete and well formed: ``backend``, ``frontend``,
  ``contract`` and ``candidates`` exactly ``"true"`` or ``"false"``, a supported ``status``, ``fallback`` selecting
  every scope, and the status and flags consistent with what the run requested (automatic event, manual mode or
  candidate rendering). Anything else is rejected; it is never read as "no scope selected";
* every job the classification requires must have run and succeeded (skipped, cancelled or failed fails the gate);
* a job that is not required may be skipped; if it ran anyway it must not have failed.

A missing job entry fails the gate (the workflow and this table must agree). Usage in GitHub Actions:
  NEEDS_JSON='${{ toJSON(needs) }}' GATE_EVENT=... GATE_SCOPE=... GATE_VISUAL_MODE=... \\
      python3 scripts/ci_gate.py --summary "$GITHUB_STEP_SUMMARY"
"""

from __future__ import annotations

import argparse
import json
import os
import sys

# Job id -> the classification outputs that make it required: any one of them selected (None: always required).
REQUIREMENTS: dict[str, tuple[str, ...] | None] = {
    "hygiene": None,
    "contract": ("contract",),
    "backend": ("backend",),
    "frontend": ("frontend",),
    "marketing-e2e": ("frontend",),
    "portal-e2e": ("frontend",),
    # The portal against the real Identity API: a change on either side must run it.
    "identity-e2e": ("backend", "frontend"),
    "ui-components": ("frontend",),
}
SCOPE_FLAGS = ("backend", "frontend", "contract")
FLAGS = SCOPE_FLAGS + ("candidates",)
STATUSES = {"classified", "fallback", "manual", "candidates"}
AUTOMATIC_EVENTS = {"pull_request", "push"}
MANUAL_SCOPES = {"auto", "full", "backend", "frontend", "contract"}


def requested_mode(event: str, scope: str, visual_mode: str) -> tuple[str | None, str | None]:
    """(mode, error): 'automatic', 'manual-auto', 'manual-full', 'manual-<scope>' or 'candidates'."""
    if event in AUTOMATIC_EVENTS:
        if scope or visual_mode:
            return None, f"manual inputs on a {event} run (scope={scope!r}, visual_mode={visual_mode!r})"
        return "automatic", None
    if event != "workflow_dispatch":
        return None, f"unsupported event {event!r}"
    if visual_mode == "candidates":
        return "candidates", None
    if visual_mode != "compare":
        return None, f"unsupported visual_mode {visual_mode!r}"
    if scope not in MANUAL_SCOPES:
        return None, f"unsupported manual scope {scope!r}"
    return f"manual-{scope}", None


def validate(outputs: object, event: str, scope: str, visual_mode: str) -> list[str]:
    """Errors in the classification outputs, given what the run requested. Empty list: well formed and consistent."""
    if not isinstance(outputs, dict):
        return ["classification outputs are missing"]
    errors = [f"classification output {name!r} is {outputs.get(name)!r}, expected exactly 'true' or 'false'"
              for name in FLAGS if outputs.get(name) not in ("true", "false")]
    status = outputs.get("status")
    if status not in STATUSES:
        errors.append(f"unsupported classification status {status!r}")
    mode, mode_error = requested_mode(event, scope, visual_mode)
    if mode_error:
        errors.append(mode_error)
    if errors:
        return errors

    selected = {flag for flag in SCOPE_FLAGS if outputs[flag] == "true"}
    candidates = outputs["candidates"] == "true"
    if candidates != (status == "candidates"):
        errors.append(f"candidates={outputs['candidates']!r} contradicts status {status!r}")
    if status == "fallback" and selected != set(SCOPE_FLAGS):
        errors.append(f"fallback must select every scope, but selected {sorted(selected)}")

    expected = {
        "automatic": ({"classified", "fallback"}, None),
        "manual-auto": ({"classified", "fallback"}, None),
        "manual-full": ({"manual"}, set(SCOPE_FLAGS)),
        "candidates": ({"candidates"}, set()),
    }.get(mode, ({"manual"}, {mode.removeprefix("manual-")}))
    statuses, scopes = expected
    if status not in statuses:
        errors.append(f"status {status!r} does not match the requested {mode} run (expected {sorted(statuses)})")
    if scopes is not None and selected != scopes:
        errors.append(f"the requested {mode} run must select {sorted(scopes)}, but selected {sorted(selected)}")
    return errors


def evaluate(needs: dict, event: str, scope: str = "", visual_mode: str = "") -> tuple[bool, list[tuple[str, str, str, str]], list[str]]:
    """Merge gate: (passed, rows of (job, required, result, verdict), errors). Candidate rendering never passes."""
    classify = needs.get("classify")
    if not isinstance(classify, dict):
        return False, [], ["the classify job is missing from the gate's needs"]
    if classify.get("result") != "success":
        return False, [], [f"change classification failed (result={classify.get('result')!r}): "
                           "no job selection can be trusted"]
    outputs = classify.get("outputs")
    errors = validate(outputs, event, scope, visual_mode)
    if errors:
        return False, [], [f"invalid classification: {e}" for e in errors]
    if outputs["status"] == "candidates":
        return False, [], ["visual candidate rendering is never merge evidence"]

    rows = []
    for job, flags in REQUIREMENTS.items():
        entry = needs.get(job)
        if not isinstance(entry, dict):
            errors.append(f"job {job!r} is missing from the gate's needs")
            rows.append((job, "?", "missing", "FAIL"))
            continue
        # Flags validated above: exactly "true" or "false".
        required = flags is None or any(outputs[flag] == "true" for flag in flags)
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


def evaluate_candidates(needs: dict, event: str, scope: str, visual_mode: str) -> tuple[bool, list[str]]:
    """Visual-candidate rendering (never merge evidence): valid classification and successful rendering?"""
    classify = needs.get("classify") if isinstance(needs.get("classify"), dict) else {}
    rendering = needs.get("ui-components") if isinstance(needs.get("ui-components"), dict) else {}
    if classify.get("result") != "success":
        return False, [f"change classification failed (result={classify.get('result')!r})"]
    errors = validate(classify.get("outputs"), event, scope, visual_mode)
    if rendering.get("result") != "success":
        errors.append(f"candidate rendering did not succeed (result={rendering.get('result')!r})")
    return not errors, errors


def _write(text: str, summary: str | None, title: str, errors: list[str]) -> None:
    if summary:
        with open(summary, "a", encoding="utf-8") as out:
            out.write(text)
    print(text)
    for error in errors:
        print(f"::error title={title}::{error}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--summary")
    args = parser.parse_args(argv)
    try:
        needs = json.loads(os.environ.get("NEEDS_JSON", ""))
    except json.JSONDecodeError:
        needs = {}
    needs = needs if isinstance(needs, dict) else {}
    event, scope, visual_mode = (os.environ.get(name, "") for name in ("GATE_EVENT", "GATE_SCOPE", "GATE_VISUAL_MODE"))

    # The run's request (not the classification) decides the report: a candidates request is always reported, and
    # fails, as candidate rendering under its own check name (ci.yml), never as a merge gate.
    if event == "workflow_dispatch" and visual_mode == "candidates":
        rendered, errors = evaluate_candidates(needs, event, scope, visual_mode)
        text = ("## Visual baseline candidates\n\n**Not merge evidence:** only candidate rendering ran; no `CI gate` "
                f"result exists for this run.\n\nRendering: {'succeeded' if rendered else 'FAILED'}\n"
                + "".join(f"- {e}\n" for e in errors))
        _write(text, args.summary, "Visual candidates", errors)
        return 0 if rendered else 1

    passed, rows, errors = evaluate(needs, event, scope, visual_mode)
    outputs = (needs.get("classify") or {}).get("outputs") if isinstance(needs.get("classify"), dict) else None
    outputs = outputs if isinstance(outputs, dict) else {}
    lines = ["## CI gate", "",
             f"- **Run:** event `{event or '?'}`" + (f", manual scope `{scope}`" if event == "workflow_dispatch" else ""),
             f"- **Classification:** `{outputs.get('status', 'unknown')}`; scopes: backend={outputs.get('backend')!r}, "
             f"frontend={outputs.get('frontend')!r}, contract={outputs.get('contract')!r}",
             "", "| Job | Selection | Result | Gate |", "|---|---|---|---|"]
    lines += [f"| {job} | {required} | {result} | {verdict} |" for job, required, result, verdict in rows]
    lines += ["", f"**Gate: {'PASSED' if passed else 'FAILED'}**"] + [f"- {e}" for e in errors]
    _write("\n".join(lines) + "\n", args.summary, "CI gate", errors)
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
