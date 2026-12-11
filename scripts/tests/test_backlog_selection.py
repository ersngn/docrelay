"""BACKLOG-REPLAN-01: execution plan, shared resolver and deterministic selector (docs/evidence/BACKLOG-REPLAN-01.md §11).

Fixtures are copies of the repository's real records (backlog, API Specification, decisions, evidence) in a temporary
directory, edited per test. Default-branch behaviour is tested against temporary git repositories. Test names carry the
design ids (T-01..T-33, T-17b, T-19b) and the owner's verification items (OV-1..OV-18).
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
GIT_ENV = {**os.environ, "GIT_AUTHOR_NAME": "fixture", "GIT_AUTHOR_EMAIL": "fixture@example.invalid",
           "GIT_COMMITTER_NAME": "fixture", "GIT_COMMITTER_EMAIL": "fixture@example.invalid", "GIT_CONFIG_NOSYSTEM": "1"}


def merged(_commit):
    return True


# ---------------------------------------------------------------------------------------------------------------------
# Fixture helpers
# ---------------------------------------------------------------------------------------------------------------------

class Fixture:
    """A copy of today's records. `accept_plan()` makes ADR-018 Accepted (the post-activation state)."""

    def __init__(self, root: Path):
        self.root = root
        for rel in COPY:
            src, dst = ROOT / rel, root / rel
            dst.parent.mkdir(parents=True, exist_ok=True)
            (shutil.copytree if src.is_dir() else shutil.copy2)(src, dst)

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
        p = self.path(rel)
        text = p.read_text(encoding="utf-8")
        text = re.sub(r"^- \*\*Status:\*\*.*$", f"- **Status:** {status}", text, count=1, flags=re.MULTILINE)
        p.write_text(text, encoding="utf-8")

    def accept_plan(self):
        self.set_status(ADR018, "**Accepted** (fixture)")
        return self

    def evidence(self, item):
        rel = f"docs/evidence/{item}-fixture.md"
        self.path(rel).write_text(f"fixture evidence for {item}\n", encoding="utf-8")
        return rel

    def approve_od6(self, adr_status="**Accepted** (fixture)"):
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
                "evidence": ev, "mergedCommit": "abcdef1", "pr": "#0"}))
            return None
        ev = self.evidence(item)

        def record(d):
            if item in ep.HUMAN_GATES and item not in d["ownerApprovedGates"]:
                d["ownerApprovedGates"].append(item)
            d["completed"][item] = {"evidence": ev}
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

    def source(self, ref="origin/main"):
        return ep.GitRefSource(ref, repo=self.root)


def make_repo(test, accept=True):
    """Today's records committed as origin/main; amendment merged commits point at the repository's first commit."""
    root = Path(tempfile.mkdtemp(prefix="replan-git-"))
    test.addCleanup(shutil.rmtree, root, ignore_errors=True)
    fx = Fixture(root)
    repo = GitRepo(root)
    first = repo.commit("records")
    fx.edit_json("amendment_progress.json", lambda d: [r.__setitem__("mergedCommit", first) for r in d["completed"].values()])
    if accept:
        fx.accept_plan()
    head = repo.commit("main")
    repo.set_main(head)
    return fx, repo, head


class FixtureTest(unittest.TestCase):
    def fixture(self, accept=True):
        root = Path(tempfile.mkdtemp(prefix="replan-"))
        self.addCleanup(shutil.rmtree, root, ignore_errors=True)
        fx = Fixture(root)
        return fx.accept_plan() if accept else fx

    def assertNext(self, result, item):
        self.assertEqual("NEXT", result["status"], result)
        self.assertEqual(item, result["id"])


# ---------------------------------------------------------------------------------------------------------------------
# Resolver and plan validation
# ---------------------------------------------------------------------------------------------------------------------

