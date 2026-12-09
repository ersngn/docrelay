"""Unit tests of scripts/timing/analyze_timing.py (I01-T03 timing analysis; I02 sign-in classes). Synthetic numbers only."""
import contextlib
import csv
import io
import os
import random
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "timing"))
import analyze_timing  # noqa: E402


class TimingAnalysisTests(unittest.TestCase):
    def test_quantile_interpolates_linearly(self):
        self.assertEqual(analyze_timing.quantile([1.0, 2.0, 3.0, 4.0], 0.5), 2.5)
        self.assertEqual(analyze_timing.quantile([5.0], 0.95), 5.0)

    def test_describe_reports_order_statistics(self):
        d = analyze_timing.describe([float(v) for v in range(1, 101)])
        self.assertEqual(d["n"], 100)
        self.assertEqual(d["median"], 50.5)
        self.assertEqual(d["min"], 1.0)
        self.assertAlmostEqual(d["p95"], 95.05)

    def test_well_separated_samples_are_distinguishable_and_identical_ones_are_not(self):
        rng = random.Random(1)
        fast = [rng.gauss(2.0, 0.1) for _ in range(400)]
        slow = [rng.gauss(4.0, 0.1) for _ in range(400)]
        same = [rng.gauss(2.0, 0.1) for _ in range(400)]
        self.assertGreater(analyze_timing.distinguishability(slow, fast, random.Random(2))[1], 0.99)
        self.assertLess(abs(analyze_timing.distinguishability(same, fast, random.Random(3))[1] - 0.5), 0.08)

    def test_bootstrap_interval_contains_the_true_difference(self):
        rng = random.Random(4)
        a = [rng.gauss(3.0, 0.2) for _ in range(500)]
        b = [rng.gauss(2.0, 0.2) for _ in range(500)]
        low, high = analyze_timing.bootstrap_median_difference(a, b, random.Random(5), 500)
        self.assertLess(low, 1.0)
        self.assertGreater(high, 1.0)

    def test_report_excludes_warm_up_rows_and_failed_requests(self):
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "run.csv")
            with open(path, "w", newline="") as handle:
                writer = csv.writer(handle)
                writer.writerow(["label", "block", "warmup", "class", "target", "status", "ms"])
                for i in range(30):
                    writer.writerow(["synthetic", i, 0, "register_new", "api1", 200, 3.0 + i / 100])
                    writer.writerow(["synthetic", i, 0, "register_confirmed", "api1", 200, 2.0 + i / 100])
                writer.writerow(["synthetic", 99, 1, "register_new", "api1", 200, 99.0])
                writer.writerow(["synthetic", 99, 0, "register_new", "api1", 429, 0.5])
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                analyze_timing.main([path, "--resamples", "200"])
            report = output.getvalue()
            self.assertIn("| register_new | 30 |", report)
            self.assertIn("synthetic warm-up: 1", report)
            self.assertIn("synthetic status 429: 1", report)

    def test_sign_in_refusals_count_with_their_expected_401_and_other_statuses_are_excluded(self):
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "run.csv")
            with open(path, "w", newline="") as handle:
                writer = csv.writer(handle)
                writer.writerow(["label", "block", "warmup", "class", "target", "status", "ms"])
                for i in range(30):
                    writer.writerow(["synthetic", i, 0, "signin_unknown", "api1", 401, 60.0 + i / 100])
                    writer.writerow(["synthetic", i, 0, "signin_wrong", "api1", 401, 60.5 + i / 100])
                    writer.writerow(["synthetic", i, 0, "signin_success", "api1", 200, 63.0 + i / 100])
                writer.writerow(["synthetic", 98, 0, "signin_wrong", "api1", 200, 1.0])  # mislabelled: excluded
                writer.writerow(["synthetic", 99, 0, "signin_unknown", "api1", 429, 0.5])
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                analyze_timing.main([path, "--resamples", "200"])
            report = output.getvalue()
            self.assertIn("| signin_unknown | 30 |", report)
            self.assertIn("| signin_wrong | 30 |", report)
            self.assertIn("| signin_success | 30 |", report)
            self.assertIn("| signin_unknown − signin_wrong |", report)
            self.assertIn("synthetic status 200: 1", report)
            self.assertIn("synthetic status 429: 1", report)


if __name__ == "__main__":
    unittest.main()
