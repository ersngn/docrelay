import copy
import importlib.util
import math
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def load(name):
    spec = importlib.util.spec_from_file_location(name, ROOT / "scripts" / f"{name}.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


m = load("storage_cost_model")
bench = load("d01_scanner_benchmark")
BASE = m.PROFILES["base"]


class QuantityFormulaTests(unittest.TestCase):
    def test_base_1000_quantities_match_a_hand_calculation(self):
        q = m.derive(1_000, BASE)
        active = 1_000 * 0.6
        uploads = active * 10 * 6 * 1.1                      # 39,600
        staged = uploads * (1 + 0.05 + 0.02)                  # + failed + replayed versions
        quarantined = uploads * 0.002
        clean = uploads - quarantined
        self.assertAlmostEqual(q["uploads"], 39_600)
        self.assertAlmostEqual(q["staged_objects"], staged)
        self.assertAlmostEqual(q["clean_documents"], clean)
        size = 3_000_000
        expected_byte_months = (staged * size * 2 / 30 + clean * size * 90 / 30 + quarantined * size * 7 / 30
                                + active * 1 * 3 * 6 * size * 1 / 30 + clean * size * 90 / 30 * 1.0)
        self.assertAlmostEqual(sum(q["byte_months"].values()), expected_byte_months, delta=1)

    def test_aws_base_1000_storage_cost_uses_binary_gb(self):
        r = m.cost("aws_s3_frankfurt", 1_000, BASE)
        gib = sum(m.derive(1_000, BASE)["byte_months"].values()) / 2 ** 30
        self.assertAlmostEqual(r["stored_gb_billable"], gib)
        self.assertAlmostEqual(r["components"]["storage"], gib * 0.0245)
        self.assertAlmostEqual(round(gib, 1), 671.5)

    def test_decimal_and_binary_units_differ_by_the_exact_ratio(self):
        prices = copy.deepcopy(m.PRICES)
        prices["aws_s3_frankfurt"]["gb_bytes"] = m.GB
        binary = m.cost("aws_s3_frankfurt", 1_000, BASE)["stored_gb_billable"]
        decimal = m.cost("aws_s3_frankfurt", 1_000, BASE, prices=prices)["stored_gb_billable"]
        self.assertAlmostEqual(decimal / binary, 2 ** 30 / 10 ** 9)

    def test_annual_is_twelve_times_monthly_and_per_unit_values_divide_the_total(self):
        for r in m.scenarios():
            self.assertAlmostEqual(r["annual_total"], r["monthly_total"] * 12)
            self.assertAlmostEqual(r["per_workspace"] * r["workspaces"], r["monthly_total"])
            self.assertAlmostEqual(r["per_clean_document"] * r["quantities"]["clean_documents"], r["monthly_total"])

    def test_nine_scenarios_per_provider_and_deterministic(self):
        first, second = m.scenarios(), m.scenarios()
        self.assertEqual(len(first), 9 * len(m.PRICES))
        self.assertEqual([r["monthly_total"] for r in first], [r["monthly_total"] for r in second])

    def test_component_totals_add_up(self):
        for r in m.scenarios():
            self.assertAlmostEqual(sum(r["components"].values()), r["monthly_total"])
            self.assertTrue(all(v >= 0 for v in r["components"].values()))


class ProviderRuleTests(unittest.TestCase):
    def test_tiered_pricing(self):
        tiers = m.PRICES["aws_s3_frankfurt"]["egress_tiers"]
        self.assertAlmostEqual(m.tiered(20_000, tiers), 10_240 * 0.09 + 9_760 * 0.085)
        self.assertAlmostEqual(m.tiered(0, tiers), 0)

    def test_wasabi_bills_every_object_for_at_least_90_days_and_at_least_1_tb(self):
        w = copy.deepcopy(BASE)
        q = m.derive(10_000, w)
        expected_gb = sum(b * max(d, 90) / 30 for b, d in q["object_lifetimes"]) / m.GB
        r = m.cost("wasabi_payg", 10_000, w)
        self.assertAlmostEqual(r["stored_gb_billable"], max(expected_gb, 1000))
        self.assertGreater(r["stored_gb_billable"], sum(q["byte_months"].values()) / m.GB)  # minimum-duration effect
        small = m.cost("wasabi_payg", 100, m.PROFILES["low"])
        self.assertEqual(small["stored_gb_billable"], 1000.0)
        self.assertAlmostEqual(small["components"]["storage"], 7.99)

    def test_b2_egress_is_free_up_to_three_times_stored_data(self):
        r = m.cost("backblaze_b2", 1_000, BASE)
        q = r["quantities"]
        chargeable = (q["bytes_egress_internet"] + q["bytes_internal_read"]) / m.GB
        free = 3 * r["stored_gb_billable"]
        self.assertAlmostEqual(r["components"]["egress_internet"], max(0, chargeable - free) * 0.01)

    def test_non_colocated_storage_pays_compute_egress_for_promotion_writes(self):
        r = m.cost("backblaze_b2", 1_000, BASE)
        q = r["quantities"]
        self.assertAlmostEqual(r["components"]["compute_host_egress"], q["bytes_internal_write"] / 2 ** 30 * 0.09)
        self.assertEqual(m.cost("aws_s3_frankfurt", 1_000, BASE)["components"]["compute_host_egress"], 0.0)

    def test_isolated_scanner_networking_is_charged_only_for_the_self_managed_scanner(self):
        expected = 3 * 2 * 730 * 0.012 + 5 * 0.01 + 730 * 0.005
        self.assertAlmostEqual(m.cost("aws_s3_frankfurt", 100, BASE)["components"]["scanner_networking"], expected)
        self.assertEqual(m.cost("aws_s3_frankfurt", 100, BASE, scanner="managed")["components"]["scanner_networking"], 0.0)

    def test_managed_scanner_costs(self):
        r = m.cost("aws_s3_frankfurt", 1_000, BASE, scanner="managed")
        q = r["quantities"]
        expected = q["bytes_ingested"] / 2 ** 30 * 0.129 + q["staged_objects"] * 0.000308
        self.assertAlmostEqual(r["components"]["managed_scanner"], expected)
        self.assertEqual(r["components"]["scanner_compute"], 0.0)
        with self.assertRaises(ValueError):
            m.cost("backblaze_b2", 1_000, BASE, scanner="managed")

    def test_scanner_is_never_scaled_to_zero_and_scales_with_work(self):
        low = m.cost("aws_s3_frankfurt", 100, m.PROFILES["low"])
        per_instance_month = m.HOURS_PER_MONTH * (1 * 0.04656 + 4 * 0.00511)
        self.assertAlmostEqual(low["components"]["scanner_compute"], per_instance_month)
        heavy = m.cost("aws_s3_frankfurt", 10_000, m.PROFILES["high"])
        self.assertGreater(heavy["components"]["scanner_compute"], 2 * per_instance_month)
        self.assertGreaterEqual(heavy["scanner_peak_instances"]["sad_burst"], heavy["scanner_peak_instances"]["business_peak"])


class ValidationTests(unittest.TestCase):
    def test_invalid_inputs_are_rejected(self):
        for key, value in (("active_ratio", 1.5), ("reupload_ratio", -0.1), ("avg_file_bytes", 25_000_001),
                           ("scanner_min_instances", 0), ("downloads_per_document", -1)):
            with self.subTest(key=key):
                with self.assertRaises(ValueError):
                    m.derive(100, {**BASE, key: value})

    def test_growth_plateaus_at_the_retention_window_and_keeps_growing_without_it(self):
        fixed = m.growth("aws_s3_frankfurt", 1_000, BASE)
        self.assertEqual(len(fixed), 12)
        self.assertLess(fixed[0]["stored_gb"], fixed[2]["stored_gb"])
        self.assertAlmostEqual(fixed[2]["stored_gb"], fixed[11]["stored_gb"])  # 90 days = 3 months
        longer = m.growth("aws_s3_frankfurt", 1_000, {**BASE, "clean_retention_days": 365})
        self.assertGreater(longer[11]["stored_gb"], 3 * fixed[11]["stored_gb"])

    def test_price_sensitivity_scales_prices_not_the_source_table(self):
        before = copy.deepcopy(m.PRICES)
        raised = m.price_change(m.PRICES, 1.25)
        self.assertEqual(m.PRICES, before)
        self.assertAlmostEqual(raised["aws_s3_frankfurt"]["storage_tiers"][0][1], 0.0245 * 1.25)


class BenchmarkHelperTests(unittest.TestCase):
    def test_instream_framing(self):
        frames = list(bench.instream_frames(b"abcde", chunk=2))
        self.assertEqual(frames, [b"\x00\x00\x00\x02ab", b"\x00\x00\x00\x02cd", b"\x00\x00\x00\x01e", b"\x00\x00\x00\x00"])

    def test_payloads_have_exact_size_and_are_distinct_per_seed(self):
        for kind in ("random", "pdf", "ooxml"):
            for size in (100_000, 1_000_000):
                self.assertEqual(len(bench.synthetic_payload(kind, size, 1)), size)
            self.assertNotEqual(bench.synthetic_payload(kind, 100_000, 1), bench.synthetic_payload(kind, 100_000, 2))

    def test_nearest_rank_percentile(self):
        values = [float(v) for v in range(1, 21)]
        self.assertEqual(bench.percentile(values, 95), 19.0)
        self.assertEqual(bench.percentile(values, 50), 10.0)
        with self.assertRaises(ValueError):
            bench.percentile([], 50)

    def test_the_test_signature_is_not_stored_verbatim_in_the_source(self):
        source = (ROOT / "scripts" / "d01_scanner_benchmark.py").read_text(encoding="utf-8")
        self.assertNotIn(bench.eicar().decode(), source)


if __name__ == "__main__":
    unittest.main()
