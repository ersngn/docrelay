"""CI-OPT-01: the workflow and the gate agree, and the workflow keeps its security properties.

Standard library only (no YAML parser in CI): the checks read the job blocks of .github/workflows/ci.yml as text. They
complement, not replace, GitHub's own workflow validation (and actionlint when available locally).
"""

import importlib.util
import json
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


def evaluate_gate_name(event, scope, visual_mode):
    """Evaluate the gate's name expression as GitHub does: && and || return operands; '' is falsy.

    Only the tokens this expression may use are accepted, so the test fails (instead of guessing) if it changes shape.
    """
    expression = re.search(r"^    name: \$\{\{ (.+) \}\}$", JOBS["gate"], flags=re.M).group(1)
    tokens = re.findall(r"'[^']*'|&&|\|\||==|!=|\(|\)|,|[A-Za-z_][\w.]*", expression)
    # Every character outside the tokens must be whitespace: nothing in the expression goes unvalidated.
    assert re.sub(r"'[^']*'|&&|\|\||==|!=|\(|\)|,|[A-Za-z_][\w.]*", "", expression).strip() == "", expression
    allowed = {"github.event_name", "inputs.scope", "inputs.visual_mode", "format"}
    python = []
    for token in tokens:
        if token.startswith("'") or token in ("(", ")", ",", "==", "!="):
            python.append(token)
        elif token == "&&":
            python.append(" and ")
        elif token == "||":
            python.append(" or ")
        elif token in allowed:
            python.append({"github.event_name": "event", "inputs.scope": "scope",
                           "inputs.visual_mode": "visual_mode", "format": "fmt"}[token])
        else:
            raise AssertionError(f"unexpected token {token!r} in the gate name expression")
    fmt = lambda template, *values: template.format(*values)  # noqa: E731 (GitHub's format(): {0}, {1}, ...)
    return eval("".join(python), {"__builtins__": {}},  # tokens validated above
                {"event": Ci(event), "scope": Ci(scope), "visual_mode": Ci(visual_mode), "fmt": fmt})


