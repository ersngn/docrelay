"""BACKLOG-REPLAN-01: execution plan, shared resolver and deterministic selector (docs/evidence/BACKLOG-REPLAN-01.md §11).

Fixtures are copies of the repository's real records (backlog, API Specification, decisions, evidence) in a temporary
directory, edited per test; their two progress records come from the design baseline (BACKLOG-TEST-01).
Default-branch behaviour is tested against temporary git repositories. Test names carry the design ids (T-01..T-33,
T-17b, T-19b) and the owner's verification items (OV-1..OV-18).
"""
import copy
import csv
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

SCRIPTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(SCRIPTS))
import backlog as bl  # noqa: E402
import check_dependency_plan as cdp  # noqa: E402
import execution_plan as ep  # noqa: E402

ROOT = cdp.ROOT
ADR018 = "docs/decisions/ADR-018-execution-plan-selection.md"
ADR019 = "docs/decisions/ADR-019-module-graph-contracts-cycles.md"
COPY = ["docs/backlog", "docs/api/API_Specification.md", "docs/decisions", "docs/evidence", "docs/billing/PAY-01.md"]
OLD_FIELDS = ["id", "title", "phase", "eligibleMvp", "story", "dependencies", "missingDependencies", "ownerGate",
              "ownerGateApproved", "blockedReason", "criteria", "requirements", "screens", "operations", "tests", "tasks"]
ACCEPTED_FORM = "**Accepted** by the owner on 2026-12-12."  # the only form that activates the plan (fully_accepted)
GIT_ENV = {**os.environ, "GIT_AUTHOR_NAME": "fixture", "GIT_AUTHOR_EMAIL": "fixture@example.invalid",
           "GIT_COMMITTER_NAME": "fixture", "GIT_COMMITTER_EMAIL": "fixture@example.invalid", "GIT_CONFIG_NOSYSTEM": "1"}


BASELINE = "a6789f7"  # the design baseline (main before BACKLOG-REPLAN-01). T-01 and T-27 read it from git history:
# they need a full clone (the CI hygiene job uses fetch-depth 0); in a shallow clone they error rather than pass.


def merged(_commit):
    return True


def at_baseline(path):
    return subprocess.run(["git", "-C", str(ROOT), "show", f"{BASELINE}:{path}"], capture_output=True, text=True, check=True).stdout


# BACKLOG-TEST-01: the scenario fixtures start from the progress records at the design baseline (byte-identical to those
# at the plan's activation, b258546), not from today's. A later real completion, blocker or gate approval must not change
# the state these scenarios construct. Tests of the real records read ROOT and are unaffected.
PINNED_RECORDS = ("progress.json", "amendment_progress.json")


def baseline_bytes(path):
    return subprocess.run(["git", "-C", str(ROOT), "show", f"{BASELINE}:{path}"], capture_output=True, check=True).stdout


def old_validator(root):
    """The validator module exactly as it was at the design baseline, bound to a fixture root."""
    namespace = {"__name__": "old_validator", "__file__": str(Path(root) / "scripts" / "check_dependency_plan.py")}
    exec(compile(at_baseline("scripts/check_dependency_plan.py"), "old_validator", "exec"), namespace)  # noqa: S102
    return namespace


# ---------------------------------------------------------------------------------------------------------------------
# Fixture helpers
# ---------------------------------------------------------------------------------------------------------------------

class Fixture:
    """A copy of today's records, except the two progress records, which are the design baseline's (BACKLOG-TEST-01).
    `accept_plan()` makes ADR-018 Accepted (the post-activation state)."""

    def __init__(self, root: Path, source: Path = ROOT):
        self.root = root
        self.merge_commit = "abcdef1"  # what fixture completions cite; make_repo sets a real commit
        for rel in COPY:
            src, dst = source / rel, root / rel
            dst.parent.mkdir(parents=True, exist_ok=True)
            (shutil.copytree if src.is_dir() else shutil.copy2)(src, dst)
        for name in PINNED_RECORDS:  # BACKLOG-TEST-01: the baseline records, never the live ones
            self.path(f"docs/backlog/{name}").write_bytes(baseline_bytes(f"docs/backlog/{name}"))

    @property
    def src(self):
        return cdp.FileSource(self.root)

    def path(self, rel):
        return self.root / rel

    def json(self, name):
        return json.loads(self.path(f"docs/backlog/{name}").read_text(encoding="utf-8"))

    def write_json(self, name, data):
        self.path(f"docs/backlog/{name}").write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    def edit_json(self, name, fn):
        data = self.json(name)
        fn(data)
        self.write_json(name, data)

    def rows(self, name):
        text = self.path(f"docs/backlog/{name}").read_text(encoding="utf-8-sig")
        return list(csv.DictReader(io.StringIO(text)))

    def write_rows(self, name, rows):
        buf = io.StringIO()
        writer = csv.DictWriter(buf, fieldnames=list(rows[0].keys()), lineterminator="\n")
        writer.writeheader()
        writer.writerows(rows)
        self.path(f"docs/backlog/{name}").write_text(buf.getvalue(), encoding="utf-8")

    def set_status(self, rel, status):
        """Replace the whole first Status paragraph (the line and its continuation lines)."""
        p = self.path(rel)
        text = p.read_text(encoding="utf-8")
        paragraph = cdp.status_paragraph(text)
        text = text.replace(paragraph, f"- **Status:** {status}", 1) if paragraph else f"- **Status:** {status}\n\n" + text
        p.write_text(text, encoding="utf-8")

    def accept_plan(self):
        self.set_status(ADR018, ACCEPTED_FORM)
        return self

    def propose_plan(self):
        """ADR-018 before acceptance, independent of the repository's own (accepted) status."""
        self.set_status(ADR018, "Proposed (fixture).")
        return self

    def evidence(self, item):
        rel = f"docs/evidence/{item}-fixture.md"
        self.path(rel).write_text(f"fixture evidence for {item}\n", encoding="utf-8")
        return rel

    def approve_od6(self, adr_status=None):
        adr_status = adr_status or ACCEPTED_FORM
        p = self.path(ADR019)
        p.write_text(f"# ADR-019 fixture\n\n- **Status:** {adr_status}\n", encoding="utf-8")
        self.edit_json("amendment_progress.json", lambda d: d["approvedGates"].__setitem__("GATE-OD6", {
            "decision": ADR019, "approvedOn": "2026-12-12", "approvedBy": "owner (fixture)", "record": "fixture"}))

    def complete(self, item):
        """Record a completion the way the governance does (approval first for human-gated stories)."""
        if item == "GATE-OD6":
            return self.approve_od6()
        items = {a["id"] for a in self.rows("dependency_amendments.csv") if a["kind"] == "new_item"}
        if item in items:
            ev = self.evidence(item)
            self.edit_json("amendment_progress.json", lambda d: d["completed"].__setitem__(item, {
                "evidence": ev, "mergedCommit": self.merge_commit, "pr": "#0"}))
            return None
        ev = self.evidence(item)

        def record(d):
            if item in ep.HUMAN_GATES and item not in d["ownerApprovedGates"]:
                d["ownerApprovedGates"].append(item)
            d["completed"][item] = {"evidence": ev, "mergedCommit": self.merge_commit}
            d["blocked"].pop(item, None)
        self.edit_json("progress.json", record)
        return None

    def approve_human(self, item):
        self.edit_json("progress.json", lambda d: d["ownerApprovedGates"].append(item))

    def plan(self):
        return self.json("execution_plan.json")

    def edit_plan(self, fn):
        self.edit_json("execution_plan.json", fn)

    def next(self, is_merged=merged):
        return bl.cmd_next(self.src, is_merged)

    def show(self, item, is_merged=merged):
        return bl.cmd_show(self.src, item, is_merged)

    def validate(self, is_merged=merged):
        return bl.cmd_validate(self.src, is_merged)

    def complete_until(self, stop, is_merged=merged, approve=True):
        """Complete plan entries in selection order until `stop` is the selection; approve gates when reached."""
        for _ in range(120):
            result = self.next(is_merged)
            if result["status"] == "NEXT" and result["id"] == stop:
                return result
            if result["status"] == "NEXT":
                self.complete(result["id"])
            elif result["status"] == "CHECKPOINT" and approve:
                gate = result["checkpoint"]["id"]
                self.approve_human(gate) if gate in ep.HUMAN_GATES else self.complete(gate)
            else:
                return result
        raise AssertionError("simulation did not terminate")


class GitRepo:
    """A temporary git repository whose refs/remotes/origin/main plays the default branch."""

    def __init__(self, root: Path):
        self.root = root
        self.git("init", "-q", "-b", "work")

    def git(self, *args, check=True):
        return subprocess.run(["git", "-C", str(self.root), *args], capture_output=True, text=True, check=check, env=GIT_ENV)

    def commit(self, message="fixture"):
        self.git("add", "-A")
        self.git("commit", "-q", "--allow-empty", "-m", message)
        return self.git("rev-parse", "HEAD").stdout.strip()

    def set_main(self, sha):
        self.git("update-ref", "refs/remotes/origin/main", sha)

    def source(self, ref=ep.DEFAULT_REF):
        return ep.GitRefSource(ref, repo=self.root)


def make_repo(test, accept=True):
    """The fixture records (baseline progress, today's other inputs) committed as origin/main; completion merged commits
    point at the repository's first commit."""
    root = Path(tempfile.mkdtemp(prefix="replan-git-"))
    test.addCleanup(shutil.rmtree, root, ignore_errors=True)
    fx = Fixture(root)
    repo = GitRepo(root)
    first = repo.commit("records")
    fx.merge_commit = first  # a commit of this repository stands in for every merged implementation PR
    for name in ("amendment_progress.json", "progress.json"):
        fx.edit_json(name, lambda d: [r.__setitem__("mergedCommit", first) for r in d["completed"].values() if "mergedCommit" in r])
    fx.accept_plan() if accept else fx.propose_plan()
    head = repo.commit("main")
    repo.set_main(head)
    return fx, repo, head


class FixtureTest(unittest.TestCase):
    def fixture(self, accept=True):
        root = Path(tempfile.mkdtemp(prefix="replan-"))
        self.addCleanup(shutil.rmtree, root, ignore_errors=True)
        fx = Fixture(root)
        return fx.accept_plan() if accept else fx.propose_plan()

    def assertNext(self, result, item):
        self.assertEqual("NEXT", result["status"], result)
        self.assertEqual(item, result["id"])


# ---------------------------------------------------------------------------------------------------------------------
# Resolver and plan validation
# ---------------------------------------------------------------------------------------------------------------------

