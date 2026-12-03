"""CI-OPT-01: the aggregate CI gate's truth table (scripts/ci_gate.py), with negative controls."""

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
JOBS = ["hygiene", "contract", "backend", "frontend", "marketing-e2e", "portal-e2e", "ui-components"]
FRONTEND_JOBS = ["frontend", "marketing-e2e", "portal-e2e", "ui-components"]


def needs(backend="false", frontend="false", contract="false", status="classified", classify_result="success", results=None):
    """A toJSON(needs) document: every job skipped unless given, hygiene succeeded by default."""
    document = {"classify": {"result": classify_result,
                             "outputs": {"backend": backend, "frontend": frontend, "contract": contract, "status": status}}}
    for job in JOBS:
        document[job] = {"result": "skipped", "outputs": {}}
    document["hygiene"]["result"] = "success"
    for job, result in (results or {}).items():
        document[job]["result"] = result
    return document


class GateTruthTableTests(unittest.TestCase):
    def assertGate(self, document, passed):
        self.assertEqual(gate.evaluate(document)[0], passed, gate.evaluate(document)[2])

    def test_required_and_successful_passes(self):
        self.assertGate(needs(backend="true") | {"backend": {"result": "success"}}, True)

    def test_required_and_failed_fails(self):
        self.assertGate(needs(backend="true") | {"backend": {"result": "failure"}}, False)

    def test_required_and_cancelled_fails(self):
        self.assertGate(needs(frontend="true", results={job: "success" for job in FRONTEND_JOBS})
                        | {"portal-e2e": {"result": "cancelled"}}, False)

    def test_required_and_unexpectedly_skipped_fails(self):
        # Negative control: a wrong job condition that skips a selected job must never pass silently.
        self.assertGate(needs(backend="true"), False)
        self.assertGate(needs(contract="true"), False)

    def test_irrelevant_and_skipped_passes(self):
        self.assertGate(needs(), True)  # documentation-only: only the repository checks ran

    def test_hygiene_is_always_required(self):
        self.assertGate(needs() | {"hygiene": {"result": "skipped"}}, False)
        self.assertGate(needs() | {"hygiene": {"result": "failure"}}, False)

    def test_classification_failure_fails_even_if_every_job_passed(self):
        all_green = {job: {"result": "success"} for job in JOBS}
        self.assertGate(needs(classify_result="failure") | all_green, False)
        self.assertGate(needs(classify_result="cancelled") | all_green, False)
        self.assertGate(needs(status="") | all_green, False)
        self.assertGate(needs(status="candidates") | all_green, False)  # candidate rendering is never merge evidence

    def test_conservative_fallback_passes_only_when_every_job_ran_and_succeeded(self):
        everything = {"backend": "true", "frontend": "true", "contract": "true", "status": "fallback"}
        self.assertGate(needs(**everything) | {job: {"result": "success"} for job in JOBS}, True)
        self.assertGate(needs(**everything) | {job: {"result": "success"} for job in JOBS} | {"ui-components": {"result": "skipped"}}, False)

    def test_a_job_that_ran_although_not_required_must_not_fail(self):
        self.assertGate(needs() | {"frontend": {"result": "failure"}}, False)
        self.assertGate(needs() | {"frontend": {"result": "success"}}, True)

    def test_missing_job_entries_fail(self):
        document = needs()
        del document["portal-e2e"]
        self.assertGate(document, False)
        self.assertGate({}, False)

    def test_candidate_rendering_reports_only_the_rendering_and_never_passes_the_merge_gate(self):
        document = needs(status="candidates") | {"hygiene": {"result": "skipped"}}
        rendered = document | {"ui-components": {"result": "success"}}
        self.assertFalse(gate.evaluate(rendered)[0])  # never merge evidence
        self.assertEqual(gate.evaluate_candidates(rendered), (True, []))
        self.assertFalse(gate.evaluate_candidates(document | {"ui-components": {"result": "failure"}})[0])
        self.assertFalse(gate.evaluate_candidates(rendered | {"classify": {"result": "failure"}})[0])
        with mock.patch.dict(os.environ, {"NEEDS_JSON": json.dumps(rendered)}):
            self.assertEqual(gate.main([]), 0)
        with mock.patch.dict(os.environ, {"NEEDS_JSON": json.dumps(document)}):  # rendering skipped
            self.assertEqual(gate.main([]), 1)
        # Invalid candidates inputs: the classification failed and wrote no status; still a failed candidates check.
        failed = {"classify": {"result": "failure", "outputs": {}}}
        with mock.patch.dict(os.environ, {"NEEDS_JSON": json.dumps(failed), "CANDIDATES_REQUESTED": "true"}), \
                mock.patch("builtins.print") as printed:
            self.assertEqual(gate.main([]), 1)
        self.assertIn("Visual baseline candidates", str(printed.call_args_list[0]))

    def test_main_reads_needs_json_and_exits_non_zero_on_failure(self):
        with mock.patch.dict(os.environ, {"NEEDS_JSON": json.dumps(needs(backend="true"))}):
            self.assertEqual(gate.main([]), 1)
        with mock.patch.dict(os.environ, {"NEEDS_JSON": json.dumps(needs())}):
            self.assertEqual(gate.main([]), 0)
        with mock.patch.dict(os.environ, {"NEEDS_JSON": "not json"}):
            self.assertEqual(gate.main([]), 1)


if __name__ == "__main__":
    unittest.main()
