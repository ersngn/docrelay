import copy
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import check_dependency_plan as plan  # noqa: E402


class DependencyPlanTests(unittest.TestCase):
    def setUp(self):
        self.baseline = plan.baseline_graph()
        self.amendments = plan.read_csv("dependency_amendments.csv")
        self.progress = {"completed": {"F01": {}, "F02": {}}, "blocked": {"F04": "waits for W00"}}

    def amend(self, item_id, **changes):
        amendments = copy.deepcopy(self.amendments)
        for a in amendments:
            if a["id"] == item_id:
                a.update(changes)
        return amendments

    def test_repository_plan_is_valid(self):
        self.assertEqual([], plan.check(self.baseline, self.amendments, self.progress))

    def test_baseline_with_implicit_registry_edge_is_cyclic(self):
        implied = {k: set(v) for k, v in self.baseline.items()}
        implied["F04"].add("W01")
        cycle = plan.find_cycle(implied)
        self.assertIsNotNone(cycle)
        self.assertTrue({"F04", "I01", "I02", "W01"} <= set(cycle))

    def test_amended_order_puts_w00_before_f04_and_w01(self):
        order = plan.topological(plan.amended_graph(self.baseline, self.amendments), ["N01"])
        self.assertLess(order.index("GATE-ADR015"), order.index("W00"))
        self.assertLess(order.index("W00"), order.index("F04"))
        self.assertLess(order.index("F04-T04"), order.index("F04"))
        self.assertLess(order.index("I01-T04"), order.index("I01"))
        self.assertLess(order.index("I02"), order.index("W01"))

    def test_f04_without_registry_dependency_is_rejected(self):
        amendments = [a for a in self.amendments if not (a["kind"] == "added_dependency" and a["target"] == "F04")]
        amendments = [dict(a, depends_on="F03") if a["id"] == "F04-T04" else a for a in amendments]
        errors = plan.check(self.baseline, amendments, self.progress)
        self.assertTrue(any("F04 must depend" in e for e in errors), errors)

    def test_w00_depending_on_identity_or_w01_reintroduces_a_cycle(self):
        errors = plan.check(self.baseline, self.amend("W00", depends_on="F02;GATE-ADR015;I02"), self.progress)
        self.assertTrue(any("cycle" in e for e in errors), errors)

    def test_bootstrap_items_require_the_owner_gate(self):
        errors = plan.check(self.baseline, self.amend("W00", depends_on="F02"), self.progress)
        self.assertTrue(any("W00 must depend (transitively) on GATE-ADR015" in e for e in errors), errors)

    def test_f04_must_stay_blocked_until_w00_is_completed(self):
        errors = plan.check(self.baseline, self.amendments, {"completed": {}, "blocked": {}})
        self.assertTrue(any("blocked" in e for e in errors), errors)
        self.assertEqual([], plan.check(self.baseline, self.amendments, {"completed": {"W00": {}}, "blocked": {}}))

    def test_f03_scope_amendment_is_required(self):
        amendments = [a for a in self.amendments if a["kind"] != "scope_amendment"]
        errors = plan.check(self.baseline, amendments, self.progress)
        self.assertTrue(any("F03 scope amendment" in e for e in errors), errors)

    def test_unknown_dependencies_are_rejected(self):
        with self.assertRaises(ValueError):
            plan.amended_graph(self.baseline, self.amend("W00", depends_on="F02;NOPE"))


if __name__ == "__main__":
    unittest.main()
