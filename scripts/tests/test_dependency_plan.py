import copy
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import check_dependency_plan as plan  # noqa: E402

ACCEPTED_ADR = "docs/decisions/ADR-013-tenant-persistence-roles-and-rls.md"  # Status: Accepted
EVIDENCE_DIR = Path(__file__).resolve().parents[2] / "docs/evidence"


def merged(_commit):
    return True


def not_merged(_commit):
    return False


class DependencyPlanTests(unittest.TestCase):
    def setUp(self):
        self.baseline = plan.baseline_graph()
        self.amendments = plan.read_csv("dependency_amendments.csv")
        self.gated = plan.plan_gated_stories()
        self.progress = {"completed": {"F01": {}, "F02": {}}, "blocked": {"F04": "waits for W00"}}
        self.empty = {"schemaVersion": 1, "approvedGates": {}, "completed": {}}
        self.w00_evidence = self.evidence_file("§10.5 §10.11 §10.12 §10.14")

    def evidence_file(self, text):
        """Temporary evidence under docs/evidence (required location); removed after the test."""
        handle = tempfile.NamedTemporaryFile("w", suffix=".md", dir=EVIDENCE_DIR, delete=False, encoding="utf-8")
        handle.write(text)
        handle.close()
        path = Path(handle.name)
        self.addCleanup(path.unlink, missing_ok=True)
        return str(path.relative_to(EVIDENCE_DIR.parents[1]))

    def run_check(self, amendments=None, progress=None, amendment_progress=None, is_merged=merged):
        return plan.check(self.baseline, amendments or self.amendments, progress or self.progress,
                          amendment_progress or self.empty, self.gated, is_merged)

    def with_accepted_gate(self):
        """Amendments whose gate cites an Accepted ADR, plus a valid owner approval record."""
        amendments = copy.deepcopy(self.amendments)
        for a in amendments:
            if a["id"] == "GATE-ADR015":
                a["decision"] = ACCEPTED_ADR
        record = {"schemaVersion": 1, "approvedGates": {"GATE-ADR015": {
            "decision": ACCEPTED_ADR, "approvedOn": "2026-11-30", "approvedBy": "owner", "record": "PR #8"}},
            "completed": {}}
        return amendments, record

    def w00_done(self, record, **overrides):
        entry = {"evidence": self.w00_evidence, "mergedCommit": "abcdef1", "pr": "#9"} | overrides
        record = copy.deepcopy(record)
        record["completed"]["W00"] = entry
        return record

    # ---------- graph ----------

    def test_repository_plan_is_valid(self):
        self.assertEqual([], self.run_check())

    def test_both_premise_cycles_exist_in_the_baseline(self):
        for source, target, members in (("F04", "W01", {"F04", "I01", "I02", "W01"}), ("W01", "B01", {"W01", "B01"})):
            implied = {k: set(v) for k, v in self.baseline.items()}
            implied[source].add(target)
            cycle = plan.find_cycle(implied)
            self.assertIsNotNone(cycle)
            self.assertTrue(members <= set(cycle), cycle)

    def test_amended_order(self):
        order = plan.topological(plan.amended_graph(self.baseline, self.amendments), ["K01", "B01"])
        for before, after in (("GATE-ADR015", "W00"), ("W00", "F04"), ("F04-T04", "F04"), ("I01-T04", "I01"),
                              ("I02", "W01"), ("W01", "B01"), ("ENT-00", "K01"), ("ENT-00", "B01")):
            self.assertLess(order.index(before), order.index(after), f"{before} before {after}")

    def test_plan_gated_stories_are_derived_from_the_api_specification(self):
        self.assertTrue({"W03", "K01", "K02", "D02", "B03"} <= self.gated, self.gated)

    def test_plan_gated_story_without_entitlement_port_is_rejected(self):
        amendments = [a for a in self.amendments if not (a["kind"] == "added_dependency" and a["target"] == "W03")]
        errors = self.run_check(amendments=amendments)
        self.assertTrue(any("plan-gated story W03" in e for e in errors), errors)

    def test_w01_depending_on_billing_reintroduces_the_cycle(self):
        amendments = self.amendments + [{"id": "W01", "kind": "added_dependency", "target": "W01", "title": "",
                                         "depends_on": "B01", "status": "", "decision": "", "notes": ""}]
        errors = self.run_check(amendments=amendments)
        self.assertTrue(any("cycle" in e for e in errors), errors)

    def test_f04_without_registry_dependency_is_rejected(self):
        amendments = [a for a in self.amendments if not (a["kind"] == "added_dependency" and a["target"] == "F04")]
        amendments = [dict(a, depends_on="F03") if a["id"] == "F04-T04" else a for a in amendments]
        errors = self.run_check(amendments=amendments)
        self.assertTrue(any("F04 must depend" in e for e in errors), errors)

    def test_w00_depending_on_identity_reintroduces_a_cycle(self):
        amendments = [dict(a, depends_on="F02;GATE-ADR015;I02") if a["id"] == "W00" else a for a in self.amendments]
        self.assertTrue(any("cycle" in e for e in self.run_check(amendments=amendments)))

    def test_unknown_dependencies_are_rejected(self):
        amendments = [dict(a, depends_on="F02;NOPE") if a["id"] == "W00" else a for a in self.amendments]
        with self.assertRaises(ValueError):
            self.run_check(amendments=amendments)

    # ---------- approvals ----------

    def test_gate_approval_requires_an_accepted_adr(self):
        handle = tempfile.NamedTemporaryFile("w", suffix=".md", dir=EVIDENCE_DIR.parent / "decisions",
                                             delete=False, encoding="utf-8")
        handle.write("# ADR-999 fixture\n\n- **Status:** Proposed\n")
        handle.close()
        self.addCleanup(Path(handle.name).unlink, missing_ok=True)
        proposed = str(Path(handle.name).relative_to(EVIDENCE_DIR.parents[1]))
        amendments = [dict(a, decision=proposed) if a["id"] == "GATE-ADR015" else a for a in self.amendments]
        record = {"schemaVersion": 1, "approvedGates": {"GATE-ADR015": {
            "decision": proposed, "approvedOn": "2026-11-30", "approvedBy": "owner", "record": "PR #8"}},
            "completed": {}}
        errors = self.run_check(amendments, amendment_progress=record)
        self.assertTrue(any("Status is not Accepted" in e for e in errors), errors)

    def test_gate_approval_must_cite_the_gate_decision_and_be_complete(self):
        amendments, record = self.with_accepted_gate()
        wrong = copy.deepcopy(record)
        wrong["approvedGates"]["GATE-ADR015"]["decision"] = "docs/decisions/ADR-012-f01-foundation-toolchain-and-layout.md"
        incomplete = copy.deepcopy(record)
        del incomplete["approvedGates"]["GATE-ADR015"]["approvedBy"]
        self.assertTrue(any("must cite" in e for e in self.run_check(amendments, amendment_progress=wrong)))
        self.assertTrue(any("lacks" in e for e in self.run_check(amendments, amendment_progress=incomplete)))
        self.assertEqual([], self.run_check(amendments, amendment_progress=record))

    def test_unknown_gate_or_item_ids_are_rejected(self):
        record = {"schemaVersion": 1, "approvedGates": {"GATE-NOPE": {}}, "completed": {"F03": {}}}
        errors = self.run_check(amendment_progress=record)
        self.assertTrue(any("GATE-NOPE" in e for e in errors), errors)
        self.assertTrue(any("completed F03 is not a new_item" in e for e in errors), errors)

    # ---------- completion evidence ----------

    def test_w00_completion_needs_approved_gate(self):
        errors = self.run_check(amendment_progress=self.w00_done(self.empty))
        self.assertTrue(any("incomplete prerequisites ['GATE-ADR015']" in e for e in errors), errors)

    def test_w00_completion_needs_merged_commit_evidence_and_pr(self):
        amendments, record = self.with_accepted_gate()
        cases = {
            "evidence file": self.w00_done(record, evidence="docs/evidence/W00-missing.md"),
            "evidence outside": self.w00_done(record, evidence="README.md"),
            "bad sha": self.w00_done(record, mergedCommit="not-a-sha"),
            "pr": self.w00_done(record, pr=""),
        }
        for label, case in cases.items():
            self.assertTrue(self.run_check(amendments, amendment_progress=case), label)
        unmerged = self.run_check(amendments, amendment_progress=self.w00_done(record), is_merged=not_merged)
        self.assertTrue(any("reachable from the default branch" in e for e in unmerged), unmerged)

    def test_f04_hold_is_required_until_w00_is_verifiably_complete(self):
        amendments, record = self.with_accepted_gate()
        unheld = {"completed": {"F01": {}, "F02": {}}, "blocked": {}}
        self.assertTrue(any("blocked" in e for e in self.run_check(amendments, unheld, record)))
        # A recorded but unverifiable W00 (not merged) does not release the hold.
        self.assertTrue(any("blocked" in e for e in self.run_check(amendments, unheld, self.w00_done(record), not_merged)))
        self.assertEqual([], self.run_check(amendments, unheld, self.w00_done(record)))

    def test_baseline_completion_before_amendment_prerequisites_is_rejected(self):
        progress = {"completed": {"F01": {}, "F02": {}, "F03": {}, "F04": {}}, "blocked": {}}
        errors = self.run_check(progress=progress)
        self.assertTrue(any("records F04 complete before amendment prerequisites" in e for e in errors), errors)

    def test_completion_evidence_must_cite_owned_security_tests(self):
        amendments, record = self.with_accepted_gate()
        partial = self.w00_done(record, evidence=self.evidence_file("§10.5 §10.11 §10.12"))
        errors = self.run_check(amendments, amendment_progress=partial)
        self.assertTrue(any("security tests [14]" in e for e in errors), errors)
        # "§10.1" must not be satisfied by "§10.12" and similar prefixes.
        self.assertEqual([1], plan.missing_security_tests("W01", Path(self.evidence_file(
            " ".join(f"§10.{n}" for n in plan.REQUIRED_SECURITY_TESTS["W01"] if n != 1) + " §10.12"))))

    def test_baseline_w01_completion_must_cite_its_security_tests(self):
        progress = {"completed": {"F01": {}, "F02": {}, "W01": {"evidence": self.evidence_file("§10.29")}},
                    "blocked": {"F04": "hold"}}
        errors = plan.check(self.baseline, self.amendments, progress, self.empty, self.gated, merged)
        self.assertTrue(any("progress.json W01 evidence does not cite" in e for e in errors), errors)

    def test_security_test_ownership_covers_all_40_tests(self):
        owned = [n for tests in plan.REQUIRED_SECURITY_TESTS.values() for n in tests]
        self.assertEqual(set(range(1, 41)), set(owned))
        self.assertTrue({20, 24, 39, 40} <= set(plan.REQUIRED_SECURITY_TESTS["I01-T04"]))

    def test_i01_t04_must_not_depend_on_n01(self):
        amendments = [dict(a, depends_on="F04;GATE-ADR015;N01") if a["id"] == "I01-T04" else a for a in self.amendments]
        errors = self.run_check(amendments=amendments)
        self.assertTrue(any("cycle" in e or "must not depend on N01" in e for e in errors), errors)

    def test_accepted_status_pattern_allows_bold(self):
        self.assertTrue(plan.ACCEPTED.search("- **Status:** **Accepted** by the owner"))
        self.assertTrue(plan.ACCEPTED.search("- **Status:** Accepted (owner)"))
        self.assertFalse(plan.ACCEPTED.search("- **Status:** Proposed; will be Accepted later"))

    def test_carried_forward_requirements_are_enforced_on_completion_evidence(self):
        w01_tests = " ".join(f"§10.{n}" for n in plan.REQUIRED_SECURITY_TESTS["W01"])
        without = {"completed": {"F01": {}, "F02": {}, "W01": {"evidence": self.evidence_file(w01_tests)},
                                 "F04": {"evidence": self.evidence_file("registry FK checked")}},
                   "blocked": {"F04": "hold"}}
        errors = plan.check(self.baseline, self.amendments, without, self.empty, self.gated, merged)
        self.assertTrue(any("W01 evidence lacks required statements ['§10.11 WITH CHECK', '§10.37 W01 part']" in e for e in errors), errors)
        self.assertTrue(any("F04 evidence lacks required statements ['ON DELETE RESTRICT']" in e for e in errors), errors)
        self.assertEqual(["§10.37 W01 part"], plan.missing_evidence_phrases("W01", Path(self.evidence_file(w01_tests + " §10.11 WITH CHECK"))))
        self.assertEqual([], plan.missing_evidence_phrases("W01", Path(self.evidence_file(w01_tests + " §10.11 WITH CHECK §10.37 W01 part"))))

    def test_section_10_37_is_split_between_w01_and_ent_00_and_neither_part_can_be_skipped(self):
        # ADR-015 A9 (owner decision D-11): W01 keeps §10.37 (its part) and ENT-00 must prove the PLAN_RESTRICTED part.
        self.assertIn(37, plan.REQUIRED_SECURITY_TESTS["W01"])
        self.assertIn("§10.37 W01 part", plan.REQUIRED_EVIDENCE_PHRASES["W01"])
        self.assertEqual(["§10.37 PLAN_RESTRICTED"], plan.missing_evidence_phrases("ENT-00", Path(self.evidence_file("NoEntitlementQuery answers None"))))
        self.assertEqual([], plan.missing_evidence_phrases("ENT-00", Path(self.evidence_file("§10.37 PLAN_RESTRICTED proven by a gated probe"))))
        self.assertEqual(["§10.37 W01 part"], plan.missing_evidence_phrases("W01", Path(self.evidence_file("§10.37 §10.11 WITH CHECK"))))

    def test_amendment_item_completion_must_carry_its_required_statements(self):
        amendments, record = self.with_accepted_gate()
        done = self.w00_done(record, evidence=self.evidence_file("§10.5 §10.11 §10.12 §10.14"))
        original = dict(plan.REQUIRED_EVIDENCE_PHRASES)
        try:
            plan.REQUIRED_EVIDENCE_PHRASES["W00"] = ["a required W00 statement"]
            errors = self.run_check(amendments, amendment_progress=done)
            self.assertTrue(any("completed W00 evidence lacks required statements ['a required W00 statement']" in e for e in errors), errors)
        finally:
            plan.REQUIRED_EVIDENCE_PHRASES.clear()
            plan.REQUIRED_EVIDENCE_PHRASES.update(original)

    def test_b01_must_depend_on_the_entitlement_port(self):
        amendments = [a for a in self.amendments if not (a["id"] == "B01" and "ENT-00" in a.get("depends_on", ""))]
        errors = self.run_check(amendments=amendments)
        self.assertTrue(any("B01 must depend on ENT-00" in e for e in errors), errors)

    # ---------- scope ----------

    def test_f03_scope_amendment_must_be_approved_and_point_to_f04_t04(self):
        without = [a for a in self.amendments if not (a["kind"] == "scope_amendment" and a["target"] == "F03")]
        unapproved = [dict(a, status="Proposed") if a["kind"] == "scope_amendment" and a["target"] == "F03" else a
                      for a in self.amendments]
        for amendments in (without, unapproved):
            self.assertTrue(any("F03 scope amendment" in e for e in self.run_check(amendments=amendments)))


if __name__ == "__main__":
    unittest.main()