class ResolverTests(FixtureTest):
    def test_T01_graph_parity_with_the_baseline_validator_and_an_independent_parse(self):
        state = cdp.resolve_state(cdp.FileSource(ROOT), merged)
        old = old_validator(ROOT)  # the historical implementation, not the code under test
        self.assertEqual(old["amended_graph"](old["baseline_graph"](), old["read_csv"]("dependency_amendments.csv")), state.graph)
        with open(ROOT / "docs/backlog/stories.csv", encoding="utf-8-sig", newline="") as f:
            raw = {r["id"]: {d.strip() for d in r["deps"].splitlines() if d.strip()} for r in csv.DictReader(f)}
        for story, deps in raw.items():
            self.assertTrue(deps <= state.graph[story], story)  # every baseline edge survives
        for target in ("B01", "K01", "W03"):  # the registered OD-6 edges (OR-1)
            self.assertIn("GATE-OD6", state.graph[target])
        gate_row = next(r for r in csv.DictReader(io.StringIO((ROOT / "docs/backlog/dependency_amendments.csv").read_text(encoding="utf-8-sig"))) if r["id"] == "GATE-OD6")
        self.assertEqual(("owner_gate", set(cdp.split(gate_row["depends_on"]))), ("owner_gate", state.graph["GATE-OD6"]))

    def test_T02_the_resolver_reports_every_validator_error_and_next_fails_closed(self):
        fx = self.fixture()
        rows = fx.rows("dependency_amendments.csv")
        for r in rows:
            if r["kind"] == "scope_amendment" and r["target"] == "F03":
                r["status"] = "Proposed"
        fx.write_rows("dependency_amendments.csv", rows)
        state = cdp.resolve_state(fx.src, merged)
        expected = cdp.check(cdp.baseline_graph(fx.src), cdp.read_csv("dependency_amendments.csv", fx.src),
                             cdp.read_json("progress.json", fx.src), cdp.read_json("amendment_progress.json", fx.src),
                             cdp.plan_gated_stories(fx.src), merged, fx.src)
        self.assertEqual(expected, state.errors)
        self.assertTrue(any("F03 scope amendment" in e for e in state.errors))
        with self.assertRaises(ValueError):
            fx.next()

    def test_T03_amendment_prerequisites_are_enforced(self):
        fx = self.fixture()
        fx.edit_json("amendment_progress.json", lambda d: d["completed"].pop("ENT-00"))
        state = cdp.resolve_state(fx.src, merged)
        for item in ("B01", "K01", "W03"):
            self.assertIn("ENT-00", {d for d in state.graph[item] if d not in state.complete}, item)
        # A prerequisite that is neither complete, a gate nor an earlier entry invalidates the plan: fail closed.
        with self.assertRaisesRegex(ValueError, "B01 depends on ENT-00, which is not complete"):
            fx.next()

    def test_T03b_I01_is_not_eligible_while_I01_T04_is_incomplete(self):
        state = cdp.resolve_state(cdp.FileSource(ROOT), merged)
        state.complete -= {"I01-T04", "I01"}
        open_deps = {d for d in state.graph["I01"] if d not in state.complete}
        self.assertIn("I01-T04", open_deps)

    def test_T04_an_unmerged_amendment_completion_fails_closed(self):
        fx = self.fixture()
        with self.assertRaises(ValueError):
            fx.next(is_merged=lambda _c: False)

    def test_OV05_every_relevant_gated_story_reaches_GATE_OD6(self):
        state = cdp.resolve_state(cdp.FileSource(ROOT), merged)
        for item in sorted({"B01", "D02", "B02", "B03"} | state.gated):
            self.assertTrue(cdp.reaches(state.graph, item, "GATE-OD6"), item)
        rows = [a for a in cdp.read_csv("dependency_amendments.csv")
                if not (a["kind"] == "added_dependency" and a["target"] == "B01" and a["depends_on"] == "GATE-OD6")]
        errors = cdp.check(cdp.baseline_graph(), rows, cdp.read_json("progress.json"), cdp.read_json("amendment_progress.json"),
                           cdp.plan_gated_stories(), merged)
        self.assertTrue(any("B01 must depend (transitively) on GATE-OD6" in e for e in errors), errors)
        self.assertFalse(any("B03 must" in e for e in errors), errors)  # B03 still reaches the gate through ADR019-T01
        self.assertFalse(any("D02 must" in e for e in errors), errors)  # D02 still reaches the gate through K01
        rows = [a for a in rows if not (a["kind"] == "added_dependency" and a["target"] == "B03" and a["depends_on"] == "ADR019-T01")]
        errors = cdp.check(cdp.baseline_graph(), rows, cdp.read_json("progress.json"), cdp.read_json("amendment_progress.json"),
                           cdp.plan_gated_stories(), merged)
        self.assertTrue(any("B03 must depend (transitively) on GATE-OD6" in e for e in errors), errors)

    def test_ADR019_T01_precedes_every_entitlement_port_consumer_and_not_B01(self):
        # Plan revision 2 (ADR-019 §6 step 3, OD-19-2): the enforcement gates every story that consumes the entitlement
        # port IEntitlementQuery (ENT-00 §20 gated stories); B01 creates no module cycle and never waits for it.
        state = cdp.resolve_state(cdp.FileSource(ROOT), merged)
        for item in ("W03", "K01", "K02", "K04", "K05", "D02", "B03"):
            self.assertTrue(cdp.reaches(state.graph, item, "ADR019-T01"), item)
        self.assertFalse(cdp.reaches(state.graph, "B01", "ADR019-T01"))
        self.assertTrue(cdp.reaches(state.graph, "ADR019-T01", "GATE-OD6"))

    def test_ADR019_T01_held_defers_every_entitlement_port_consumer(self):
        consumers = ("W03", "K01", "K02", "K04", "K05", "D02", "B03")

        def run(drop=None):
            fx = self.fixture()
            if drop:  # negative control: the consumer without its ADR019-T01 edge
                fx.write_rows("dependency_amendments.csv", [r for r in fx.rows("dependency_amendments.csv") if not (
                    r["kind"] == "added_dependency" and r["target"] == drop and r["depends_on"] == "ADR019-T01")])
            self.assertNext(fx.complete_until("ADR019-T01"), "ADR019-T01")
            fx.edit_plan(lambda p: p["blockers"].append({"item": "ADR019-T01", "category": "external",
                                                         "evidence": "docs/billing/PAY-01.md", "requiredAction": "fixture",
                                                         "release": {"type": "manual"}, "independentProgress": True}))
            selected = []
            for _ in range(120):
                result = fx.next()
                if result["status"] != "NEXT":
                    break
                selected.append(result["id"])
                fx.complete(result["id"])
            return fx, selected

        fx, selected = run()
        self.assertEqual([], [s for s in selected if s in consumers or s == "ADR019-T01"], selected)
        for item in consumers:
            with self.subTest(item):
                self.assertFalse(fx.show(item)["plan"]["selectable"])
        for item in ("W03", "K01"):  # their other prerequisites are complete: only ADR019-T01 holds them
            self.assertIn({"class": "hard", "item": "ADR019-T01", "overridable": False}, fx.show(item)["plan"]["reasons"])
            with self.subTest(f"without the {item} edge"):
                self.assertIn(item, run(drop=item)[1])

    def test_T11_a_completion_record_without_GATE_OD6_is_rejected(self):
        fx = self.fixture()
        fx.edit_json("progress.json", lambda d: d["completed"].__setitem__("W03", {"evidence": fx.evidence("W03"), "mergedCommit": fx.merge_commit}))
        state = cdp.resolve_state(fx.src, merged)
        self.assertTrue(any("W03 complete before amendment prerequisites ['ADR019-T01', 'GATE-OD6']" in e for e in state.errors), state.errors)

    def test_OV15_OV16_the_plan_holds_50_items_once_and_no_non_MVP_item(self):
        plan = json.loads((ROOT / ep.PLAN_PATH).read_text(encoding="utf-8"))
        order = ep.plan_order(plan)
        self.assertEqual(50, len(order))
        self.assertEqual(50, len(set(order)))
        state = cdp.resolve_state(cdp.FileSource(ROOT), merged)
        mvp = {r["id"] for r in state.stories if r["phase"] == "MVP"}
        amendments = {"D01-T04", "G01-T04", "ADR019-T01"}
        # BACKLOG-TEST-01: the plan was approved for the MVP stories incomplete at its activation, and a completed entry
        # stays in it. Both expected sets come from the records and stories.csv, never from the plan under test.
        at_activation = set(json.loads(at_baseline("docs/backlog/progress.json"))["completed"])
        self.assertEqual((mvp - at_activation) | amendments, set(order))  # the approved plan, completely
        remaining = {s for s in mvp if s not in state.complete}  # the real records
        completed_since = {s for s in mvp & state.complete if s not in at_activation}
        self.assertEqual(remaining | completed_since | amendments, set(order))  # every required item planned, the rest complete
        phases = {r["id"]: r["phase"] for r in state.stories}
        self.assertFalse([e for e in order if phases.get(e, "MVP") != "MVP"])

    def test_the_plan_revision_2_order(self):
        plan = json.loads((ROOT / ep.PLAN_PATH).read_text(encoding="utf-8"))
        self.assertEqual(
            "T01 T02 T03 W02 D01-T04 B01 B02 I04 U01 N01 ADR019-T01 K01 A01 K02 K03 A02 A03 R00 R02 W03 W04 D01 D02 D03 R01 D04 R03 "
            "K04 N02 N03 H01 I03 C02 C03 K05 X01 B03 P01 P02 H03 H04 H05 H02 G04 G01-T04 G01 G02 G05 G03 G06".split(),
            ep.plan_order(plan))

    def test_the_repository_candidate_validates(self):
        self.assertTrue(bl.cmd_validate(cdp.FileSource(ROOT), merged)[-1].startswith("OK: 71 stories"))