class ResolverTests(FixtureTest):
    def test_T01_graph_parity_with_the_validator_and_the_csv_parser(self):
        state = cdp.resolve_state(cdp.FileSource(ROOT), merged)
        self.assertEqual(cdp.amended_graph(cdp.baseline_graph(), cdp.read_csv("dependency_amendments.csv")), state.graph)
        for row in cdp.read_csv("stories.csv"):
            self.assertEqual(set(row["deps"].splitlines()), set(cdp.split(row["deps"])), row["id"])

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
        self.assertTrue(any("B03 must depend (transitively) on GATE-OD6" in e for e in errors), errors)
        self.assertFalse(any("D02 must" in e for e in errors), errors)  # D02 still reaches the gate through K01

    def test_T11_a_completion_record_without_GATE_OD6_is_rejected(self):
        fx = self.fixture()
        fx.edit_json("progress.json", lambda d: d["completed"].__setitem__("W03", {"evidence": fx.evidence("W03")}))
        state = cdp.resolve_state(fx.src, merged)
        self.assertTrue(any("W03 complete before amendment prerequisites ['GATE-OD6']" in e for e in state.errors), state.errors)

    def test_OV15_OV16_the_plan_holds_49_items_once_and_no_non_MVP_item(self):
        plan = json.loads((ROOT / ep.PLAN_PATH).read_text(encoding="utf-8"))
        order = ep.plan_order(plan)
        self.assertEqual(49, len(order))
        self.assertEqual(49, len(set(order)))
        state = cdp.resolve_state(cdp.FileSource(ROOT), merged)
        remaining = {r["id"] for r in state.stories if r["phase"] == "MVP" and r["id"] not in state.complete}
        self.assertEqual(remaining | {"D01-T04", "G01-T04"}, set(order))
        phases = {r["id"]: r["phase"] for r in state.stories}
        self.assertFalse([e for e in order if phases.get(e, "MVP") != "MVP"])

    def test_the_approved_revision_3_order(self):
        plan = json.loads((ROOT / ep.PLAN_PATH).read_text(encoding="utf-8"))
        self.assertEqual(
            "T01 T02 T03 W02 D01-T04 B01 B02 I04 U01 N01 K01 A01 K02 K03 A02 A03 R00 R02 W03 W04 D01 D02 D03 R01 D04 R03 "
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
            (lambda p: p["approval"].pop("decision"), "approved plan needs"),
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

    def test_T33_the_plan_is_inactive_until_ADR_018_is_accepted(self):
        fx = self.fixture(accept=False)
        with self.assertRaisesRegex(ValueError, "not Accepted"):
            fx.next()
        fx.set_status(ADR018, "Accepted in part (fixture)")
        with self.assertRaisesRegex(ValueError, "not Accepted"):
            fx.next()
        self.assertTrue(fx.validate()[-1].startswith("OK"))  # candidate validation is still available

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
        expected = ("T01 T02 T03 W02 D01-T04 [GATE-OD6] B01 B02 I04 U01 N01 K01 A01 K02 K03 A02 A03 R00 R02 W03 W04 "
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
        fx.set_status(decision, "**Accepted** (fixture)")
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
# Default-branch snapshot (temporary git repositories)
# ---------------------------------------------------------------------------------------------------------------------

class SnapshotTests(unittest.TestCase):
    def test_OV18_after_activation_on_the_default_branch_next_selects_T01(self):
        fx, repo, head = make_repo(self)
        result = bl.cmd_next(repo.source())
        self.assertNext = None
        self.assertEqual(("NEXT", "T01"), (result["status"], result["id"]))
        self.assertEqual({"kind": "default-branch", "ref": "origin/main", "commit": head}, result["selection"]["source"])  # T-07

    def test_T05_OV01_OV02_only_the_default_branch_counts(self):
        cases = {
            "completion": lambda fx: fx.complete("T01"),
            "plan": lambda fx: fx.edit_plan(lambda p: p["milestones"][0].__setitem__("entries", ["W02", "T01", "T02", "T03", "D01-T04"])),
            "stories": lambda fx: fx.write_rows("stories.csv", [r | {"deps": ""} if r["id"] == "T02" else r for r in fx.rows("stories.csv")]),
            "decision": lambda fx: fx.set_status(ADR018, "Proposed"),
            "evidence": lambda fx: fx.path("docs/evidence/C01.md").unlink(),
        }
        for name, change in cases.items():
            with self.subTest(name):
                fx, repo, _ = make_repo(self)
                change(fx)  # working tree only
                if name == "plan":
                    repo.git("checkout", "-q", "-b", "feature")
                    repo.commit("an unmerged plan change")  # committed, but only on a feature branch
                result = bl.cmd_next(repo.source())
                self.assertEqual(("NEXT", "T01"), (result["status"], result["id"]))

    def test_T06_OV04_missing_ref_shallow_history_missing_file_and_invalid_evidence_fail_closed(self):
        fx, repo, _ = make_repo(self)
        with self.assertRaisesRegex(ep.SourceError, "git fetch origin main"):
            ep.GitRefSource("refs/remotes/origin/nope", repo=repo.root)
        (fx.path(ep.PLAN_PATH)).unlink()
        repo.set_main(repo.commit("plan removed"))
        with self.assertRaisesRegex(ep.SourceError, "does not exist on origin/main"):
            bl.cmd_next(repo.source())
        fx2, repo2, _ = make_repo(self)
        fx2.path("docs/evidence/C01.md").unlink()
        repo2.set_main(repo2.commit("evidence removed"))
        with self.assertRaises(AssertionError):  # a completion whose evidence is missing on the default branch
            bl.cmd_next(repo2.source())
        clone = Path(tempfile.mkdtemp(prefix="replan-shallow-"))
        self.addCleanup(shutil.rmtree, clone, ignore_errors=True)
        repo.git("branch", "-f", "main", "refs/remotes/origin/main")
        subprocess.run(["git", "clone", "-q", "--depth", "1", "--branch", "main", f"file://{repo.root}", str(clone / "c")],
                       check=True, capture_output=True, env=GIT_ENV)
        with self.assertRaisesRegex(ep.SourceError, "shallow"):
            ep.GitRefSource("origin/main", repo=clone / "c")

    def test_T06_cli_fails_closed_with_the_remedy(self):
        result = subprocess.run([sys.executable, str(SCRIPTS / "backlog.py"), "next"], capture_output=True, text=True,
                                env={**os.environ, "DEFAULT_BRANCH_REF": "refs/remotes/origin/does-not-exist"})
        self.assertEqual(2, result.returncode)
        self.assertEqual("", result.stdout)
        self.assertIn("BACKLOG INVALID", result.stderr)
        self.assertIn("git fetch origin main", result.stderr)

    def test_T26_OV03_candidate_validation_works_before_the_plan_is_on_the_default_branch(self):
        fx, repo, _ = make_repo(self)
        fx.path(ep.PLAN_PATH).unlink()
        repo.set_main(repo.commit("default branch without a plan"))
        Fixture.__init__  # noqa: B018 (documentation: the working tree below is the candidate)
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
        self.assertIn("49 entries", validated.stdout)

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
        """Old (design-approved baseline) and new validators agree on the pre-change data, including on invalid data."""
        old_source = subprocess.run(["git", "-C", str(ROOT), "show", "a6789f7:scripts/check_dependency_plan.py"],
                                    capture_output=True, text=True, check=True).stdout
        old_csv = subprocess.run(["git", "-C", str(ROOT), "show", "a6789f7:docs/backlog/dependency_amendments.csv"],
                                 capture_output=True, text=True, check=True).stdout
        fx = self.fixture()
        fx.path("docs/backlog/dependency_amendments.csv").write_text(old_csv, encoding="utf-8")
        namespace = {"__name__": "old_validator", "__file__": str(fx.root / "scripts" / "check_dependency_plan.py")}
        exec(compile(old_source, "old_validator", "exec"), namespace)  # noqa: S102 (repository's own historical code)
        old = type("Old", (), namespace)
        src = fx.src
        inputs = (cdp.baseline_graph(src), cdp.read_csv("dependency_amendments.csv", src), cdp.read_json("progress.json", src),
                  cdp.read_json("amendment_progress.json", src), cdp.plan_gated_stories(src))
        self.assertEqual(namespace["check"](*inputs, merged), cdp.check(*inputs, merged, src))
        for label, mutate in (("drop W03 entitlement edge", lambda a: [r for r in a if not (r["kind"] == "added_dependency" and r["target"] == "W03")]),
                              ("unknown dependency", lambda a: [dict(r, depends_on="F02;NOPE") if r["id"] == "W00" else r for r in a])):
            with self.subTest(label):
                amendments = mutate(copy.deepcopy(inputs[1]))
                try:
                    expected = namespace["check"](inputs[0], amendments, *inputs[2:], merged)
                except ValueError as e:
                    expected = ("ValueError", str(e))
                try:
                    actual = cdp.check(inputs[0], amendments, *inputs[2:], merged, src)
                except ValueError as e:
                    actual = ("ValueError", str(e))
                self.assertEqual(expected, actual)
        self.assertEqual(namespace["topological"](namespace["amended_graph"](inputs[0], inputs[1]), ["K01"]),
                         cdp.topological(cdp.amended_graph(inputs[0], inputs[1]), ["K01"]))
        del old


if __name__ == "__main__":
    unittest.main()
