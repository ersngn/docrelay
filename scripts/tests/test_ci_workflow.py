"""CI-OPT-01: the workflow and the gate agree, and the workflow keeps its security properties.

Standard library only (no YAML parser in CI): the checks read the job blocks of .github/workflows/ci.yml as text. They
complement, not replace, GitHub's own workflow validation (and actionlint when available locally).
"""

import importlib.util
import re
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")


def load(name):
    spec = importlib.util.spec_from_file_location(name, ROOT / "scripts" / f"{name}.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


gate = load("ci_gate")


def jobs():
    body = WORKFLOW.split("\njobs:\n", 1)[1]
    parts = re.split(r"^  ([a-z0-9-]+):\n", body, flags=re.M)
    return {parts[i]: parts[i + 1] for i in range(1, len(parts), 2)}


JOBS = jobs()


class WorkflowGateAgreementTests(unittest.TestCase):
    def test_the_gate_covers_every_check_job_and_nothing_else(self):
        self.assertEqual(set(JOBS) - {"classify", "gate"}, set(gate.REQUIREMENTS))

    def test_every_scoped_job_runs_exactly_when_its_scope_is_selected(self):
        for job, flag in gate.REQUIREMENTS.items():
            if flag is None:
                continue
            match = re.search(r"^    if: (.+)$", JOBS[job], flags=re.M)
            self.assertIsNotNone(match, job)
            expected = f"needs.classify.outputs.{flag} == 'true'"
            if job == "ui-components":
                expected += " || needs.classify.outputs.candidates == 'true'"
            self.assertEqual(match.group(1), expected, job)
            self.assertRegex(JOBS[job], r"(?m)^    needs: classify$", job)

    def test_hygiene_does_not_depend_on_the_classification(self):
        self.assertNotIn("needs:", JOBS["hygiene"])

    def test_the_gate_always_runs_after_every_job(self):
        gate_job = JOBS["gate"]
        self.assertRegex(gate_job, r"(?m)^    if: always\(\)$")  # never skipped: a skipped check counts as passing
        needs = re.search(r"^    needs: \[(.+)\]$", gate_job, flags=re.M).group(1).split(", ")
        self.assertEqual(set(needs), set(gate.REQUIREMENTS) | {"classify"})
        self.assertIn("NEEDS_JSON: ${{ toJSON(needs) }}", gate_job)

    def test_candidate_rendering_and_narrowed_runs_never_produce_the_merge_check(self):
        name = re.search(r"^    name: (.+)$", JOBS["gate"], flags=re.M).group(1)
        self.assertEqual(name, "${{ (github.event_name == 'workflow_dispatch' && inputs.visual_mode == 'candidates') && "
                               "'Visual candidates (not merge evidence)' || ((github.event_name == 'workflow_dispatch' && "
                               "inputs.scope != 'auto' && inputs.scope != 'full' && inputs.scope != '') && "
                               "'CI gate (manual narrowed run, not merge evidence)' || 'CI gate') }}")

    def test_pushes_to_main_never_cancel_each_other(self):
        self.assertIn("group: ci-${{ github.event_name == 'push' && github.sha || github.ref }}", WORKFLOW)


class WorkflowSecurityTests(unittest.TestCase):
    def test_least_privilege_and_no_pull_request_target(self):
        self.assertIn("permissions:\n  contents: read\n", WORKFLOW)
        self.assertNotIn("pull_request_target", WORKFLOW)
        self.assertNotIn("secrets.", WORKFLOW)
        self.assertNotIn("id-token: write", WORKFLOW)

    def test_every_action_is_pinned_to_a_commit_sha(self):
        uses = re.findall(r"uses: (\S+)", WORKFLOW)
        self.assertTrue(uses)
        for action in uses:
            self.assertRegex(action, r"^[\w.-]+/[\w./-]+@[0-9a-f]{40}$", action)

    def test_every_checkout_drops_its_credentials(self):
        checkouts = WORKFLOW.count("uses: actions/checkout@")
        self.assertEqual(checkouts, WORKFLOW.count("persist-credentials: false"))

    def test_every_job_has_a_timeout(self):
        for job, block in JOBS.items():
            self.assertRegex(block, r"(?m)^    timeout-minutes: \d+$", job)

    def test_untrusted_inputs_reach_the_classifier_only_through_the_environment(self):
        run = JOBS["classify"].split("run: >-", 1)[1]
        self.assertNotIn("${{", run)
        self.assertIn('--visual-grep="$VISUAL_GREP"', run)  # a grep starting with "-" is a value, not an option


class WorkflowTestPreservationTests(unittest.TestCase):
    def test_remote_aws_stays_excluded_and_offline_storage_regression_runs_in_backend(self):
        self.assertIn('--filter-not-trait "Category=RemoteAws"', JOBS["backend"])
        self.assertIn("node tests/DocRelay.Spikes.StorageRemote/Browser/origin-evaluation.mjs", JOBS["backend"])
        self.assertNotIn("origin-evaluation.mjs", JOBS["portal-e2e"])
        self.assertIn("pnpm --filter @docrelay/portal exec playwright install chromium", JOBS["backend"])
        self.assertIn("if: ${{ !cancelled() && steps.build.outcome == 'success' }}", JOBS["backend"])

    def test_every_existing_check_is_still_present(self):
        for step in ("python3 scripts/check_repo_hygiene.py", "python3 -m unittest discover -s scripts/tests -p 'test_*.py'",
                     "python3 scripts/backlog.py validate", "python3 scripts/check_dependency_plan.py",
                     "python3 scripts/generate_problem_resources.py --check", 'scripts/check_openapi_breaking.sh "${base}"',
                     "python3 scripts/openapi_exception_controls.py", "dotnet restore DocRelay.slnx --locked-mode",
                     "dotnet build DocRelay.slnx -c Release --no-restore", "pnpm install --frozen-lockfile", "pnpm verify",
                     "pnpm --filter @docrelay/marketing test:e2e", "pnpm --filter @docrelay/portal test:e2e",
                     "pnpm --filter @docrelay/ui test:stories", "node visual/check-baselines.ts",
                     "pnpm --filter @docrelay/ui test:visual"):
            self.assertIn(step, WORKFLOW, step)

    def test_visual_tiers_are_unchanged(self):
        self.assertIn("FULL_MATRIX: ${{ github.event_name != 'pull_request' || !github.event.pull_request.draft }}",
                      JOBS["ui-components"])


if __name__ == "__main__":
    unittest.main()