class PlanSchemaTests(FixtureTest):
    """T-21 and T-22: every validation rule fails with the offending item named."""

    def errors(self, mutate, rows=None, progress=None):
        fx = self.fixture()
        plan = fx.plan()
        mutate(plan)
        fx.write_json("execution_plan.json", plan)
        if rows:
            r = fx.rows("dependency_amendments.csv")
            rows(r)
            fx.write_rows("dependency_amendments.csv", r)
        if progress:
            fx.edit_json("progress.json", progress)
        state = cdp.resolve_state(fx.src, merged)
        return ep.validate_plan(fx.plan(), state, fx.src, require_active=False)[0]

    def assertRejected(self, mutate, fragment, **kw):
        errors = self.errors(mutate, **kw)
        self.assertTrue(any(fragment in e for e in errors), f"{fragment!r} not in {errors}")

    def test_T21_foreign_ids_are_rejected(self):
        for foreign in ("BACKLOG-REPLAN-01", "P1-D", "PAY-01", "MKT-01", "Z01", "V01", "GATE-OD6"):
            with self.subTest(foreign):
                fragment = foreign if foreign not in ("Z01", "V01") else f"{foreign} is a"
                self.assertRejected(lambda p, f=foreign: p["milestones"][0]["entries"].append(f), fragment)

    def test_T22_schema_rules(self):
        cases = [
            (lambda p: p.__setitem__("extra", 1), "unknown keys"),
            (lambda p: p.__setitem__("revision", 0), "revision"),
            (lambda p: p.__setitem__("status", "active"), "status"),
            (lambda p: p.__setitem__("scope", "V2"), "scope"),
            (lambda p: (p.__setitem__("status", "approved"), p["approval"].pop("decision")), "approved plan needs"),
            (lambda p: p["milestones"][1].__setitem__("id", "M1"), "duplicate milestone id M1"),
            (lambda p: p["milestones"][1].__setitem__("entries", []), "has no entries"),
            (lambda p: p["milestones"][0]["entries"].append("T02"), "duplicate plan entries ['T02']"),
            (lambda p: p["milestones"][7]["entries"].remove("G03"), "missing from the plan ['G03']"),
            (lambda p: p["milestones"][0]["entries"].remove("D01-T04"), "open authorized amendment items missing"),
            (lambda p: p["milestones"][0].__setitem__("entries", ["T02", "T01", "T03", "W02", "D01-T04"]), "T02 is ordered before its hard prerequisite T01"),
            (lambda p: p["constraints"].append({"id": "SC-X", "before": ["NOPE"], "after": ["K01"]}), "references NOPE"),
            (lambda p: p["constraints"].append({"id": "SC-X", "before": ["B01", "*"], "after": ["K01"]}), "'*' is allowed only"),
            (lambda p: p["constraints"].append({"id": "SC-X", "before": ["*"], "after": ["K01"]}), "must be the last entry"),
            (lambda p: p["constraints"].append({"id": "SC-X", "before": ["K01"], "after": ["B01"]}), "K01 must precede B01"),
            (lambda p: p["constraints"].append({"id": "SC-X", "before": ["T03"], "after": ["K01"]}), "already implied; mark it traceOnly"),
            (lambda p: p["constraints"].append({"id": "SC-X", "before": ["I04"], "after": ["K01"], "traceOnly": True}), "is not implied"),
            (lambda p: p["constraints"].append({"id": "SC-2", "before": ["U01"], "after": ["K01"]}), "duplicate constraint id SC-2"),
            (lambda p: p["gatePolicy"].__setitem__("K01", {"independentProgress": True}), "K01, which is not a gate"),
            (lambda p: p["gatePolicy"].pop("GATE-OD6"), "GATE-OD6 guards a plan entry but has no gatePolicy"),
            (lambda p: p["gatePolicy"].__setitem__("G04", {"independentProgress": "yes"}), "must be {'independentProgress': bool}"),
            (lambda p: p["blockers"].append({"item": "T01"}), "malformed blocker"),
            (lambda p: p["blockers"][0].__setitem__("item", "NOPE"), "NOPE, which is not a plan entry"),
            (lambda p: p["blockers"][0].__setitem__("category", "whim"), "category must be"),
            (lambda p: p["blockers"][0].__setitem__("release", {"type": "hope"}), "release type must be"),
            (lambda p: p["blockers"][0].__setitem__("evidence", "docs/evidence/NOPE.md"), "does not exist"),
            (lambda p: p["blockers"].append(copy.deepcopy(p["blockers"][0])), "duplicate blocker for D01"),
            (lambda p: p.__setitem__("progressBlocked", {"independentProgress": 1}), "progressBlocked must be"),
            (lambda p: p.__setitem__("schemaVersion", 2), "schemaVersion must be 1"),
        ]
        for mutate, fragment in cases:
            with self.subTest(fragment):
                self.assertRejected(mutate, fragment)

    def test_T22_blocked_and_blocker_overlap_is_rejected(self):
        self.assertRejected(lambda p: None, "both in progress.json 'blocked' and a plan blocker",
                            progress=lambda d: d["blocked"].__setitem__("D01", "fixture"))

    def test_T19_blocker_lifecycle(self):
        # A self-referential release is rejected.
        self.assertRejected(lambda p: p["blockers"][0].__setitem__("release", {"type": "gate_approved", "gate": "D01"}),
                            "release gate must be another existing gate")
        # A blocker on a completed item is retired with a notice, not an error.
        fx = self.fixture()
        fx.complete("D01")
        state = cdp.resolve_state(fx.src, merged)
        errors, notices = ep.validate_plan(fx.plan(), state, fx.src, require_active=False)
        self.assertEqual([], errors)
        self.assertTrue(any("retired" in n for n in notices), notices)


# ---------------------------------------------------------------------------------------------------------------------
# Selection
# ---------------------------------------------------------------------------------------------------------------------

