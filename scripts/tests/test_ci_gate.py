"""CI-OPT-01: the aggregate CI gate (scripts/ci_gate.py): truth table, strict output validation, negative controls."""

import importlib.util
import json
import os
import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]


def load(name):
    spec = importlib.util.spec_from_file_location(name, ROOT / "scripts" / f"{name}.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module  # dataclasses resolve annotations through sys.modules
    spec.loader.exec_module(module)
    return module


gate = load("ci_gate")
JOBS = ["hygiene", "contract", "backend", "frontend", "marketing-e2e", "portal-e2e", "identity-e2e", "ui-components"]
FRONTEND_JOBS = ["frontend", "marketing-e2e", "portal-e2e", "identity-e2e", "ui-components"]
BACKEND_JOBS = ["backend", "identity-e2e"]
ALL_GREEN = {job: {"result": "success"} for job in JOBS}


def needs(backend="false", frontend="false", contract="false", status="classified", candidates="false",
          classify_result="success", results=None):
    """A toJSON(needs) document: every job skipped unless given, hygiene succeeded by default."""
    document = {"classify": {"result": classify_result,
                             "outputs": {"backend": backend, "frontend": frontend, "contract": contract,
                                         "candidates": candidates, "status": status}}}
    for job in JOBS:
        document[job] = {"result": "skipped", "outputs": {}}
    document["hygiene"]["result"] = "success"
    for job, result in (results or {}).items():
        document[job]["result"] = result
    return document


def with_outputs(document, **changes):
    """The document with classification outputs changed; a value of ... removes the output."""
    outputs = dict(document["classify"]["outputs"])
    for name, value in changes.items():
        if value is ...:
            outputs.pop(name, None)
        else:
            outputs[name] = value
    return document | {"classify": {"result": "success", "outputs": outputs}}


class GateTruthTableTests(unittest.TestCase):
    def assertGate(self, document, passed, event="pull_request", scope="", visual_mode=""):
        result = gate.evaluate(document, event, scope, visual_mode)
        self.assertEqual(result[0], passed, result[2])

    def test_required_and_successful_passes(self):
        self.assertGate(needs(backend="true", results={job: "success" for job in BACKEND_JOBS}), True)

    def test_the_portal_and_api_end_to_end_job_is_required_by_either_side(self):
        # identity-e2e runs the portal against the real Identity API: a backend-only change needs it as well.
        self.assertGate(needs(backend="true", results={job: "success" for job in BACKEND_JOBS}), True)
        self.assertGate(needs(backend="true", results={"backend": "success"}), False)
        self.assertGate(needs(backend="true", results={"backend": "success", "identity-e2e": "failure"}), False)
        self.assertGate(needs(contract="true", results={"contract": "success"}), True)

    def test_required_and_failed_fails(self):
        self.assertGate(needs(backend="true") | {"backend": {"result": "failure"}}, False)

    def test_required_and_cancelled_fails(self):
        self.assertGate(needs(frontend="true", results={job: "success" for job in FRONTEND_JOBS})
                        | {"portal-e2e": {"result": "cancelled"}}, False)

    def test_required_and_unexpectedly_skipped_fails(self):
        # Negative control: a wrong job condition that skips a selected job must never pass silently.
        self.assertGate(needs(backend="true"), False)
        self.assertGate(needs(contract="true"), False)

    def test_documentation_only_passes_on_automatic_and_manual_auto_runs(self):
        self.assertGate(needs(), True, event="pull_request")
        self.assertGate(needs(), True, event="push")
        self.assertGate(needs(), True, event="workflow_dispatch", scope="auto", visual_mode="compare")

    def test_hygiene_is_always_required(self):
        self.assertGate(needs() | {"hygiene": {"result": "skipped"}}, False)
        self.assertGate(needs() | {"hygiene": {"result": "failure"}}, False)

    def test_classification_failure_fails_even_if_every_job_passed(self):
        self.assertGate(needs(classify_result="failure") | ALL_GREEN, False)
        self.assertGate(needs(classify_result="cancelled") | ALL_GREEN, False)
        self.assertGate(needs(classify_result="skipped") | ALL_GREEN, False)

    def test_conservative_fallback_passes_only_when_every_job_ran_and_succeeded(self):
        everything = {"backend": "true", "frontend": "true", "contract": "true", "status": "fallback"}
        self.assertGate(needs(**everything) | ALL_GREEN, True)
        self.assertGate(needs(**everything) | ALL_GREEN | {"ui-components": {"result": "skipped"}}, False)

    def test_a_job_that_ran_although_not_required_must_not_fail(self):
        self.assertGate(needs() | {"frontend": {"result": "failure"}}, False)
        self.assertGate(needs() | {"frontend": {"result": "success"}}, True)

    def test_missing_job_entries_fail(self):
        document = needs()
        del document["portal-e2e"]
        self.assertGate(document, False)
        self.assertGate({}, False)


class StrictOutputValidationTests(unittest.TestCase):
    """Owner review §2: malformed or inconsistent classification output fails; it is never read as docs-only."""

    def assertRejected(self, document, event="pull_request", scope="", visual_mode=""):
        passed, _, errors = gate.evaluate(document, event, scope, visual_mode)
        self.assertFalse(passed, "accepted malformed or inconsistent classification output")
        self.assertTrue(any("classification" in e for e in errors), errors)

    def test_negative_control_missing_flags_are_not_unselected_scopes(self):
        # The pre-review gate read a missing flag as "not selected": this document (only hygiene ran) passed.
        for flag in ("backend", "frontend", "contract", "candidates"):
            self.assertRejected(with_outputs(needs(), **{flag: ...}))

    def test_empty_or_malformed_flag_values_fail(self):
        for value in ("", "True", "TRUE", "yes", "1", "false ", True, 1, None, [], {}):
            for flag in ("backend", "frontend", "contract", "candidates"):
                self.assertRejected(with_outputs(needs(), **{flag: value}))

    def test_missing_unsupported_or_malformed_status_fails(self):
        for status in (..., "", "skipped", "Classified", "unknown", None, 7):
            self.assertRejected(with_outputs(needs(), status=status))
            # Rejected up front for what it is, not only because it later mismatches the requested run.
            errors = gate.evaluate(with_outputs(needs(), status=status), "pull_request")[2]
            self.assertTrue(any("unsupported classification status" in e for e in errors), (status, errors))

    def test_missing_or_non_object_outputs_fail(self):
        for outputs in (None, [], "backend=true", {}):
            self.assertRejected(needs() | {"classify": {"result": "success", "outputs": outputs}})
        self.assertRejected(needs() | {"classify": {"result": "success"}})

    def test_fallback_must_select_every_scope(self):
        for partial in ({"backend": "true"}, {"backend": "true", "frontend": "true"}, {}):
            self.assertRejected(needs(status="fallback", **partial) | ALL_GREEN)

    def test_candidates_flag_must_match_the_status(self):
        self.assertRejected(needs(candidates="true"))  # status classified
        self.assertRejected(needs(status="candidates", candidates="false"), "workflow_dispatch", "auto", "candidates")

    def test_status_must_match_the_automatic_event(self):
        for status, candidates in (("manual", "false"), ("candidates", "true")):
            for event in ("pull_request", "push"):
                self.assertRejected(needs(status=status, candidates=candidates, backend="true") | ALL_GREEN, event)

    def test_automatic_runs_must_not_carry_manual_inputs_and_events_must_be_known(self):
        self.assertRejected(needs(), "push", "full", "")
        self.assertRejected(needs(), "pull_request", "", "candidates")
        self.assertRejected(needs(), "pull_request_target")
        self.assertRejected(needs(), "")
        self.assertRejected(needs(), "workflow_dispatch", "everything", "compare")
        self.assertRejected(needs(), "workflow_dispatch", "", "compare")
        self.assertRejected(needs(), "workflow_dispatch", "auto", "render")

    def test_manual_modes_must_select_exactly_what_was_requested(self):
        full = {"backend": "true", "frontend": "true", "contract": "true", "status": "manual"}
        passed = gate.evaluate(needs(**full) | ALL_GREEN, "workflow_dispatch", "full", "compare")
        self.assertTrue(passed[0], passed[2])
        self.assertRejected(needs(backend="true", status="manual") | ALL_GREEN, "workflow_dispatch", "full", "compare")
        self.assertRejected(needs(frontend="true", status="manual") | ALL_GREEN, "workflow_dispatch", "backend", "compare")
        self.assertRejected(needs(**full) | ALL_GREEN, "workflow_dispatch", "contract", "compare")
        self.assertRejected(needs(backend="true") | ALL_GREEN, "workflow_dispatch", "backend", "compare")  # not manual
        self.assertRejected(needs(backend="true", status="manual") | ALL_GREEN, "workflow_dispatch", "auto", "compare")
        narrowed = gate.evaluate(needs(backend="true", status="manual", results={job: "success" for job in BACKEND_JOBS}),
                                 "workflow_dispatch", "backend", "compare")
        self.assertTrue(narrowed[0], narrowed[2])

    def test_candidate_status_never_passes_the_merge_gate(self):
        document = needs(status="candidates", candidates="true") | ALL_GREEN
        self.assertFalse(gate.evaluate(document, "workflow_dispatch", "auto", "candidates")[0])


class CandidateRenderingTests(unittest.TestCase):
    def test_candidate_rendering_reports_only_the_rendering(self):
        document = needs(status="candidates", candidates="true") | {"hygiene": {"result": "skipped"}}
        rendered = document | {"ui-components": {"result": "success"}}
        request = ("workflow_dispatch", "auto", "candidates")
        self.assertEqual(gate.evaluate_candidates(rendered, *request), (True, []))
        self.assertFalse(gate.evaluate_candidates(document | {"ui-components": {"result": "failure"}}, *request)[0])
        self.assertFalse(gate.evaluate_candidates(rendered | {"classify": {"result": "failure"}}, *request)[0])
        # Candidates requested, but the classification claims a merge-scope selection: inconsistent, rejected.
        self.assertFalse(gate.evaluate_candidates(with_outputs(rendered, status="classified", candidates="false"),
                                                  *request)[0])


def run_main(document, **request):
    env = {"NEEDS_JSON": document if isinstance(document, str) else json.dumps(document),
           "GATE_EVENT": request.get("event", "pull_request"), "GATE_SCOPE": request.get("scope", ""),
           "GATE_VISUAL_MODE": request.get("visual_mode", "")}
    with mock.patch.dict(os.environ, env), mock.patch("builtins.print") as printed:
        code = gate.main([])
    return code, " ".join(str(call) for call in printed.call_args_list)


class MainTests(unittest.TestCase):
    def test_main_reads_the_environment_and_exits_non_zero_on_failure(self):
        self.assertEqual(run_main(needs(backend="true"))[0], 1)
        self.assertEqual(run_main(needs())[0], 0)
        self.assertEqual(run_main("not json")[0], 1)
        self.assertEqual(run_main(with_outputs(needs(), backend=...))[0], 1)

    def test_candidate_requests_are_reported_as_candidates_even_when_classification_failed(self):
        rendered = needs(status="candidates", candidates="true") | {"hygiene": {"result": "skipped"},
                                                                     "ui-components": {"result": "success"}}
        request = {"event": "workflow_dispatch", "scope": "auto", "visual_mode": "candidates"}
        self.assertEqual(run_main(rendered, **request)[0], 0)
        code, text = run_main({"classify": {"result": "failure", "outputs": {}}}, **request)
        self.assertEqual(code, 1)
        self.assertIn("Visual baseline candidates", text)


if __name__ == "__main__":
    unittest.main()