class Ci(str):
    """A context value with GitHub's case-insensitive string == and != (Python tries a str subclass's reflected
    __eq__/__ne__ first, so `'literal' == Ci(value)` also uses it). Truthiness and format() stay those of str."""

    def __eq__(self, other):
        return isinstance(other, str) and self.lower() == other.lower()

    def __ne__(self, other):
        return not self.__eq__(other)

    __hash__ = str.__hash__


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

    def test_gate_check_identity_for_every_event_and_manual_input(self):
        # Owner review §3: 'CI gate' only for automatic runs; every manual run and candidate rendering has its own name.
        expected = {("pull_request", "", ""): "CI gate", ("push", "", ""): "CI gate"}
        for scope in ("auto", "full", "backend", "frontend", "contract"):
            expected[("workflow_dispatch", scope, "compare")] = f"CI gate (manual {scope})"
            expected[("workflow_dispatch", scope, "candidates")] = "Visual candidates (not merge evidence)"
        expected[("workflow_dispatch", "", "compare")] = "CI gate (manual auto)"  # API dispatch without inputs
        expected[("WORKFLOW_DISPATCH", "full", "compare")] = "CI gate (manual full)"  # GitHub compares case-insensitively
        for (event, scope, visual_mode), name in expected.items():
            self.assertEqual(evaluate_gate_name(event, scope, visual_mode), name, (event, scope, visual_mode))
        manual = [n for (event, _, _), n in expected.items() if event == "workflow_dispatch"]
        self.assertNotIn("CI gate", manual)
        self.assertEqual({n for n in expected.values() if n == "CI gate"}, {"CI gate"})

    def test_gate_receives_the_run_request_for_consistency_checks(self):
        gate_job = JOBS["gate"]
        self.assertIn("GATE_EVENT: ${{ github.event_name }}", gate_job)
        self.assertIn("GATE_SCOPE: ${{ github.event_name == 'workflow_dispatch' && (inputs.scope || 'auto') || '' }}", gate_job)
        self.assertIn("GATE_VISUAL_MODE: ${{ github.event_name == 'workflow_dispatch' && (inputs.visual_mode || 'compare') || '' }}",
                      gate_job)
        self.assertIn("needs.classify.outputs.candidates == 'true'", JOBS["ui-components"])

    def test_contract_job_uses_the_classified_baseline_and_fails_without_one(self):
        contract = JOBS["contract"]
        self.assertIn("CONTRACT_BASE: ${{ needs.classify.outputs.contract_base }}", contract)
        self.assertIn("CONTRACT_BASE_STATUS: ${{ needs.classify.outputs.contract_base_status }}", contract)
        self.assertIn('if [[ "${CONTRACT_BASE_STATUS}" != "resolved" || ! "${CONTRACT_BASE}" =~ ^[0-9a-f]{40}$ ]]; then',
                      contract)
        self.assertIn('scripts/check_openapi_breaking.sh "${CONTRACT_BASE}"', contract)
        # The event payload's base or before revision (and the origin/main fallback) no longer decide the baseline.
        for removed in ("pull_request.base.sha", "github.event.before", 'base="origin/main"'):
            self.assertNotIn(removed, contract)
        self.assertIn("contract_base_status: ${{ steps.scope.outputs.contract_base_status }}", JOBS["classify"])
        self.assertIn("        if: ${{ !cancelled() }}\n        run: python3 scripts/openapi_exception_controls.py", contract)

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

    def test_the_architecture_tests_also_run_in_debug_under_the_condition_of_the_test_step(self):
        # ADR019-T01 (OD-6, matrix row M46): one step per configuration; neither hides the other or may fail silently.
        steps = re.split(r"^      - ", JOBS["backend"], flags=re.M)
        for command in ('dotnet test --solution DocRelay.slnx -c Release --no-build --filter-not-trait "Category=RemoteAws"',
                        "dotnet test --project tests/DocRelay.ArchitectureTests -c Debug --no-restore"):
            found = [step for step in steps if f"        run: {command}\n" in step]
            self.assertEqual(1, len(found), command)
            self.assertIn("        if: ${{ !cancelled() && steps.build.outcome == 'success' }}\n", found[0], command)
            self.assertNotIn("continue-on-error", found[0], command)

    def test_every_existing_check_is_still_present(self):
        for step in ("python3 scripts/check_repo_hygiene.py", "python3 -m unittest discover -s scripts/tests -p 'test_*.py'",
                     "python3 scripts/backlog.py validate", "python3 scripts/check_dependency_plan.py",
                     "python3 scripts/generate_problem_resources.py --check", 'scripts/check_openapi_breaking.sh "${CONTRACT_BASE}"',
                     "python3 scripts/openapi_exception_controls.py", "dotnet restore DocRelay.slnx --locked-mode",
                     "dotnet build DocRelay.slnx -c Release --no-restore", "pnpm install --frozen-lockfile", "pnpm verify",
                     "pnpm --filter @docrelay/marketing test:e2e", "pnpm --filter @docrelay/portal test:e2e",
                     "pnpm --filter @docrelay/ui test:stories", "node visual/check-baselines.ts",
                     "pnpm --filter @docrelay/ui test:visual"):
            self.assertIn(step, WORKFLOW, step)

    def test_visual_tiers_are_unchanged(self):
        self.assertIn("FULL_MATRIX: ${{ github.event_name != 'pull_request' || !github.event.pull_request.draft }}",
                      JOBS["ui-components"])

    def test_identity_e2e_admission_is_exactly_the_approved_development_configuration(self):
        # T02-T03: the real Templates journeys need the admission pool; the job may only repeat the owner-approved
        # development values (the API's appsettings.Development.json), never tune or extend them.
        def flatten(node, prefix=""):
            if isinstance(node, dict):
                for key, value in node.items():
                    yield from flatten(value, f"{prefix}__{key}" if prefix else key)
            else:
                yield prefix, str(node)

        api = ROOT / "src" / "Hosts" / "DocRelay.Api"
        settings = json.loads((api / "appsettings.Development.json").read_text(encoding="utf-8"))
        expected = dict(flatten({"Admission": settings["Admission"], "Templates": settings["Templates"]}))
        job = JOBS["identity-e2e"]
        # Every mention anywhere in the workflow, in any form (step env, job env, a write to $GITHUB_ENV, another job):
        # exactly the expected keys, each once.
        # .NET configuration keys are case-insensitive and also accept ":" (environment, $GITHUB_ENV or command line).
        mentioned = re.findall(r"(?:admission|templates)(?:(?:__|:)[a-z0-9]+(?:_[a-z0-9]+)*)+", WORKFLOW, flags=re.I)
        self.assertEqual(sorted(expected), sorted(mentioned))
        step = job.split("      - name: Start the API\n", 1)[1].split("\n      - name: ", 1)[0]
        found = {key: value.strip().strip('"').strip("'") for key, value in re.findall(r"^\s+((?:Admission|Templates)__[A-Za-z0-9_]+):(.*)$", step, flags=re.M)}
        self.assertEqual(expected, found)
        # The API keeps the Production environment (no appsettings.Development.json, no development behaviour).
        job_env = job.split("\n    steps:\n", 1)[0]
        for variable in ("ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT"):
            self.assertNotIn(variable, step)
            self.assertNotIn(variable, job_env)
        self.assertNotIn("ASPNETCORE_ENVIRONMENT", WORKFLOW)
        self.assertNotRegex(job, r"DOTNET_ENVIRONMENT=[^\n]*GITHUB_ENV")

if __name__ == "__main__":
    unittest.main()