class SelectionTests(FixtureTest):
    def test_T08_OV18_the_first_selection_is_T01_and_nothing_is_deferred(self):
        result = self.fixture().next()
        self.assertNext(result, "T01")
        self.assertEqual([], result["selection"]["deferred"])
        self.assertEqual("M1", result["selection"]["milestone"])

    def test_T33b_a_proposed_plan_is_inactive_even_with_ADR_018_accepted(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: p.__setitem__("status", "proposed"))
        with self.assertRaisesRegex(ValueError, "not approved"):
            fx.next()
        with self.assertRaisesRegex(ValueError, "not approved"):
            fx.show("T01")
        self.assertTrue(fx.validate()[-1].startswith("OK"))  # candidate validation is still available

    def test_T33_the_plan_is_inactive_until_ADR_018_is_accepted(self):
        fx = self.fixture(accept=False)
        with self.assertRaisesRegex(ValueError, "not Accepted"):
            fx.next()
        self.assertTrue(fx.validate()[-1].startswith("OK"))  # candidate validation is still available
        p = fx.path(ADR018)
        proposed = p.read_text(encoding="utf-8")
        spoofs = {
            "a later Status line": proposed + "\n## Appendix\n\n- **Status:** " + ACCEPTED_FORM + "\n",
            "partial": proposed.replace("- **Status:** Proposed", "- **Status:** Accepted in part by the owner on 2026-12-12. Proposed", 1),
            "per decision (ADR-017 style)": proposed.replace("- **Status:** Proposed", "- **Status:** **Accepted** for D3 only; D1 pending. Proposed", 1),
            "scoped (ADR-011 style)": proposed.replace("- **Status:** Proposed", "- **Status:** Accepted for design and sandbox implementation; **NOT approved for live charges**. Proposed", 1),
            "with conditions (ADR-012 style)": proposed.replace("- **Status:** Proposed", "- **Status:** Accepted, with the owner's conditions below. Proposed", 1),
            "a qualifier on a continuation line": re.sub(r"^- \*\*Status:\*\*.*$", "- **Status:** " + ACCEPTED_FORM + "\n  Only for M1.", proposed, count=1, flags=re.M),
            "not by the owner": re.sub(r"^- \*\*Status:\*\*.*$", "- **Status:** **Accepted** by an agent on 2026-12-12.", proposed, count=1, flags=re.M),
        }
        for name, text in spoofs.items():
            with self.subTest(name):
                p.write_text(text, encoding="utf-8")
                with self.assertRaisesRegex(ValueError, "not Accepted"):
                    fx.next()
        fx.accept_plan()
        self.assertNext(fx.next(), "T01")

    def test_T33b_the_plan_cannot_name_its_own_approving_decision(self):
        fx = self.fixture(accept=False)
        other = "docs/decisions/ADR-016-global-dispatch-queue-and-scheduler-role.md"  # an Accepted ADR
        fx.edit_plan(lambda p: p["approval"].__setitem__("decision", other))
        for run in (fx.validate, fx.next):
            with self.subTest(run.__name__), self.assertRaisesRegex(ValueError, "the plan's decision must be"):
                run()
        fx.edit_plan(lambda p: p["approval"].__setitem__("decision", ep.PLAN_DECISION) or p["approval"].__setitem__("record", "docs/evidence/NOPE.md"))
        with self.assertRaisesRegex(ValueError, "approval record"):
            fx.validate()

    def test_T09_OV13_the_whole_queue_follows_the_plan_without_dependency_violations(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: (p.__setitem__("blockers", []), p.__setitem__(
            "gatePolicy", {g: {"independentProgress": False} for g in p["gatePolicy"]})))
        sequence = []
        for _ in range(80):
            state = cdp.resolve_state(fx.src, merged)
            result = fx.next()
            if result["status"] == "NEXT":
                self.assertEqual([], [d for d in state.graph[result["id"]] if d not in state.complete], result["id"])
                sequence.append(result["id"])
                fx.complete(result["id"])
            elif result["status"] == "CHECKPOINT":
                gate = result["checkpoint"]["id"]
                sequence.append(f"[{gate}]")
                fx.approve_human(gate) if gate in ep.HUMAN_GATES else fx.complete(gate)
            else:
                sequence.append(result["status"])
                break
        expected = ("T01 T02 T03 W02 D01-T04 [GATE-OD6] B01 B02 I04 U01 N01 ADR019-T01 K01 A01 K02 K03 A02 A03 R00 R02 W03 W04 "
                    "D01 D02 D03 R01 D04 R03 K04 N02 N03 H01 I03 C02 C03 K05 X01 B03 P01 P02 H03 H04 H05 H02 [G04] G04 "
                    "G01-T04 G01 G02 [G05] G05 G03 [G06] G06 COMPLETE").split()
        self.assertEqual(expected, sequence)

    def test_T10_OV06_OD6_stops_the_queue_at_B01_and_resolves_only_with_an_accepted_ADR(self):
        fx = self.fixture()
        result = fx.complete_until("B01", approve=False)
        self.assertEqual("CHECKPOINT", result["status"])
        self.assertEqual("GATE-OD6", result["checkpoint"]["id"])
        self.assertEqual("B01", result["checkpoint"]["item"])
        fx.approve_od6(adr_status="Proposed")  # an approval citing a Proposed ADR is a validator error: fail closed
        with self.assertRaises(ValueError):
            fx.next()
        fx.approve_od6()
        self.assertNext(fx.next(), "B01")

    def test_T29_the_current_snapshot_reaches_the_OD6_checkpoint_after_M1(self):
        # "Current" is the snapshot at plan activation: the fixture's progress records are the baseline's (BACKLOG-TEST-01).
        fx = self.fixture()
        self.assertNext(fx.next(), "T01")
        result = fx.complete_until("B01", approve=False)
        self.assertEqual(("CHECKPOINT", "GATE-OD6"), (result["status"], result["checkpoint"]["id"]))

    def test_T12_SC2_K01_waits_for_B01_and_the_constraint_is_not_overridable(self):
        fx = self.fixture()
        fx.complete_until("B01")
        for item in ("U01", "N01"):
            fx.complete(item)
        reasons = fx.show("K01")["plan"]["reasons"]
        self.assertIn({"class": "constraint", "item": "B01", "overridable": False}, reasons)
        self.assertFalse(any(r["overridable"] for r in reasons))

    def test_T13_a_non_bypassable_blocker_stops_the_queue(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: p["blockers"].append({"item": "T01", "category": "external", "evidence": "docs/billing/PAY-01.md",
                                                     "requiredAction": "fixture", "release": {"type": "manual"},
                                                     "independentProgress": False}))
        result = fx.next()
        self.assertEqual(("BLOCKED", "T01"), (result["status"], result["item"]))

    def test_T14_a_blocked_D01_defers_exactly_its_dependants_and_independent_work_continues(self):
        fx = self.fixture()
        result = fx.complete_until("N02")
        self.assertNext(result, "N02")
        deferred = {d["id"]: d["class"] for d in result["selection"]["deferred"]}
        # The repository plan also blocks B02 (independent progress); D01's own dependants follow it, in plan order.
        self.assertEqual(["B02", "D01", "D02", "D03", "R01", "D04", "R03", "K04"], list(deferred))
        self.assertEqual(("blocker", "blocker"), (deferred["B02"], deferred["D01"]))
        self.assertEqual({"behind"}, {deferred[i] for i in ("D02", "D03", "R01", "D04", "R03", "K04")})

    def test_T15_OV08_deferral_propagates_through_scheduling_constraints(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: p["blockers"].append({"item": "U01", "category": "external", "evidence": "docs/billing/PAY-01.md",
                                                     "requiredAction": "fixture", "release": {"type": "manual"},
                                                     "independentProgress": True}))
        fx.complete_until("I04")
        fx.complete("B02")  # B02's own blocker is retired by completion
        result = fx.complete_until("W03")
        self.assertNext(result, "W03")
        k01 = next(d for d in result["selection"]["deferred"] if d["id"] == "K01")
        self.assertEqual({"class": "behind", "items": ["U01"]}, {k: k01[k] for k in ("class", "items")})  # constraint only

    def test_T16_a_gate_behind_a_deferred_item_is_never_requested(self):
        fx = self.fixture()
        fx.complete_until("N02")
        result = fx.complete_until("G01-T04")
        self.assertNext(result, "G01-T04")
        g04 = next(d for d in result["selection"]["deferred"] if d["id"] == "G04")
        self.assertEqual("behind", g04["class"])

    def test_T17_an_independent_gate_defers_its_story_and_work_continues(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: p.__setitem__("blockers", []))
        result = fx.complete_until("G01-T04")
        self.assertNext(result, "G01-T04")
        g04 = next(d for d in result["selection"]["deferred"] if d["id"] == "G04")
        self.assertEqual({"class": "gate", "gates": ["G04"]}, {k: g04[k] for k in ("class", "gates")})

    def test_T17b_gate_branch_precision(self):
        fx = self.fixture()
        fx.complete_until("B01", approve=False)
        state = cdp.resolve_state(fx.src, merged)
        plan = fx.plan()
        plan["gatePolicy"]["GATE-OD6"] = {"independentProgress": True}
        state.graph["B01"] = set(state.graph["B01"]) | {"ZZ-01"}  # a non-gate prerequisite outside the plan
        result, _ = ep.evaluate(plan, state, fx.src)
        self.assertEqual(("BLOCKED", "B01"), (result["status"], result.get("item")))
        state.graph["B01"] = (set(state.graph["B01"]) - {"ZZ-01"}) | {"GATE-X"}
        state.amendments = state.amendments + [{"id": "GATE-X", "kind": "owner_gate", "target": "", "depends_on": "", "status": "Proposed",
                                                "title": "", "decision": "", "notes": ""}]
        plan["gatePolicy"]["GATE-X"] = {"independentProgress": False}
        result, _ = ep.evaluate(plan, state, fx.src)
        self.assertEqual(("CHECKPOINT", "GATE-X"), (result["status"], result["checkpoint"]["id"]))

    def test_T18_OV07_a_blocked_record_defers_but_never_bypasses_a_checkpoint(self):
        fx = self.fixture()
        fx.edit_json("progress.json", lambda d: d["blocked"].__setitem__("T01", "fixture hold"))
        result = fx.next()
        self.assertNext(result, "W02")  # T01 and its dependants deferred; independent work continues (F04-hold semantics)
        self.assertEqual(["T01", "T02", "T03"], [d["id"] for d in result["selection"]["deferred"]])
        fx2 = self.fixture()
        fx2.complete_until("B01", approve=False)
        fx2.edit_json("progress.json", lambda d: d["blocked"].__setitem__("B01", "fixture hold"))
        result = fx2.next()
        self.assertEqual(("CHECKPOINT", "GATE-OD6"), (result["status"], result["checkpoint"]["id"]))

    def test_T18b_without_the_explicit_policy_a_blocked_record_stops_the_queue(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: p.pop("progressBlocked"))
        fx.edit_json("progress.json", lambda d: d["blocked"].__setitem__("T01", "fixture hold"))
        result = fx.next()
        self.assertEqual(("BLOCKED", "T01"), (result["status"], result["item"]))

    def test_T19_release_by_an_accepted_ADR_and_T19b_partial_acceptance_never_releases(self):
        fx = self.fixture()
        decision = "docs/decisions/ADR-099-fixture.md"
        fx.path(decision).write_text("# fixture\n\n- **Status:** Accepted in part (D1 only)\n", encoding="utf-8")
        fx.edit_plan(lambda p: p["blockers"].__setitem__(0, p["blockers"][0] | {"release": {"type": "adr_accepted", "decision": decision}}))
        self.assertEqual("N02", fx.complete_until("N02")["id"])  # partial acceptance: D01 stays deferred
        fx.set_status(decision, ACCEPTED_FORM)
        self.assertNext(fx.next(), "D01")

    def test_OV09_OV10_D01_is_released_manually_and_its_dependants_wait_for_its_completion(self):
        fx = self.fixture()
        fx.complete_until("N02")
        fx.edit_plan(lambda p: p.__setitem__("blockers", [b for b in p["blockers"] if b["item"] != "D01"]))  # owner plan change
        result = fx.next()
        self.assertNext(result, "D01")  # selectable for its remaining work without being complete
        d02 = fx.show("D02")
        self.assertIn({"id": "D01", "class": "hard", "state": "open"}, d02["technical"]["openPrerequisites"])
        self.assertFalse(d02["plan"]["selectable"])

    def test_T20_OV11_amendment_items_are_selected_only_when_Approved(self):
        fx = self.fixture()
        self.assertNext(fx.complete_until("D01-T04"), "D01-T04")
        for status in ("Proposed", "Completed"):
            with self.subTest(status):
                rows = fx.rows("dependency_amendments.csv")
                for r in rows:
                    if r["id"] == "D01-T04":
                        r["status"] = status
                fx.write_rows("dependency_amendments.csv", rows)
                result = fx.next()
                self.assertEqual(("CHECKPOINT", "authorization", "D01-T04"),
                                 (result["status"], result["checkpoint"]["kind"], result["checkpoint"]["id"]))

    def test_T25_show_separates_technical_eligibility_from_selectability(self):
        fx = self.fixture()
        w02 = fx.show("W02")
        self.assertTrue(w02["technical"]["eligible"])
        self.assertFalse(w02["plan"]["selectable"])
        self.assertEqual([{"class": "order", "detail": "the plan selects T01 first", "overridable": True}], w02["plan"]["reasons"])
        t02 = fx.show("T02")
        self.assertIn({"class": "hard", "item": "T01", "overridable": False}, t02["plan"]["reasons"])
        self.assertTrue(fx.show("T01")["plan"]["selectable"])

    def test_T28_completing_D01_T04_changes_only_G01_and_D01s_constraint(self):
        fx = self.fixture()
        fx.complete_until("D01-T04")
        before = {i: fx.show(i) for i in ("D01", "G01")}
        fx.complete("D01-T04")
        after = {i: fx.show(i) for i in ("D01", "G01")}
        self.assertEqual(before["D01"]["technical"], after["D01"]["technical"])
        self.assertIn({"class": "constraint", "item": "D01-T04", "overridable": False}, before["D01"]["plan"]["reasons"])
        self.assertNotIn({"class": "constraint", "item": "D01-T04", "overridable": False}, after["D01"]["plan"]["reasons"])
        self.assertIn("D01-T04", [d["id"] for d in before["G01"]["technical"]["openPrerequisites"]])
        self.assertNotIn("D01-T04", [d["id"] for d in after["G01"]["technical"]["openPrerequisites"]])

    def test_T30_the_final_result_names_every_pending_owner_action(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: p.__setitem__("blockers", []))
        fx.complete_until("G01-T04")
        for item in ("G01-T04", "G01", "G02"):
            fx.complete(item)
        fx.edit_json("progress.json", lambda d: d["blocked"].__setitem__("H02", "fixture hold") if "H02" not in d["completed"] else None)
        result = fx.next()
        self.assertNext(result, "G03")
        fx.complete("G03")
        result = fx.next()
        self.assertEqual("BLOCKED", result["status"])
        self.assertEqual(["G04"], result["pendingOwnerActions"])  # G05 waits behind G04; G06 behind both

    def test_T30b_a_blocked_record_is_a_pending_owner_action(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: (p.__setitem__("blockers", []), p.__setitem__("gatePolicy", p["gatePolicy"] | {"G05": {"independentProgress": True}})))
        fx.complete_until("H02")
        fx.edit_json("progress.json", lambda d: d["blocked"].__setitem__("H02", "fixture hold"))
        fx.approve_human("G04")
        for item in ("G04", "G01-T04", "G01", "G02", "G03"):
            fx.complete(item)
        result = fx.next()
        self.assertEqual("BLOCKED", result["status"])
        self.assertEqual(["G05", "H02"], sorted(result["pendingOwnerActions"]))

    def test_OV12_a_work_package_or_unknown_item_cannot_be_shown_or_selected(self):
        fx = self.fixture()
        for item in ("BACKLOG-REPLAN-01", "P1-D", "PAY-01"):
            with self.subTest(item), self.assertRaises(KeyError):
                fx.show(item)


# ---------------------------------------------------------------------------------------------------------------------
# Review hardening (code review M-3/M-4, security review M-1/Mi-1/Mi-5/Mi-8, code review m-2/m-6/m-7)
# ---------------------------------------------------------------------------------------------------------------------

