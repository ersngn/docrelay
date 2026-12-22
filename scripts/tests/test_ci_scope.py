"""CI-OPT-01: change classification and comparison ranges (scripts/ci_scope.py).

Expectations are written out literally here (they are never derived from ci_scope.RULES). Range tests use temporary
Git repositories, so the real ``git diff`` parsing, rename handling and merge-commit logic are exercised.
"""

import importlib.util
import re
import os
import sys
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def load(name):
    spec = importlib.util.spec_from_file_location(name, ROOT / "scripts" / f"{name}.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module  # dataclasses resolve annotations through sys.modules
    spec.loader.exec_module(module)
    return module


scope = load("ci_scope")
B, F, C = "backend", "frontend", "contract"


def scopes_of(*paths):
    return set(scope.classify_paths(list(paths)).scopes)


class PathClassificationTests(unittest.TestCase):
    """Cases 1–20 and 23 of the CI-OPT-01 brief, with literal expectations."""

    def test_01_backend_source_only(self):
        self.assertEqual(scopes_of("src/Modules/Identity/DocRelay.Identity.Domain/Accounts/AccountRules.cs"), {B})

    def test_02_backend_tests_only(self):
        self.assertEqual(scopes_of("tests/DocRelay.IntegrationTests/Messaging/TenantCommitCancellationTests.cs"), {B})
        self.assertEqual(scopes_of("tests/DocRelay.Spikes.StorageRemote/Browser/origin-evaluation.mjs"), {B})

    def test_03_frontend_portal_only(self):
        self.assertEqual(scopes_of("apps/portal/app/[locale]/page.tsx"), {F})

    def test_04_frontend_marketing_only(self):
        self.assertEqual(scopes_of("apps/marketing/content/en.ts"), {F})

    def test_05_shared_ui(self):
        self.assertEqual(scopes_of("packages/ui/src/status/statuses.ts"), {F})
        self.assertEqual(scopes_of("tests/fixtures/synthetic/ui-visual/Forms-Button-light-en-320.png"), {F})

    def test_06_backend_and_frontend(self):
        self.assertEqual(scopes_of("src/BuildingBlocks/Application/Results/Result.cs", "apps/portal/lib/guards/ports.ts"), {B, F})

    def test_07_root_readme_only(self):
        self.assertEqual(scopes_of("README.md"), set())

    def test_08_evidence_markdown_only(self):
        self.assertEqual(scopes_of("docs/evidence/P1-E.md", "docs/evidence/MKT-01/screenshots/home-en.png"), set())

    def test_09_adr_prose_only(self):
        self.assertEqual(scopes_of("docs/decisions/ADR-015-workspace-bootstrap-authorization-and-registry-prerequisite.md"), set())

    def test_10_markdown_inside_source_directories(self):
        self.assertEqual(scopes_of("src/Modules/Identity/README.md", "tests/DocRelay.Spikes.StorageRemote/README.md",
                                   "packages/ui/README.md", "apps/portal/NOTES.md"), set())

    def test_10b_markdown_that_is_an_executable_test_input(self):
        self.assertEqual(scopes_of("docs/development/RAW_SQL_INVENTORY.md"), {B})
        self.assertEqual(scopes_of("docs/architecture/storage-remote-validation-matrix.md"), {B})

    def test_11_openapi_specification(self):
        # Contract check plus its consumers: the backend route test and the frontend api-types/ui packages.
        self.assertEqual(scopes_of("docs/api/openapi.yaml"), {B, F, C})

    def test_11b_api_specification_is_a_backend_test_input(self):
        # ENT-00 (owner review): ARCH-E4 checks that the specification's gated operations equal EntitlementDimension. The
        # always-on dependency-plan validator checks only owning-story reachability, so a specification-only change must
        # run the backend; nothing else under docs/ changes scope.
        self.assertEqual(scopes_of("docs/api/API_Specification.md"), {B})
        self.assertTrue(scope.classify_path("docs/api/API_Specification.md")[1].startswith("read by the entitlement"))
        self.assertEqual(scopes_of("docs/api/API_Specification.md", "docs/api/openapi.yaml"), {B, F, C})
        for documentation in ("docs/product/PRD.md", "docs/api/Implementation_Guide.md", "docs/architecture/SAD.md",
                              "docs/api/permission_matrix.json", "docs/evidence/ENT-00.md"):
            self.assertEqual(scopes_of(documentation), set(), documentation)
        # U01 CT-1: the endpoint catalog's module column is checked against openapi.yaml by a backend test.
        self.assertEqual(scopes_of("docs/api/endpoint_catalog.csv"), {B})

    def test_12_compatibility_exception(self):
        self.assertEqual(scopes_of("docs/api/compatibility-exceptions/CR-I01-05.json"), {C})
        self.assertEqual(scopes_of("scripts/check_openapi_breaking.sh"), {C})
        self.assertEqual(scopes_of("scripts/openapi_exception_controls.py"), {C})

    def test_13_error_catalog(self):
        self.assertEqual(scopes_of("docs/api/error_catalog.json"), {B})

    def test_14_design_token_sources(self):
        self.assertEqual(scopes_of("docs/design/tokens.json"), {F})
        self.assertEqual(scopes_of("docs/design/tailwind.css"), {F})
        self.assertEqual(scopes_of("docs/design/UI_Design_System.md"), set())

    def test_15_shared_dependency_lockfile(self):
        # The backend job installs the pinned Playwright through pnpm for its browser tests.
        self.assertEqual(scopes_of("pnpm-lock.yaml"), {B, F})
        self.assertEqual(scopes_of(".nvmrc"), {B, F})
        self.assertEqual(scopes_of("apps/portal/package.json"), {B, F})
        self.assertEqual(scopes_of("apps/marketing/package.json"), {F})

    def test_16_backend_dependency_lockfiles(self):
        self.assertEqual(scopes_of("Directory.Packages.props"), {B})
        self.assertEqual(scopes_of("src/Hosts/DocRelay.Api/packages.lock.json"), {B})
        self.assertEqual(scopes_of("global.json", ".config/dotnet-tools.json", "DocRelay.slnx"), {B})

    def test_17_workflow_configuration(self):
        self.assertEqual(scopes_of(".github/workflows/ci.yml"), {B, F, C})
        self.assertEqual(scopes_of("scripts/ci_scope.py"), {B, F, C})
        self.assertEqual(scopes_of(".github/CODEOWNERS"), set())

    def test_18_19_20_deleted_renamed_and_cross_scope_paths_classify_like_any_path(self):
        # Deletions and both sides of renames reach classify_paths as plain paths (see GitRangeTests).
        self.assertEqual(scopes_of("src/Old.cs", "apps/portal/New.tsx"), {B, F})

    def test_23_unknown_paths_select_every_scope(self):
        result = scope.classify_paths(["tools/new-generator.rb"])
        self.assertEqual(set(result.scopes), {B, F, C})
        self.assertEqual(result.status, "fallback")

    def test_repository_infrastructure_inputs(self):
        # DEVX-01-T02: the development environment (packages/dev-env) starts from these two files.
        self.assertEqual(scopes_of("infra/db/bootstrap-roles.sql"), {B, F})
        self.assertEqual(scopes_of("infra/docker/compose.yaml"), {B, F})
        self.assertEqual(scopes_of("infra/db/other.sql", "infra/docker/other.yaml"), {B})
        self.assertEqual(scopes_of(".editorconfig"), {B})
        self.assertEqual(scopes_of(".gitattributes"), {B})  # it only normalizes the hash-pinned migration SQL
        self.assertEqual(scopes_of("scripts/backlog.py", "docs/backlog/progress.json", "CLAUDE.md", ".claude/rules/backend.md"), set())

    def test_every_tracked_file_is_classified_by_an_explicit_rule(self):
        files = subprocess.run(["git", "ls-files", "-z"], cwd=ROOT, check=True, capture_output=True, text=True).stdout
        unknown = [p for p in files.split("\0") if p and not scope.classify_path(p)[2]]
        self.assertEqual(unknown, [], "add an explicit rule (and a test) for these paths")

    def test_files_referenced_by_code_classify_into_the_consuming_scope(self):
        """A repository path named in backend or frontend code must select that scope, or be a reviewed exception.

        This catches the gap a wildcard documentation rule cannot: a test that starts reading, say, a docs/ file. The
        exceptions below were reviewed (CI-OPT-01): each is a comment or message that only points a reader at a document.
        """
        files = [p for p in subprocess.run(["git", "ls-files", "-z"], cwd=ROOT, check=True, capture_output=True,
                                           text=True).stdout.split("\0") if p]
        tracked = set(files)
        roots = r"(?:docs|infra|config|scripts|\.github)"
        # 1. Literal paths: "docs/api/openapi.yaml", "../../../infra/db/x.sql".
        literal = re.compile(r"(?<![\w./-])(?:\.\./)*(" + roots + r"/[\w./-]*[\w-])")
        # 2. Segment-built paths: Path.Combine(Root, "docs", "development", "RAW_SQL_INVENTORY.md").
        segments = re.compile(r'"(' + roots + r')"((?:\s*,\s*"[\w.-]+")+)')
        # 3. Template helpers: const docs = (p) => ...`../../../docs/design/${p}`...; docs("tokens.json").
        template = re.compile(r"const (\w+) = \(\w+\) =>[^\n]*?(?:\.\./)*(" + roots + r"/[\w./-]*[\w-])/\$\{\w+\}")
        consumers = {"src/": B, "tests/": B, "apps/": F, "packages/": F}
        found: dict[tuple[str, str], set[str]] = {}
        unexpected = []
        for path in files:
            consumer = next((sc for prefix, sc in consumers.items() if path.startswith(prefix)), None)
            if consumer is None or path.endswith((".md", ".png")) or path.startswith("tests/fixtures/synthetic/ui-visual/"):
                continue
            try:
                text = (ROOT / path).read_text(encoding="utf-8")
            except (UnicodeDecodeError, OSError):
                continue
            references = {(m.group(1), "literal") for m in literal.finditer(text)}
            references |= {("/".join([m.group(1), *re.findall(r'"([\w.-]+)"', m.group(2))]), "segments")
                           for m in segments.finditer(text)}
            for m in template.finditer(text):
                references.discard((m.group(2), "literal"))  # the base directory: the expanded reads below replace it
                references |= {(f"{m.group(2)}/{name}", "template")
                               for name in re.findall(r"\b" + m.group(1) + r'\("([^"]+)"\)', text)}
            for reference, kind in references:
                targets = [t for t in tracked if t == reference or t.startswith(reference.rstrip("/") + "/")]
                if not targets:
                    continue
                found.setdefault((path, reference), set()).add(kind)
                if any(consumer not in scope.classify_path(t)[0] for t in targets) and \
                        (path, reference) not in DOCUMENT_POINTERS:
                    unexpected.append((path, reference, kind))
        self.assertEqual(sorted(unexpected), [], "classify the referenced file into the consumer's scope, or review and list it")
        self.assertEqual(DOCUMENT_POINTERS - set(found), set(), "stale exceptions: remove them")
        # Negative controls, anchored on the real read expressions (not on comments that also name the files).
        self.assertIn("segments", found[("tests/DocRelay.ArchitectureTests/BackendStandardsTests.cs",
                                         "docs/development/RAW_SQL_INVENTORY.md")])
        self.assertIn("segments", found[("tests/DocRelay.IntegrationTests/Database/PostgresFixture.cs",
                                         "infra/db/bootstrap-roles.sql")])
        self.assertIn("template", found[("packages/design-tokens/test/tokens.test.mjs", "docs/design/tokens.json")])
        self.assertIn("literal", found[("packages/api-types/test/generated.test.mjs", "docs/api/openapi.yaml")])
        # ENT-00 ARCH-E4's read of the API Specification is seen and needs no exception (it classifies into the backend).
        self.assertIn("segments", found[("tests/DocRelay.ArchitectureTests/EntitlementArchitectureTests.cs",
                                         "docs/api/API_Specification.md")])

    def test_negative_control_a_backend_change_never_selects_nothing(self):
        # Mutation guard: classification of real backend inputs must never come back empty.
        for path in ("src/BuildingBlocks/Infrastructure/Persistence/TenantUnitOfWorkImpl.cs", "Directory.Build.props",
                     "infra/db/bootstrap-roles.sql", "tests/DocRelay.UnitTests/DocRelay.UnitTests.csproj"):
            self.assertIn(B, scopes_of(path), path)


# (consumer, referenced path) pairs reviewed as pointers for readers (comments or messages), not inputs.
DOCUMENT_POINTERS = {
    ("apps/marketing/.env.example", "docs/marketing/PREVIEW_DEPLOYMENT.md"),
    ("apps/marketing/lib/deploy-preflight.mjs", "docs/marketing/PREVIEW_DEPLOYMENT.md"),
    ("apps/marketing/next.config.mjs", "docs/marketing/PREVIEW_DEPLOYMENT.md"),
    # The package description names the directory its tokens are copied from (the test's reads are scanned).
    ("packages/design-tokens/package.json", "docs/design"),
    ("packages/ui/visual/check-baselines.ts", "docs/development/FRONTEND_TOOLING.md"),
    ("packages/ui/visual/playwright.config.ts", "docs/development/FRONTEND_TOOLING.md"),
    # Generated resources name their generator; the drift check (always-on hygiene) compares them with the catalog.
    ("src/BuildingBlocks/Endpoints/Resources/ProblemMessages.resx", "scripts/generate_problem_resources.py"),
    ("src/BuildingBlocks/Endpoints/Resources/ProblemMessages.tr.resx", "scripts/generate_problem_resources.py"),
    ("tests/DocRelay.ArchitectureTests/BackendStandardsTests.cs", "docs/development/BACKEND_ENGINEERING_STANDARDS.md"),
    ("tests/DocRelay.IntegrationTests/Messaging/DatabaseAlignedClock.cs", "docs/evidence/D01-TEST-INFRASTRUCTURE-RELIABILITY.md"),
    ("tests/DocRelay.IntegrationTests/Messaging/DatabaseClockAlignmentTests.cs", "docs/evidence/D01-TEST-INFRASTRUCTURE-RELIABILITY.md"),
    ("tests/DocRelay.IntegrationTests/Messaging/TestContextIsolationTests.cs", "docs/evidence/D01-TEST-INFRASTRUCTURE-RELIABILITY.md"),
    ("tests/DocRelay.Spikes.StorageRemote/Clients/ExplicitCredentials.cs", "docs/evidence/D01-REMOTE-TEST-HARNESS.md"),
    ("tests/DocRelay.Spikes.StorageRemote/OfflineTests/CredentialContainmentTests.cs", "docs/evidence/D01-REMOTE-TEST-HARNESS.md"),
    ("tests/DocRelay.Spikes.StorageScanner/Fixtures/ProviderClock.cs", "docs/evidence/D01-TEST-INFRASTRUCTURE-RELIABILITY.md"),
    ("tests/DocRelay.Spikes.StorageScanner/IamMatrixTests.cs", "docs/evidence/D01-T02.md"),
    ("tests/DocRelay.Spikes.StorageScanner/ProviderBehaviourTests.cs", "docs/development/LOCAL_ENVIRONMENT.md"),
    ("tests/Shared/TransientPortPublicationRetry.cs", "docs/evidence/D01-TEST-INFRASTRUCTURE-RELIABILITY.md"),
}


def run(cwd, *args, env=None):
    return subprocess.run(["git", *args], cwd=cwd, check=True, capture_output=True, text=True, env=env).stdout.strip()


class GitRepositoryFixture(unittest.TestCase):
    """A temporary repository with a base commit (README.md, src/A.cs, apps/portal/page.tsx); no tests of its own."""

    def setUp(self):
        self._dir = tempfile.TemporaryDirectory()
        self.repo = self._dir.name
        self.env = {**os.environ, "GIT_AUTHOR_NAME": "ci", "GIT_AUTHOR_EMAIL": "ci@example.invalid",
                    "GIT_COMMITTER_NAME": "ci", "GIT_COMMITTER_EMAIL": "ci@example.invalid"}
        run(self.repo, "init", "-q", "-b", "main", env=self.env)
        self.write("README.md", "readme\n")
        self.write("src/A.cs", "class A {}\n" * 20)
        self.write("apps/portal/page.tsx", "export {}\n" * 20)
        self.base = self.commit("base")

    def tearDown(self):
        self._dir.cleanup()

    def write(self, path, text):
        full = Path(self.repo, path)
        full.parent.mkdir(parents=True, exist_ok=True)
        full.write_text(text)

    def commit(self, message):
        run(self.repo, "add", "-A", env=self.env)
        run(self.repo, "commit", "-q", "--allow-empty", "-m", message, env=self.env)
        return run(self.repo, "rev-parse", "HEAD", env=self.env)

    def classify(self, event, **kwargs):
        return scope.classify(event, "auto", "compare", "", cwd=self.repo, **kwargs)


class GitRangeTests(GitRepositoryFixture):
    """Cases 18–22, 24 and 25 against real temporary repositories."""

    def test_18_deleted_source_file(self):
        Path(self.repo, "src/A.cs").unlink()
        self.commit("delete")
        self.assertEqual(scope.changed_paths(self.base, "HEAD", cwd=self.repo), ["src/A.cs"])
        self.assertEqual(set(self.classify("push", before=self.base).scopes), {B})

    def test_19_renamed_source_file_classifies_both_paths(self):
        run(self.repo, "mv", "src/A.cs", "src/B.cs", env=self.env)
        self.commit("rename")
        self.assertEqual(sorted(scope.changed_paths(self.base, "HEAD", cwd=self.repo)), ["src/A.cs", "src/B.cs"])

    def test_20_cross_scope_rename_selects_both_scopes(self):
        Path(self.repo, "apps/portal").mkdir(parents=True, exist_ok=True)
        run(self.repo, "mv", "src/A.cs", "apps/portal/A.cs", env=self.env)
        self.commit("move")
        self.assertEqual(set(self.classify("push", before=self.base).scopes), {B, F})

    def test_21_multi_commit_pull_request_uses_the_cumulative_merge_commit_diff(self):
        run(self.repo, "checkout", "-q", "-b", "feature", env=self.env)
        self.write("src/A.cs", "class A { int x; }\n")
        self.commit("backend")
        self.write("README.md", "docs only in the last commit\n")
        pr_head = self.commit("docs")
        run(self.repo, "checkout", "-q", "main", env=self.env)
        self.write("docs/notes.md", "main moved on\n")
        main_tip = self.commit("main docs")
        run(self.repo, "merge", "-q", "--no-ff", "-m", "merge", pr_head, env=self.env)  # what GitHub tests
        result = self.classify("pull_request", pr_head=pr_head, pr_base=main_tip)
        self.assertEqual(set(result.scopes), {B})  # the earlier backend commit is not missed
        self.assertEqual(result.status, "classified")
        self.assertTrue(result.range.startswith(main_tip))  # main's own change is not attributed to the PR

    def test_21b_pull_request_head_checkout_uses_the_merge_base(self):
        run(self.repo, "checkout", "-q", "-b", "feature", env=self.env)
        self.write("apps/portal/page.tsx", "changed\n")
        pr_head = self.commit("frontend")
        result = self.classify("pull_request", pr_head=pr_head, pr_base=self.base)
        self.assertEqual(set(result.scopes), {F})

    def test_21c_unrelated_pull_request_revision_fails_closed(self):
        result = self.classify("pull_request", pr_head="1" * 40, pr_base=self.base)
        self.assertEqual((result.status, set(result.scopes)), ("fallback", {B, F, C}))

    def test_22_main_merge_commit_push_covers_every_merged_commit(self):
        run(self.repo, "checkout", "-q", "-b", "feature", env=self.env)
        self.write("apps/portal/page.tsx", "changed\n")
        self.commit("frontend")
        self.write("src/A.cs", "changed\n")
        feature = self.commit("backend")
        run(self.repo, "checkout", "-q", "main", env=self.env)
        run(self.repo, "merge", "-q", "--no-ff", "-m", "Merge pull request", feature, env=self.env)
        self.assertEqual(set(self.classify("push", before=self.base).scopes), {B, F})

    def test_24_missing_or_invalid_before_revision_fails_closed(self):
        self.write("README.md", "docs\n")
        self.commit("docs")
        for before in ("", scope.ZERO_SHA, "deadbeef" * 5):
            result = self.classify("push", before=before)
            self.assertEqual((result.status, set(result.scopes)), ("fallback", {B, F, C}), before)
            # Rejected up front (not only by a failing git diff later), with the reason in the summary.
            self.assertIn("'before' revision", " ".join(result.notes), before)

    def test_25_empty_diff_is_not_documentation_only(self):
        self.commit("empty")
        result = self.classify("push", before=self.base)
        self.assertEqual((result.status, set(result.scopes)), ("fallback", {B, F, C}))

    def test_docs_only_push_selects_no_scope(self):
        self.write("README.md", "docs\n")
        self.write("docs/decisions/ADR-999.md", "adr\n")
        self.commit("docs")
        result = self.classify("push", before=self.base)
        self.assertEqual((result.status, set(result.scopes)), ("classified", set()))

    def test_manual_auto_mode_compares_with_origin_main(self):
        run(self.repo, "update-ref", "refs/remotes/origin/main", self.base, env=self.env)
        run(self.repo, "checkout", "-q", "-b", "feature", env=self.env)
        self.write("src/A.cs", "changed\n")
        self.commit("backend")
        self.assertEqual(set(scope.classify("workflow_dispatch", "auto", "compare", "", cwd=self.repo).scopes), {B})

    def test_manual_auto_mode_without_origin_main_fails_closed(self):
        result = scope.classify("workflow_dispatch", "auto", "compare", "", cwd=self.repo)
        self.assertEqual((result.status, set(result.scopes)), ("fallback", {B, F, C}))

    def test_unrelated_histories_fail_closed_with_a_reason(self):
        # No merge base: git merge-base fails; the classification must fall back, not crash without outputs.
        run(self.repo, "checkout", "-q", "--orphan", "other", env=self.env)
        run(self.repo, "rm", "-rfq", ".", env=self.env)
        self.write("README.md", "unrelated\n")
        other = self.commit("unrelated root")
        run(self.repo, "update-ref", "refs/remotes/origin/main", self.base, env=self.env)
        for result in (scope.classify("workflow_dispatch", "auto", "compare", "", cwd=self.repo),
                       self.classify("pull_request", pr_head=other, pr_base=self.base)):
            self.assertEqual((result.status, set(result.scopes)), ("fallback", {B, F, C}))
            self.assertIn("git merge-base failed", " ".join(result.notes))

    def test_file_names_are_never_interpreted(self):
        weird = "src/$(touch pwned); `x` |y|.cs"
        self.write(weird, "x\n")
        self.commit("weird")
        result = self.classify("push", before=self.base)
        self.assertEqual(set(result.scopes), {B})
        self.assertFalse(Path(self.repo, "pwned").exists())
        self.assertNotIn("\n", result.outputs()["reasons"])


class ContractBaselineTests(GitRepositoryFixture):
    """Owner review §4: the contract check compares against the classification's baseline, never the candidate itself."""

    def baseline(self, event, **kwargs):
        return scope.contract_baseline(event, kwargs.get("before", ""), kwargs.get("pr_head", ""),
                                       kwargs.get("pr_base", ""), cwd=self.repo)

    def test_pull_request_merge_commit_uses_its_first_parent_not_the_event_base(self):
        run(self.repo, "checkout", "-q", "-b", "feature", env=self.env)
        self.write("docs/api/openapi.yaml", "openapi: 3.1.0\n")
        pr_head = self.commit("contract")
        run(self.repo, "checkout", "-q", "main", env=self.env)
        self.write("README.md", "main moved after the event\n")
        main_tip = self.commit("main")
        run(self.repo, "merge", "-q", "--no-ff", "-m", "merge", pr_head, env=self.env)
        # The event payload's base (self.base) is stale; the tested merge commit was built on main_tip.
        self.assertEqual(self.baseline("pull_request", pr_head=pr_head, pr_base=self.base)[0], main_tip)
        result = self.classify("pull_request", pr_head=pr_head, pr_base=self.base)
        self.assertEqual((result.contract_base, result.contract_base_status), (main_tip, "resolved"))
        self.assertEqual(result.range.split("..")[0], result.contract_base)  # scope and contract agree

    def test_pull_request_head_checkout_uses_the_merge_base(self):
        run(self.repo, "checkout", "-q", "-b", "feature", env=self.env)
        self.write("src/A.cs", "changed\n")
        self.commit("one")
        self.write("src/A.cs", "changed again\n")
        pr_head = self.commit("two")
        self.assertEqual(self.baseline("pull_request", pr_head=pr_head, pr_base=self.base)[0], self.base)

    def test_push_uses_before_including_multi_commit_pushes(self):
        self.write("src/A.cs", "one\n")
        self.commit("one")
        self.write("src/A.cs", "two\n")
        self.commit("two")
        self.assertEqual(self.baseline("push", before=self.base)[0], self.base)  # not HEAD~1

    def test_missing_invalid_or_self_baselines_are_unresolved(self):
        self.write("README.md", "x\n")
        head = self.commit("x")
        for before in ("", scope.ZERO_SHA, "deadbeef" * 5, head):
            base, why = self.baseline("push", before=before)
            self.assertEqual(base, "", (before, why))
        result = self.classify("push", before=scope.ZERO_SHA)
        self.assertEqual((result.contract_base, result.contract_base_status), ("", "unresolved"))
        self.assertIn("contract baseline UNRESOLVED", " ".join(result.notes))
        self.assertEqual(result.outputs()["contract_base_status"], "unresolved")
        self.assertEqual(self.baseline("pull_request", pr_head="1" * 40, pr_base=self.base)[0], "")

    def test_manual_runs_use_the_merge_base_or_on_main_the_first_parent(self):
        run(self.repo, "update-ref", "refs/remotes/origin/main", self.base, env=self.env)
        run(self.repo, "checkout", "-q", "-b", "feature", env=self.env)
        self.write("src/A.cs", "changed\n")
        self.commit("feature")
        self.assertEqual(self.baseline("workflow_dispatch")[0], self.base)
        for mode in ("auto", "full", "contract"):
            result = scope.classify("workflow_dispatch", mode, "compare", "", cwd=self.repo)
            self.assertEqual((result.contract_base, result.contract_base_status), (self.base, "resolved"), mode)
        # A run on main itself: the merge base IS the candidate; the first parent is the baseline instead.
        run(self.repo, "checkout", "-q", "main", env=self.env)
        self.write("README.md", "on main\n")
        main_head = self.commit("main change")
        run(self.repo, "update-ref", "refs/remotes/origin/main", main_head, env=self.env)
        base, why = self.baseline("workflow_dispatch")
        self.assertEqual(base, self.base)
        self.assertNotEqual(base, main_head)
        self.assertIn("first parent", why)

    def test_a_parentless_candidate_on_main_is_unresolved(self):
        run(self.repo, "update-ref", "refs/remotes/origin/main", self.base, env=self.env)  # HEAD is the root commit
        self.assertEqual(self.baseline("workflow_dispatch")[0], "")

    def test_unrelated_histories_leave_the_baseline_unresolved(self):
        run(self.repo, "checkout", "-q", "--orphan", "other", env=self.env)
        run(self.repo, "rm", "-rfq", ".", env=self.env)
        self.write("README.md", "unrelated\n")
        self.commit("unrelated root")
        run(self.repo, "update-ref", "refs/remotes/origin/main", self.base, env=self.env)
        self.assertEqual(self.baseline("workflow_dispatch"), ("", "git merge-base failed (1)"))

    def test_candidate_rendering_has_no_contract_baseline(self):
        result = scope.classify("workflow_dispatch", "auto", "candidates", "", cwd=self.repo)
        self.assertEqual((result.contract_base, result.contract_base_status), ("", "not-applicable"))

    def _check_script(self, base):
        """Run check_openapi_breaking.sh in the temporary repository with a fake curl (no network).

        Returns (exit code, stderr, download attempted). The fake curl records its call outside the repository, so an
        attempted download proves the base was accepted; a refused base never reaches it.
        """
        tools = tempfile.TemporaryDirectory()
        self.addCleanup(tools.cleanup)
        marker = Path(tools.name, "curl-called")
        curl = Path(tools.name, "curl")
        curl.write_text(f"#!/bin/sh\ntouch '{marker}'\nexit 42\n")
        curl.chmod(0o755)
        env = {**self.env, "PATH": f"{tools.name}:{os.environ['PATH']}", "OASDIFF_CACHE": str(Path(tools.name, "cache"))}
        completed = subprocess.run(["bash", str(ROOT / "scripts" / "check_openapi_breaking.sh"), base], cwd=self.repo,
                                   env=env, capture_output=True, text=True)
        return completed.returncode, completed.stderr, marker.exists()

    def test_breaking_check_refuses_the_candidate_itself_or_a_non_commit_without_downloading(self):
        self.write("docs/api/openapi.yaml", "openapi: 3.1.0\n")
        head = self.commit("spec")
        for base in (head, "HEAD", "deadbeef" * 5):
            code, stderr, downloaded = self._check_script(base)
            self.assertEqual((code, downloaded), (2, False), (base, stderr))
        self.assertIn("is the candidate commit itself", self._check_script("HEAD")[1])

    def test_breaking_check_accepts_a_distinct_base_or_a_modified_working_tree(self):
        self.write("docs/api/openapi.yaml", "openapi: 3.1.0\n")
        spec_base = self.commit("spec")
        # A base that predates the spec: the existing, legitimate "spec introduced" path (exit 0, nothing to compare).
        code, stderr, downloaded = self._check_script(self.base)
        self.assertEqual((code, downloaded), (0, False), stderr)
        self.assertIn("has no docs/api/openapi.yaml; nothing to compare", stderr)
        self.write("docs/api/openapi.yaml", "openapi: 3.1.0\ninfo: {}\n")
        head = self.commit("spec change")
        self.assertTrue(self._check_script(spec_base)[2])  # distinct base: accepted, the comparison tool is fetched
        Path(self.repo, "docs/api/openapi.yaml").write_text("openapi: 3.1.0\ninfo: {title: x}\n")
        self.assertTrue(self._check_script(head)[2])  # base = HEAD but the candidate is the modified working tree


class ManualModeTests(unittest.TestCase):
    """Cases 26–29 and input validation."""

    def test_26_manual_backend(self):
        result = scope.classify("workflow_dispatch", "backend", "compare", "")
        self.assertEqual((result.status, set(result.scopes)), ("manual", {B}))

    def test_27_manual_frontend(self):
        self.assertEqual(set(scope.classify("workflow_dispatch", "frontend", "compare", "").scopes), {F})

    def test_28_manual_full(self):
        self.assertEqual(set(scope.classify("workflow_dispatch", "full", "compare", "").scopes), {B, F, C})

    def test_29_visual_candidates_select_no_merge_scope(self):
        result = scope.classify("workflow_dispatch", "auto", "candidates", "Forms/Button")
        self.assertEqual((result.status, result.candidates, set(result.scopes)), ("candidates", True, set()))
        self.assertEqual(result.outputs()["candidates"], "true")

    def test_conflicting_or_unsupported_inputs_fail_classification(self):
        for args in (("workflow_dispatch", "backend", "candidates", ""),   # candidates render the UI only
                     ("workflow_dispatch", "full", "candidates", ""),
                     ("workflow_dispatch", "auto", "compare", "Forms"),    # visual_grep without candidates
                     ("workflow_dispatch", "everything", "compare", ""),   # unknown mode
                     ("workflow_dispatch", "auto", "render", ""),          # unknown visual mode
                     ("pull_request", "backend", "compare", "")):         # manual inputs on a PR
            with self.assertRaises(ValueError, msg=str(args)):
                scope.classify(*args)

    def test_30_invalid_inputs_exit_non_zero_and_write_no_outputs(self):
        with tempfile.NamedTemporaryFile("r", suffix=".out") as out:
            code = scope.main(["--event", "workflow_dispatch", "--mode", "backend", "--visual-mode", "candidates",
                               "--github-output", out.name])
            self.assertEqual(code, 2)
            self.assertEqual(Path(out.name).read_text(), "")


if __name__ == "__main__":
    unittest.main()