class HardeningTests(FixtureTest):
    def overridable(self, shown):
        return [r for r in shown["plan"]["reasons"] if r["overridable"]]

    def test_H01_show_never_offers_an_override_while_the_queue_is_stopped(self):
        fx = self.fixture()
        fx.complete_until("B01", approve=False)  # CHECKPOINT GATE-OD6 at B01
        for item in ("I04", "U01", "N01", "ADR019-T01", "K01", "G06"):
            with self.subTest(item):
                shown = fx.show(item)
                self.assertEqual([], self.overridable(shown))
                self.assertIn({"class": "queue-stopped", "status": "CHECKPOINT", "at": "B01", "overridable": False}, shown["plan"]["reasons"])
                self.assertNotIn("None", json.dumps(shown["plan"]["reasons"]))
        fx2 = self.fixture()
        fx2.edit_plan(lambda p: p["blockers"].append({"item": "T01", "category": "external", "evidence": "docs/billing/PAY-01.md",
                                                      "requiredAction": "fixture", "release": {"type": "manual"}, "independentProgress": False}))
        shown = fx2.show("W02")
        self.assertEqual([], self.overridable(shown))
        self.assertIn({"class": "queue-stopped", "status": "BLOCKED", "at": "T01", "overridable": False}, shown["plan"]["reasons"])

    def test_H02_an_order_override_never_moves_an_item_past_an_open_hard_stop_gate(self):
        fx = self.fixture()
        self.assertNext(fx.next(), "T01")
        for item in ("I04", "U01", "N01", "ADR019-T01", "A01"):  # after B01, which waits on GATE-OD6
            with self.subTest(item):
                shown = fx.show(item)
                self.assertEqual([], self.overridable(shown))
                self.assertIn({"class": "gate-ahead", "item": "GATE-OD6", "at": "B01", "overridable": False}, shown["plan"]["reasons"])
        self.assertEqual(1, len(self.overridable(fx.show("W02"))))  # before the gate: order only

    def test_H03_OD6_and_G06_can_never_be_made_bypassable_by_plan_data(self):
        for gate in ep.NON_BYPASSABLE:
            with self.subTest(gate):
                fx = self.fixture()
                fx.edit_plan(lambda p, g=gate: p["gatePolicy"].__setitem__(g, {"independentProgress": True}))
                with self.assertRaisesRegex(ValueError, f"gatePolicy {gate} must be"):
                    fx.validate()
        fx = self.fixture()
        rows = [r for r in fx.rows("dependency_amendments.csv")
                if r["id"] not in ("GATE-OD6", "ADR019-T01") and r["depends_on"] not in ("GATE-OD6", "ADR019-T01")]
        fx.write_rows("dependency_amendments.csv", rows)
        fx.edit_plan(lambda p: p["gatePolicy"].pop("GATE-OD6"))
        fx.edit_plan(lambda p: [m["entries"].remove("ADR019-T01") for m in p["milestones"] if "ADR019-T01" in m["entries"]])
        with self.assertRaisesRegex(ValueError, "hard-stop gate GATE-OD6 must stay registered"):
            fx.validate()

    def test_H04_malformed_plan_shapes_are_rejected_not_crashed(self):
        cases = [
            lambda p: p["constraints"][0].__setitem__("before", "B01"),
            lambda p: p["constraints"][0].__setitem__("traceOnly", "yes"),
            lambda p: p["milestones"][0]["entries"].append({"id": "X"}),
            lambda p: p.__setitem__("gatePolicy", []),
            lambda p: p.__setitem__("blockers", {}),
            lambda p: p.__setitem__("approval", []),
            lambda p: p.__setitem__("revision", True),
            lambda p: p["blockers"][0].__setitem__("release", {"type": "manual", "note": "x"}),
            lambda p: p["blockers"][0].__setitem__("release", {"type": "adr_accepted", "decision": "docs/decisions/ADR-099-missing.md"}),
            lambda p: p["blockers"][0].__setitem__("requiredAction", ""),
            lambda p: p["blockers"][0].__setitem__("item", ["D01"]),
            lambda p: p["blockers"][0].__setitem__("category", ["external"]),
            lambda p: p["blockers"][0].__setitem__("release", {"type": ["manual"]}),
            lambda p: p["blockers"][0].__setitem__("release", {"type": "gate_approved", "gate": ["G04"]}),
            lambda p: p["approval"].__setitem__("approvedOn", "11/12/2026"),
            lambda p: p["approval"].__setitem__("designCommit", "not-a-sha"),
        ]
        for i, mutate in enumerate(cases):
            with self.subTest(i):
                fx = self.fixture()
                fx.edit_plan(mutate)
                with self.assertRaises(ValueError):
                    fx.validate()

    def test_H05_a_non_bypassable_hold_stops_the_queue_even_behind_a_deferred_item(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: p["blockers"].append({"item": "D02", "category": "external", "evidence": "docs/billing/PAY-01.md",
                                                     "requiredAction": "fixture", "release": {"type": "manual"}, "independentProgress": False}))
        result = fx.complete_until("D02")
        self.assertEqual(("BLOCKED", "D02"), (result["status"], result["item"]))  # D02 is also behind the deferred D01

    def test_H06_pending_owner_actions_include_holds_behind_another_deferral_and_remaining_is_reported(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: p["blockers"].append({"item": "D02", "category": "external", "evidence": "docs/billing/PAY-01.md",
                                                     "requiredAction": "fixture", "release": {"type": "manual"}, "independentProgress": True}))
        result = None
        for _ in range(80):
            result = fx.next()
            if result["status"] == "NEXT":
                fx.complete(result["id"])
            elif result["status"] == "CHECKPOINT":
                gate = result["checkpoint"]["id"]
                fx.approve_human(gate) if gate in ep.HUMAN_GATES else fx.complete(gate)
            else:
                break
        self.assertEqual("BLOCKED", result["status"])
        self.assertEqual(["B02", "D01", "D02"], result["pendingOwnerActions"])  # D02 is held and also behind D01; G04 is behind D01
        self.assertIn("D02", result["remaining"])
        self.assertIn("G06", result["remaining"])

    def test_H08_a_gate_approval_ignores_a_later_Status_line_in_its_decision(self):
        fx = self.fixture()
        fx.complete_until("B01", approve=False)
        fx.approve_od6(adr_status="Proposed")
        p = fx.path(ADR019)
        p.write_text(p.read_text(encoding="utf-8") + "\n## Appendix\n\n- **Status:** **Accepted** (spoof)\n", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "GATE-OD6"):
            fx.next()
        # The validator's own rule for every gate (the hard-stop gates add the exact form on top of it).
        decision = "docs/decisions/ADR-099-fixture.md"
        fx.path(decision).write_text("# fixture\n\n- **Status:** Proposed\n\n## Appendix\n\n- **Status:** **Accepted**\n", encoding="utf-8")
        self.assertFalse(cdp.is_accepted(decision, fx.src))
        fx.path(decision).write_text("# fixture\n\n- **Status:** **Accepted** by the owner on 2026-11-29.\n", encoding="utf-8")
        self.assertTrue(cdp.is_accepted(decision, fx.src))

    def test_H09_an_item_with_its_own_active_blocker_is_never_order_overridable(self):
        fx = self.fixture()
        self.assertNext(fx.complete_until("B01"), "B01")
        d01 = fx.show("D01")
        self.assertEqual([], self.overridable(d01))
        self.assertIn({"class": "blocker", "item": "D01", "release": "manual", "overridable": False}, d01["plan"]["reasons"])
        self.assertEqual("when-reached", d01["plan"]["reasons"][-1]["class"])

    def test_H10_a_hold_ahead_that_stops_the_queue_prevents_an_override(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: p["blockers"].append({"item": "T03", "category": "external", "evidence": "docs/billing/PAY-01.md",
                                                     "requiredAction": "fixture", "release": {"type": "manual"}, "independentProgress": False}))
        self.assertNext(fx.next(), "T01")
        w02 = fx.show("W02")
        self.assertEqual([], self.overridable(w02))
        self.assertIn({"class": "hold-ahead", "at": "T03", "overridable": False}, w02["plan"]["reasons"])
        fx2 = self.fixture()  # an earlier amendment entry that is not Approved stops the queue there too
        rows = fx2.rows("dependency_amendments.csv")
        for r in rows:
            if r["id"] == "D01-T04":
                r["status"] = "Proposed"
        fx2.write_rows("dependency_amendments.csv", rows)
        self.assertNext(fx2.complete_until("W02"), "W02")
        b01 = fx2.show("B01")
        self.assertEqual([], self.overridable(b01))
        self.assertIn({"class": "hold-ahead", "at": "D01-T04", "overridable": False}, b01["plan"]["reasons"])

    def test_H11_independent_gates_add_no_gate_ahead(self):
        fx = self.fixture()
        fx.edit_plan(lambda p: p.__setitem__("blockers", []))
        self.assertNext(fx.complete_until("H02"), "H02")
        g02 = fx.show("G02")  # after G04 (independent): only the order reason, overridable
        self.assertFalse([r for r in g02["plan"]["reasons"] if r["class"] == "gate-ahead"], g02["plan"]["reasons"])
        self.assertEqual(["order"], [r["class"] for r in g02["plan"]["reasons"] if r["overridable"]])

    def test_H12_a_conditional_or_hidden_acceptance_never_opens_a_hard_stop_or_activates_the_plan(self):
        for status in ("Accepted, with the owner's conditions below (2026-12-12). Not approved for B01.",
                       "**Accepted** for D3 only; D1 pending.", "**Accepted** (fixture)"):
            with self.subTest(status):
                fx = self.fixture()
                fx.complete_until("B01", approve=False)
                fx.approve_od6(adr_status=status)
                with self.assertRaisesRegex(ValueError, "GATE-OD6 .*not exactly"):
                    fx.next()
        fx = self.fixture(accept=False)
        p = fx.path(ADR018)
        text = p.read_text(encoding="utf-8")
        for hidden in ("<!--\n- **Status:** " + ACCEPTED_FORM + "\n\n-->\n", "```\n- **Status:** " + ACCEPTED_FORM + "\n\n```\n"):
            with self.subTest(hidden[:4]):
                p.write_text(text.replace("\n\n- **Status:** Proposed", "\n\n" + hidden + "- **Status:** Proposed", 1), encoding="utf-8")
                with self.assertRaisesRegex(ValueError, "not Accepted"):
                    fx.next()

    def test_H13_G06_must_stay_the_last_entry(self):
        fx = self.fixture()
        def move_i03_after_g06(p):  # I03 is not a hard prerequisite of G06; only SC-11 orders it before G06
            for m in p["milestones"]:
                if "I03" in m["entries"]:
                    m["entries"].remove("I03")
            p["milestones"][-1]["entries"].append("I03")
            p["constraints"] = [c for c in p["constraints"] if c["id"] != "SC-11"]
        fx.edit_plan(move_i03_after_g06)
        with self.assertRaisesRegex(ValueError, "G06 must be the last plan entry"):
            fx.validate()

    def test_H07_integrity_checks_hold_under_python_O(self):
        fx = self.fixture()
        fx.edit_json("progress.json", lambda d: d["completed"].__setitem__("T02", {"evidence": fx.evidence("T02"), "mergedCommit": fx.merge_commit}))  # T01 open
        program = (f"import sys; sys.path.insert(0, {str(SCRIPTS)!r}); import backlog, check_dependency_plan as c\n"
                   f"try:\n    backlog.cmd_next(c.FileSource({str(fx.root)!r}), lambda _c: True)\nexcept ValueError as e:\n    print('REFUSED', e)")
        run = subprocess.run([sys.executable, "-O", "-c", program], capture_output=True, text=True)
        self.assertIn("REFUSED T02 missing dependency evidence", run.stdout, run.stderr)


# ---------------------------------------------------------------------------------------------------------------------
# Owner final-review corrections (A: G06 completion invariant; B: baseline completion ancestry)
# ---------------------------------------------------------------------------------------------------------------------

class FinalGateTests(FixtureTest):
    """G06 is never selectable while any required MVP story or authorized amendment item is incomplete (correction A)."""

    def at_g06(self, mutate_plan=None, hold="I03"):
        """Every other item complete except `hold` (deferred by a blocked record), G04-G06 approved."""
        fx = self.fixture()
        fx.edit_plan(lambda p: p.__setitem__("blockers", []))
        if mutate_plan:
            fx.edit_plan(mutate_plan)
        if hold:
            fx.edit_json("progress.json", lambda d: d["blocked"].__setitem__(hold, "fixture hold"))
        for gate in ep.HUMAN_GATES:
            fx.approve_human(gate)
        return fx

    @staticmethod
    def drop_sc11(p):
        p["constraints"] = [c for c in p["constraints"] if c["after"] != ["G06"]]

    @staticmethod
    def trace_sc11(p):
        for c in p["constraints"]:
            if c["after"] == ["G06"]:
                c["traceOnly"] = True

    def select_bypassing_validation(self, fx):
        """The selector alone, on a plan that validation would refuse (defence in depth)."""
        state = cdp.resolve_state(fx.src, merged)
        result, deferred = ep.evaluate(fx.plan(), state, fx.src)
        return result, deferred

    def drive(self, fx):
        """Complete everything the selector offers and approve each checkpoint, never selecting G06 early."""
        for _ in range(120):
            result, deferred = self.select_bypassing_validation(fx)
            if result["status"] == "CHECKPOINT":
                fx.complete(result["checkpoint"]["id"])
                continue
            if result["status"] != "NEXT":
                return result, deferred
            self.assertNotEqual("G06", result["id"], "G06 selected while I03 is incomplete")
            fx.complete(result["id"])
        raise AssertionError("did not terminate")

    def test_A1_without_the_final_constraint_G06_still_waits_for_a_deferred_story(self):
        fx = self.at_g06(self.drop_sc11)
        with self.assertRaisesRegex(ValueError, r"enforced constraint with before \['\*'\] and after \['G06'\]"):
            fx.validate()
        result, deferred = self.drive(fx)
        self.assertEqual("BLOCKED", result["status"])
        self.assertEqual("behind", deferred["G06"]["class"])
        self.assertIn("I03", deferred["G06"]["items"])

    def test_A2_a_trace_only_final_constraint_is_rejected_and_never_relied_on(self):
        fx = self.at_g06(self.trace_sc11)
        with self.assertRaisesRegex(ValueError, r"needs an enforced constraint with before \['\*'\] and after \['G06'\]"):
            fx.validate()
        result, deferred = self.drive(fx)
        self.assertEqual("behind", deferred["G06"]["class"])

    def test_A3_a_deferred_independent_story_keeps_G06_unselectable_with_its_prerequisites_met(self):
        """With SC-11 present (the approved plan). The constraint and the invariant both hold G06 here; A1 and A2 prove
        the invariant alone (NC-R60 leaves this test passing, by design)."""
        fx = self.at_g06()
        result = fx.complete_until("G06")
        self.assertEqual("BLOCKED", result["status"])
        g06 = next(d for d in fx.next()["deferred"] if d["id"] == "G06")
        self.assertEqual("behind", g06["class"])
        state = cdp.resolve_state(fx.src, merged)
        self.assertFalse([d for d in state.graph["G06"] if d not in state.complete])  # its own prerequisites are met
        self.assertEqual(["I03"], result["pendingOwnerActions"])

    def test_A4_an_incomplete_authorized_amendment_item_keeps_G06_unselectable(self):
        fx = self.at_g06(hold=None)
        self.assertNext(fx.complete_until("G06"), "G06")
        state = cdp.resolve_state(fx.src, merged)
        state.amendments = state.amendments + [{"id": "Z99-T01", "kind": "new_item", "target": "", "depends_on": "",
                                                "status": "Approved", "title": "", "decision": "", "notes": ""}]
        result, _ = ep.evaluate(fx.plan(), state, fx.src)
        self.assertEqual(("BLOCKED", "G06"), (result["status"], result["item"]))
        self.assertEqual([{"class": "hard", "items": ["Z99-T01"]}], result["reasons"])

    def test_A6_a_G06_completion_recorded_while_a_required_item_is_open_is_rejected(self):
        fx = self.at_g06()
        fx.complete_until("G06")
        fx.complete("G06")  # a forged or premature completion record: I03 is still open
        for run in (fx.validate, fx.next):
            with self.subTest(run.__name__), self.assertRaisesRegex(ValueError, r"G06 is recorded complete while required items are incomplete \['I03'\]"):
                run()

    def test_A5_G06_is_selected_when_every_required_item_and_approval_is_satisfied(self):
        fx = self.at_g06(hold=None)
        result = fx.complete_until("G06")
        self.assertNext(result, "G06")
        self.assertEqual([], result["selection"]["deferred"])
        fx.complete("G06")
        self.assertEqual("COMPLETE", fx.next()["status"])


class BaselineAncestryTests(unittest.TestCase):
    """Baseline completion records verify their merge commit like amendment records (correction B)."""

    def repo_with(self, record_for_t01):
        fx, repo, head = make_repo(self)
        repo.git("checkout", "-q", "-b", "feature")
        unmerged = repo.commit("an unmerged implementation")
        repo.git("checkout", "-q", "work")
        ev = fx.evidence("T01")
        fx.edit_json("progress.json", lambda d: d["completed"].__setitem__("T01", record_for_t01(ev, fx.merge_commit, unmerged)))
        repo.set_main(repo.commit("T01 completion record"))
        return fx, repo

    def test_B1_a_merged_baseline_completion_counts(self):
        fx, repo = self.repo_with(lambda ev, merged_commit, _u: {"evidence": ev, "mergedCommit": merged_commit, "pr": "#0"})
        self.assertEqual("T02", bl.cmd_next(repo.source())["id"])

    def test_B2_an_unreachable_merge_claim_fails_closed_in_active_selection(self):
        fx, repo = self.repo_with(lambda ev, _m, unmerged: {"evidence": ev, "mergedCommit": unmerged, "pr": "#0"})
        with self.assertRaisesRegex(ValueError, "progress.json T01 mergedCommit is not a commit reachable"):
            bl.cmd_next(repo.source())
        for bad in ("not-a-sha", "", "0" * 40):
            with self.subTest(bad):
                fx.edit_json("progress.json", lambda d, b=bad: d["completed"]["T01"].__setitem__("mergedCommit", b))
                repo.set_main(repo.commit(f"T01 claims {bad!r}"))
                with self.assertRaisesRegex(ValueError, "progress.json T01 mergedCommit"):
                    bl.cmd_next(repo.source())

    def test_B3_a_future_baseline_record_without_merge_information_is_rejected(self):
        fx, repo = self.repo_with(lambda ev, _m, _u: {"evidence": ev})
        with self.assertRaisesRegex(ValueError, "progress.json T01 needs mergedCommit"):
            bl.cmd_next(repo.source())
        with self.assertRaisesRegex(ValueError, "progress.json T01 needs mergedCommit"):  # candidate validation as well
            bl.cmd_validate(cdp.FileSource(repo.root), merged)

    def test_B8_completed_T01_and_T02_select_T03(self):
        """BACKLOG-TEST-01 state C: two merged synthetic completions (fixture repository only) move the selection on."""
        fx, repo, _ = make_repo(self)
        fx.complete("T01")
        repo.set_main(repo.commit("T01 completion record"))
        result = bl.cmd_next(repo.source())
        self.assertEqual(("NEXT", "T02"), (result["status"], result["id"]))
        repo.git("checkout", "-q", "-b", "feature")
        unmerged = repo.commit("an unmerged T02 implementation")
        repo.git("checkout", "-q", "work")
        fx.complete("T02")
        fx.edit_json("progress.json", lambda d: d["completed"]["T02"].__setitem__("mergedCommit", unmerged))
        repo.set_main(repo.commit("T02 claims an unmerged commit"))
        with self.assertRaisesRegex(ValueError, "progress.json T02 mergedCommit is not a commit reachable"):
            bl.cmd_next(repo.source())  # fails closed: never T03 on an unmerged claim
        fx.edit_json("progress.json", lambda d: d["completed"]["T02"].__setitem__("mergedCommit", fx.merge_commit))
        repo.set_main(repo.commit("T02 completion record"))
        result = bl.cmd_next(repo.source())
        self.assertEqual(("NEXT", "T03"), (result["status"], result["id"]))
        self.assertEqual(repo.git("rev-parse", "refs/remotes/origin/main").stdout.strip(), result["selection"]["source"]["commit"])

    def test_B4_exactly_the_legacy_records_keep_their_historical_shape(self):
        self.assertEqual(("F01", "F02", "F03"), cdp.LEGACY_BASELINE_COMPLETIONS)
        progress = json.loads((ROOT / "docs/backlog/progress.json").read_text(encoding="utf-8"))
        without = sorted(k for k, v in progress["completed"].items() if "mergedCommit" not in v)
        self.assertEqual(["F01", "F02", "F03"], without)  # the real records: no invented identifiers
        fx, repo, _ = make_repo(self)
        self.assertEqual("T01", bl.cmd_next(repo.source())["id"])  # legacy records accepted, merged records verified
        fx.edit_json("progress.json", lambda d: d["completed"]["F04"].pop("mergedCommit"))
        repo.set_main(repo.commit("F04 record without merge information"))
        with self.assertRaisesRegex(ValueError, "progress.json F04 needs mergedCommit"):
            bl.cmd_next(repo.source())
        fx.edit_json("progress.json", lambda d: d["completed"]["F01"].__setitem__("mergedCommit", "0" * 40))
        repo.set_main(repo.commit("F01 legacy record with a false merge claim"))
        with self.assertRaisesRegex(ValueError, "progress.json F01 mergedCommit"):  # present: always verified
            bl.cmd_next(repo.source())

    def test_B5_the_repository_records_verify(self):
        """The real records, with real ancestry against this checkout's HEAD (which contains the base): deterministic
        whatever the local origin/main freshness."""
        def ancestor_of_head(commit):
            return cdp.full_sha(commit) and subprocess.run(["git", "-C", str(ROOT), "merge-base", "--is-ancestor", commit, "HEAD"],
                                                          capture_output=True).returncode == 0
        state = cdp.resolve_state(cdp.FileSource(ROOT), ancestor_of_head)
        self.assertFalse([e for e in state.errors if "progress.json" in e], state.errors)
        # BACKLOG-TEST-01: selection on the real records and plan works too, whatever has been completed since activation.
        self.assertIn(bl.cmd_next(cdp.FileSource(ROOT), ancestor_of_head)["status"], ("NEXT", "CHECKPOINT", "BLOCKED", "COMPLETE"))

    def test_B6_malformed_merge_commits_fail_closed(self):
        fx, repo, _ = make_repo(self)
        for value in (None, 1234567, [fx.merge_commit], True, fx.merge_commit + "\n", fx.merge_commit.upper()):
            for story in ("F04", "F01"):  # a merged record, and a legacy record that gains a (bad) merge claim
                with self.subTest(story=story, value=value):
                    fx.edit_json("progress.json", lambda d, s=story, v=value: d["completed"][s].__setitem__("mergedCommit", v))
                    repo.set_main(repo.commit(f"{story} mergedCommit {value!r}"))
                    with self.assertRaisesRegex(ValueError, f"progress.json {story} mergedCommit"):
                        bl.cmd_next(repo.source())
                    fx.edit_json("progress.json", lambda d, s=story: d["completed"][s].pop("mergedCommit") if s == "F01"
                                 else d["completed"][s].__setitem__("mergedCommit", fx.merge_commit))
        for value in (None, int(fx.merge_commit[:7], 16), [fx.merge_commit], fx.merge_commit + "\n"):  # amendment records too
            with self.subTest(amendment=value):
                fx.edit_json("amendment_progress.json", lambda d, v=value: d["completed"]["ENT-00"].__setitem__("mergedCommit", v))
                repo.set_main(repo.commit(f"ENT-00 mergedCommit {value!r}"))
                with self.assertRaisesRegex(ValueError, "completed ENT-00 needs a mergedCommit"):
                    bl.cmd_next(repo.source())
        fx.edit_json("amendment_progress.json", lambda d: d["completed"]["ENT-00"].__setitem__("mergedCommit", fx.merge_commit))

    def test_B7_the_validate_path_ignores_an_unflagged_ref_override_and_uses_its_own_root(self):
        fx, repo, head = make_repo(self)
        repo.git("checkout", "-q", "-b", "feature")
        unmerged = repo.commit("unmerged")
        repo.git("update-ref", "refs/remotes/origin/feature", unmerged)
        with mock.patch.dict(os.environ, {k: v for k, v in os.environ.items() if k not in ("DEFAULT_BRANCH_REF", "BACKLOG_SELECTOR_TEST")}, clear=True):
            self.assertTrue(cdp.git_is_merged(head, repo.root))
            self.assertFalse(cdp.git_is_merged(unmerged, repo.root))
        clean = {k: v for k, v in os.environ.items() if k not in ("DEFAULT_BRANCH_REF", "BACKLOG_SELECTOR_TEST")}
        with mock.patch.dict(os.environ, clean | {"DEFAULT_BRANCH_REF": "refs/remotes/origin/feature"}, clear=True):
            self.assertFalse(cdp.git_is_merged(unmerged, repo.root))  # refused without the test flag
        with mock.patch.dict(os.environ, clean | {"DEFAULT_BRANCH_REF": "refs/remotes/origin/feature", "BACKLOG_SELECTOR_TEST": "1"}, clear=True):
            self.assertTrue(cdp.git_is_merged(unmerged, repo.root))
        self.assertTrue(cdp.FileSource(repo.root).is_merged(head))
        self.assertFalse(cdp.FileSource(repo.root).is_merged(unmerged))


class FixtureIsolationTests(unittest.TestCase):
    """BACKLOG-TEST-01: scenario fixtures are independent of later real completions, blockers and approvals."""

    def test_I1_the_pinned_records_are_the_baseline_records(self):
        full = subprocess.run(["git", "-C", str(ROOT), "rev-parse", f"{BASELINE}^{{commit}}"], capture_output=True, text=True, check=True).stdout.strip()
        self.assertEqual("a6789f759b09d24f80fe3df4aea65d2c5844e00f", full)
        progress = json.loads(baseline_bytes("docs/backlog/progress.json"))
        amendments = json.loads(baseline_bytes("docs/backlog/amendment_progress.json"))
        self.assertEqual(["C01", "F01", "F02", "F03", "F04", "F05", "I01", "I02", "W01"], sorted(progress["completed"]))
        self.assertEqual(({}, []), (progress["blocked"], progress["ownerApprovedGates"]))
        self.assertEqual(["ENT-00", "F04-T04", "I01-T04", "W00"], sorted(amendments["completed"]))
        self.assertEqual(["GATE-ADR015"], sorted(amendments["approvedGates"]))
        root = Path(tempfile.mkdtemp(prefix="replan-"))
        self.addCleanup(shutil.rmtree, root, ignore_errors=True)
        fx = Fixture(root)
        for name in PINNED_RECORDS:
            self.assertEqual(baseline_bytes(f"docs/backlog/{name}"), fx.path(f"docs/backlog/{name}").read_bytes(), name)

    def test_I2_live_completions_and_approvals_never_reach_a_scenario_fixture(self):
        live_root = Path(tempfile.mkdtemp(prefix="replan-live-"))
        self.addCleanup(shutil.rmtree, live_root, ignore_errors=True)
        live = Fixture(live_root).accept_plan()
        live.complete("T01")  # stands in for later real records: a completion, an approval and a blocker
        live.approve_od6()
        self.assertEqual("T02", live.next()["id"])  # the live records do change the selection (not vacuous)
        live.edit_json("progress.json", lambda d: d["blocked"].__setitem__("W02", {"reason": "fixture", "evidence": live.evidence("W02")}))
        root = Path(tempfile.mkdtemp(prefix="replan-"))
        self.addCleanup(shutil.rmtree, root, ignore_errors=True)
        fx = Fixture(root, source=live_root).accept_plan()
        self.assertNotIn("T01", fx.json("progress.json")["completed"])
        self.assertEqual({}, fx.json("progress.json")["blocked"])
        self.assertNotIn("GATE-OD6", fx.json("amendment_progress.json")["approvedGates"])
        result = fx.next()
        self.assertEqual(("NEXT", "T01"), (result["status"], result["id"]))


class HardStopDecisionTests(FixtureTest):
    def test_C1_GATE_OD6_cannot_be_pointed_at_another_accepted_decision(self):
        fx = self.fixture()
        rows = fx.rows("dependency_amendments.csv")
        for r in rows:
            if r["id"] == "GATE-OD6":
                r["decision"] = ADR018  # Accepted in this fixture
        fx.write_rows("dependency_amendments.csv", rows)
        with self.assertRaisesRegex(ValueError, "owner gate GATE-OD6 must name the decision docs/decisions/ADR-019"):
            fx.validate()
        fx.edit_json("amendment_progress.json", lambda d: d["approvedGates"].__setitem__("GATE-OD6", {
            "decision": ADR018, "approvedOn": "2026-12-12", "approvedBy": "fixture", "record": "fixture"}))
        with self.assertRaisesRegex(ValueError, "gate GATE-OD6 must cite docs/decisions/ADR-019"):
            fx.next()


# ---------------------------------------------------------------------------------------------------------------------
# Default-branch snapshot (temporary git repositories)
# ---------------------------------------------------------------------------------------------------------------------

class SnapshotTests(unittest.TestCase):
    def test_OV18_after_activation_on_the_default_branch_next_selects_T01(self):
        fx, repo, head = make_repo(self)
        result = bl.cmd_next(repo.source())
        self.assertEqual(("NEXT", "T01"), (result["status"], result["id"]))
        self.assertEqual({"kind": "default-branch", "ref": ep.DEFAULT_REF, "commit": head}, result["selection"]["source"])  # T-07

    def test_T05_OV01_OV02_only_the_default_branch_counts(self):
        """Every input read by `next`: a working-tree (or unmerged-branch) change that WOULD change the result if it
        were read is ignored. Each case first proves the change is effective on the working tree (not vacuous)."""
        def spec(fx):  # a story that does not reach ENT-00 becomes plan-gated in the working tree (validator error)
            graph = cdp.resolve_state(fx.src, merged).graph
            row = next(r for r in fx.rows("stories.csv") if cdp.split(r["operations"]) and not cdp.reaches(graph, r["id"], "ENT-00"))
            p = fx.path("docs/api/API_Specification.md")
            op = cdp.split(row["operations"])[0]
            p.write_text(p.read_text(encoding="utf-8") + f"\n#### {op} — GET `/fixture`\nPLAN_RESTRICTED\n", encoding="utf-8")
        cases = {
            "progress (unmerged completion)": lambda fx: fx.complete("T01"),
            "stories.csv": lambda fx: fx.write_rows("stories.csv", [r | {"deps": "T02"} if r["id"] == "T01" else r for r in fx.rows("stories.csv")]),
            "technical_tasks.csv": lambda fx: fx.write_rows("technical_tasks.csv", fx.rows("technical_tasks.csv") + fx.rows("technical_tasks.csv")[:1]),
            "amendment_progress.json": lambda fx: fx.edit_json("amendment_progress.json", lambda d: d["completed"].pop("ENT-00")),
            "dependency_amendments.csv": lambda fx: fx.write_rows("dependency_amendments.csv", [r for r in fx.rows("dependency_amendments.csv") if r["id"] != "GATE-OD6"]),
            "API_Specification.md": spec,
            "decision (ADR-018)": lambda fx: fx.set_status(ADR018, "Proposed"),
            "evidence": lambda fx: fx.path("docs/evidence/C01.md").unlink(),
            "plan (committed on an unmerged branch)": lambda fx: fx.edit_plan(lambda p: p["milestones"][0].__setitem__("entries", ["W02", "T01", "T02", "T03", "D01-T04"])),
            "blocker evidence": lambda fx: fx.path("docs/billing/PAY-01.md").unlink(),
        }
        effects = {  # what the working tree yields: a specific error, or a different selection
            "progress (unmerged completion)": "NEXT T02", "stories.csv": "cycle at T01", "technical_tasks.csv": "duplicate task ID",
            "amendment_progress.json": "B01 depends on ENT-00", "dependency_amendments.csv": "GATE-OD6",
            "API_Specification.md": "must depend (transitively) on ENT-00", "decision (ADR-018)": "is not Accepted",
            "evidence": "C01 evidence missing", "plan (committed on an unmerged branch)": "NEXT W02",
            "blocker evidence": "evidence docs/billing/PAY-01.md does not exist",
        }
        for name, change in cases.items():
            with self.subTest(name):
                fx, repo, _ = make_repo(self)
                change(fx)
                if name.startswith("plan"):
                    repo.git("checkout", "-q", "-b", "feature")
                    repo.commit("an unmerged plan change")
                try:  # the change is effective when the working tree is read (not vacuous): its specific effect
                    working = bl.cmd_next(cdp.FileSource(repo.root), merged)
                    observed = f"{working['status']} {working.get('id')}"
                except (ValueError, KeyError) as e:
                    observed = str(e)
                self.assertIn(effects[name], observed, f"{name}: the working-tree change does not have its effect")
                result = bl.cmd_next(repo.source())
                self.assertEqual(("NEXT", "T01"), (result["status"], result["id"]))

    def test_T05b_a_local_branch_named_origin_main_never_shadows_the_default_branch(self):
        fx, repo, head = make_repo(self)
        fx.complete("T01")
        repo.git("checkout", "-q", "-b", "feature")
        unmerged = repo.commit("unmerged completion")
        repo.git("branch", "origin/main", unmerged)  # refs/heads/origin/main
        repo.git("tag", "origin/main", unmerged)
        result = bl.cmd_next(repo.source())
        self.assertEqual(("T01", head), (result["id"], result["selection"]["source"]["commit"]))
        for bad in ("origin/main", "HEAD", "feature", "refs/heads/feature", "-p", "refs/remotes/../heads/feature"):
            with self.subTest(bad), self.assertRaises(ep.SourceError):
                ep.GitRefSource(bad, repo=repo.root)
        repo.git("update-ref", "refs/remotes/fixture/other", head)
        self.assertEqual("override-ref", ep.GitRefSource("refs/remotes/fixture/other", repo=repo.root).describe()["kind"])
        with self.assertRaises(ep.SourceError):
            ep.GitRefSource("refs/remotes/origin/main@{1}", repo=repo.root)

    def test_T05d_symbolic_refs_replace_objects_and_git_variables_never_change_the_snapshot(self):
        fx, repo, head = make_repo(self)
        fx.complete("T01")
        repo.git("checkout", "-q", "-b", "feature")
        unmerged = repo.commit("unmerged completion")
        repo.git("replace", head, unmerged)  # git would otherwise read the unmerged tree for the resolved commit
        self.assertEqual(("T01", head), (bl.cmd_next(repo.source())["id"], bl.cmd_next(repo.source())["selection"]["source"]["commit"]))
        os.environ["GIT_DIR"] = str(Path(tempfile.gettempdir()) / "no-such-repo")
        try:
            self.assertEqual("T01", bl.cmd_next(repo.source())["id"])
        finally:
            del os.environ["GIT_DIR"]
        repo.git("replace", "-d", head)
        # A graft that makes an unmerged commit an ancestor of the default branch is ignored.
        fx.edit_json("amendment_progress.json", lambda d: d["completed"]["ENT-00"].__setitem__("mergedCommit", unmerged))
        repo.git("checkout", "-q", "work")
        cited = repo.commit("ENT-00 record cites the unmerged commit")
        parent = repo.git("rev-parse", f"{cited}^").stdout.strip()
        grafts = Path(repo.root) / repo.git("rev-parse", "--git-dir").stdout.strip() / "info" / "grafts"
        grafts.parent.mkdir(exist_ok=True)
        grafts.write_text(f"{cited} {parent} {unmerged}\n", encoding="utf-8")
        repo.set_main(cited)
        with self.assertRaisesRegex(ValueError, "ENT-00 needs a mergedCommit reachable"):
            bl.cmd_next(repo.source())
        grafts.unlink()
        repo.set_main(head)
        repo.git("symbolic-ref", "refs/remotes/origin/main", "refs/heads/feature")
        with self.assertRaisesRegex(ep.SourceError, "symbolic reference"):
            repo.source()

    def test_T05c_symlinks_and_directories_are_never_records(self):
        fx, repo, _ = make_repo(self)
        outside = repo.root / "outside.md"
        outside.write_text("§10.37 PLAN_RESTRICTED\n", encoding="utf-8")
        link = fx.path("docs/evidence/LINK-fixture.md")
        link.symlink_to(outside)
        (fx.path("docs/evidence/DIR-fixture.md")).mkdir()
        (fx.path("docs/evidence/DIR-fixture.md") / "x").write_text("x", encoding="utf-8")
        repo.set_main(repo.commit("a symlink and a directory under docs/evidence"))
        for path in ("docs/evidence/LINK-fixture.md", "docs/evidence/DIR-fixture.md"):
            with self.subTest(path):
                self.assertIsNone(cdp.evidence_text(path, cdp.FileSource(repo.root)))
                self.assertIsNone(cdp.evidence_text(path, repo.source()))
                self.assertFalse(repo.source().exists(path))
                with self.assertRaises(ep.SourceError):
                    repo.source().read_text(path)

    def test_T06_OV04_missing_ref_shallow_history_missing_file_and_invalid_evidence_fail_closed(self):
        fx, repo, _ = make_repo(self)
        with self.assertRaisesRegex(ep.SourceError, "git fetch origin main"):
            ep.GitRefSource("refs/remotes/origin/nope", repo=repo.root)
        with self.assertRaisesRegex(ep.SourceError, "full remote-tracking name"):
            ep.GitRefSource("origin/main", repo=repo.root)
        (fx.path(ep.PLAN_PATH)).unlink()
        repo.set_main(repo.commit("plan removed"))
        with self.assertRaisesRegex(ep.SourceError, "is not a regular file on refs/remotes/origin/main"):
            bl.cmd_next(repo.source())
        fx2, repo2, _ = make_repo(self)
        fx2.path("docs/evidence/C01.md").unlink()
        repo2.set_main(repo2.commit("evidence removed"))
        with self.assertRaisesRegex(ValueError, "C01 evidence missing"):  # missing on the default branch
            bl.cmd_next(repo2.source())
        clone = Path(tempfile.mkdtemp(prefix="replan-shallow-"))
        self.addCleanup(shutil.rmtree, clone, ignore_errors=True)
        repo.git("branch", "-f", "main", "refs/remotes/origin/main")
        subprocess.run(["git", "clone", "-q", "--depth", "1", "--branch", "main", f"file://{repo.root}", str(clone / "c")],
                       check=True, capture_output=True, env=GIT_ENV)
        with self.assertRaisesRegex(ep.SourceError, "shallow"):
            ep.GitRefSource(repo=clone / "c")

    def test_T06_cli_fails_closed_with_the_remedy(self):
        refused = subprocess.run([sys.executable, str(SCRIPTS / "backlog.py"), "next"], capture_output=True, text=True,
                                 env={**os.environ, "DEFAULT_BRANCH_REF": "refs/remotes/origin/main"})
        self.assertEqual(2, refused.returncode)
        self.assertIn("DEFAULT_BRANCH_REF is for tests only", refused.stderr)
        result = subprocess.run([sys.executable, str(SCRIPTS / "backlog.py"), "next"], capture_output=True, text=True,
                                env={**os.environ, "DEFAULT_BRANCH_REF": "refs/remotes/origin/does-not-exist", "BACKLOG_SELECTOR_TEST": "1"})
        self.assertEqual(2, result.returncode)
        self.assertEqual("", result.stdout)
        self.assertIn("BACKLOG INVALID", result.stderr)
        self.assertIn("git fetch origin main", result.stderr)

    def test_T26_OV03_candidate_validation_works_before_the_plan_is_on_the_default_branch(self):
        fx, repo, _ = make_repo(self)
        fx.path(ep.PLAN_PATH).unlink()
        repo.set_main(repo.commit("default branch without a plan"))
        shutil.copy2(ROOT / ep.PLAN_PATH, fx.path(ep.PLAN_PATH))  # the candidate plan exists only in the working tree
        self.assertTrue(bl.cmd_validate(cdp.FileSource(repo.root), merged)[-1].startswith("OK"))
        with self.assertRaises(ep.SourceError):
            bl.cmd_next(repo.source())

    def test_T31_one_resolved_commit_for_every_read_and_ancestry_check(self):
        fx, repo, head = make_repo(self)
        src = repo.source()
        fx.complete("T01")
        moved = repo.commit("T01 completed")
        repo.set_main(moved)  # the ref moves after the source was resolved
        self.assertEqual(head, src.sha)
        self.assertEqual(("NEXT", "T01"), (bl.cmd_next(src)["status"], bl.cmd_next(src)["id"]))
        self.assertFalse(src.is_merged(moved))  # ancestry is checked against the resolved SHA, not the moved ref
        self.assertEqual("T02", bl.cmd_next(repo.source())["id"])

    def test_T32_unsafe_record_paths_are_rejected_without_a_git_call(self):
        for bad in ("../x.md", "/etc/passwd", "-n", "docs//x.md", "docs/../x.md", "docs/./x.md", ""):
            with self.subTest(bad):
                with self.assertRaises(ValueError):
                    cdp.safe_path(bad)
                self.assertIsNone(cdp.evidence_text(bad))
        fx, repo, _ = make_repo(self)
        src = repo.source()
        calls = []
        original = src._git
        src._git = lambda *a, **k: calls.append(a) or original(*a, **k)
        with self.assertRaises(ValueError):
            src.read_text("../outside")
        self.assertFalse(src.exists("-p"))
        self.assertEqual([], calls)


# ---------------------------------------------------------------------------------------------------------------------
# Compatibility and determinism
# ---------------------------------------------------------------------------------------------------------------------

class CompatibilityTests(FixtureTest):
    def test_T24_cli_fields_and_result_shapes(self):
        fx = self.fixture()
        result = fx.next()
        self.assertTrue(set(OLD_FIELDS) <= set(result), set(OLD_FIELDS) - set(result))
        f01 = fx.show("F01")
        self.assertTrue(set(OLD_FIELDS) <= set(f01))
        self.assertEqual("amendment_item", fx.show("D01-T04")["kind"])
        self.assertEqual("gate", fx.show("GATE-OD6")["kind"])
        with self.assertRaises(KeyError):
            fx.show("NOPE")
        validated = subprocess.run([sys.executable, str(SCRIPTS / "backlog.py"), "validate"], capture_output=True, text=True)
        self.assertEqual(0, validated.returncode, validated.stderr)
        self.assertIn("50 entries", validated.stdout)

    def test_T23_OV17_selection_is_deterministic_across_hash_seeds(self):
        fx = self.fixture()
        fx.complete_until("N02")
        program = (f"import sys, json; sys.path.insert(0, {str(SCRIPTS)!r}); import backlog, check_dependency_plan as c; "
                   f"print(json.dumps(backlog.cmd_next(c.FileSource({str(fx.root)!r}), lambda _c: True), sort_keys=False))")
        outputs = set()
        for seed in ("0", "1", "2", "random"):
            run = subprocess.run([sys.executable, "-c", program], capture_output=True, text=True,
                                 env={**os.environ, "PYTHONHASHSEED": seed})
            self.assertEqual(0, run.returncode, run.stderr)
            outputs.add(run.stdout.replace(str(fx.root), "<root>"))
        self.assertEqual(1, len(outputs))

    def test_T27_OV14_the_validator_is_unchanged_on_unchanged_data(self):
        """Old (design baseline) and new validators agree on the pre-change data: in-process on valid and invalid
        inputs, and as command-line programs (stdout, stderr, exit code) in a temporary git repository."""
        fx = self.fixture()
        fx.path("docs/backlog/dependency_amendments.csv").write_text(at_baseline("docs/backlog/dependency_amendments.csv"), encoding="utf-8")
        old = old_validator(fx.root)
        src = fx.src
        inputs = (cdp.baseline_graph(src), cdp.read_csv("dependency_amendments.csv", src), cdp.read_json("progress.json", src),
                  cdp.read_json("amendment_progress.json", src), cdp.plan_gated_stories(src))
        self.assertEqual(old["check"](*inputs, merged), cdp.check(*inputs, merged, src))
        for label, mutate in (("drop W03 entitlement edge", lambda a: [r for r in a if not (r["kind"] == "added_dependency" and r["target"] == "W03")]),
                              ("unknown dependency", lambda a: [dict(r, depends_on="F02;NOPE") if r["id"] == "W00" else r for r in a])):
            with self.subTest(label):
                amendments = mutate(copy.deepcopy(inputs[1]))
                outcomes = []
                for run in (lambda: old["check"](inputs[0], amendments, *inputs[2:], merged),
                            lambda: cdp.check(inputs[0], amendments, *inputs[2:], merged, src)):
                    try:
                        outcomes.append(run())
                    except ValueError as e:
                        outcomes.append(("ValueError", str(e)))
                self.assertEqual(outcomes[0], outcomes[1])
        self.assertEqual(old["topological"](old["amended_graph"](inputs[0], inputs[1]), ["K01"]),
                         cdp.topological(cdp.amended_graph(inputs[0], inputs[1]), ["K01"]))

        fx2, repo, _ = make_repo(self)
        fx2.path("docs/backlog/dependency_amendments.csv").write_text(at_baseline("docs/backlog/dependency_amendments.csv"), encoding="utf-8")
        (repo.root / "scripts").mkdir()
        (repo.root / "scripts" / "old_validator.py").write_text(at_baseline("scripts/check_dependency_plan.py"), encoding="utf-8")
        shutil.copy2(SCRIPTS / "check_dependency_plan.py", repo.root / "scripts" / "check_dependency_plan.py")
        repo.set_main(repo.commit("pre-change data and both validators"))
        env = {k: v for k, v in os.environ.items() if k != "DEFAULT_BRANCH_REF"}
        runs = [subprocess.run([sys.executable, str(repo.root / "scripts" / name)], capture_output=True, text=True, env=env)
                for name in ("old_validator.py", "check_dependency_plan.py")]
        self.assertEqual(0, runs[0].returncode, runs[0].stderr)
        self.assertEqual((runs[0].returncode, runs[0].stdout, runs[0].stderr), (runs[1].returncode, runs[1].stdout, runs[1].stderr))

if __name__ == "__main__":
    unittest.main()
