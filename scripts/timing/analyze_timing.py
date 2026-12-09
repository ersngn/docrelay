#!/usr/bin/env python3
"""I01-T03 timing analysis (ADR-015 A4.13). Standard library only.

Reads the CSV files written by tests/DocRelay.TimingCharacterization (warm-up rows and non-2xx answers are excluded
and counted) and prints a Markdown report:

* per class: n, median, mean, standard deviation, IQR, p95, p99, minimum;
* per comparison (an issuing class against a non-issuing class of the same operation, and non-issuing classes against
  each other as controls): the difference of medians with a percentile bootstrap 95 % confidence interval;
* the practical distinguishability of ONE request: a threshold is fitted on a random half of both samples and the
  balanced accuracy is measured on the other half (0.5 = chance). The same with the median of k requests (k = 3, 5),
  for an attacker who can repeat a probe.

Assumptions: requests are independent draws (the client interleaves the classes in shuffled blocks, so drift affects
every class alike); the bootstrap needs no distributional assumption. A confidence interval that contains 0 does not
prove equality.

I02 (ADR-015 A8.4) adds the sign-in classes. Their refusals are answered 401 by design, so a row counts when its status
is the one its class expects (EXPECTED_STATUS; every other class: any 2xx).

Usage: analyze_timing.py file.csv [file.csv ...] [--seed n] [--resamples n]
"""
import csv
import os
import random
import statistics
import sys
from collections import defaultdict

COMPARISONS = [
    ("register_new", "register_pending_valid"),
    ("register_new", "register_confirmed"),
    ("register_pending_expired", "register_confirmed"),
    ("register_new", "register_pending_expired"),  # both issuing
    ("register_pending_valid", "register_confirmed"),  # both non-issuing
    ("resend_pending_eligible", "resend_unknown"),
    ("resend_pending_eligible", "resend_confirmed"),
    ("resend_pending_eligible", "resend_pending_capped"),
    ("resend_pending_eligible", "resend_pending_cooldown"),
    ("resend_unknown", "resend_confirmed"),  # both non-issuing
    ("resend_unknown", "resend_pending_capped"),  # both non-issuing
    ("resend_pending_cooldown", "resend_pending_capped"),  # both non-issuing
    # I02 sign-in: does the answer time reveal whether an address has an active account? The unknown and pending paths
    # verify against the synthetic hash; wrong-password and success verify the account's own hash.
    ("signin_unknown", "signin_wrong"),
    ("signin_pending", "signin_wrong"),
    ("signin_unknown", "signin_pending"),  # both synthetic verification
    ("signin_success", "signin_wrong"),  # the 200 already says it; shown for the cost of a session
]

# The status a sample of a class must have to count (sign-in refusals are 401 by design); others: any 2xx.
EXPECTED_STATUS = {"signin_unknown": "401", "signin_pending": "401", "signin_wrong": "401", "signin_success": "200"}

# Jitter sensitivity: the issuing-versus-non-issuing pairs, with Gaussian network jitter of these standard deviations
# (ms) added to every sample. Loopback figures are the attacker's best case; this shows how fast the advantage decays.
JITTER_PAIRS = [
    ("register_new", "register_confirmed"),
    ("resend_pending_eligible", "resend_confirmed"),
    ("signin_unknown", "signin_wrong"),
]
JITTER_SIGMAS = [0.0, 0.1, 0.5, 1.0, 2.0, 5.0]


def quantile(sorted_values, q):
    if not sorted_values:
        return float("nan")
    position = (len(sorted_values) - 1) * q
    low = int(position)
    high = min(low + 1, len(sorted_values) - 1)
    return sorted_values[low] + (sorted_values[high] - sorted_values[low]) * (position - low)


def describe(values):
    s = sorted(values)
    return {
        "n": len(s),
        "median": statistics.median(s),
        "mean": statistics.fmean(s),
        "sd": statistics.stdev(s) if len(s) > 1 else 0.0,
        "iqr": quantile(s, 0.75) - quantile(s, 0.25),
        "p95": quantile(s, 0.95),
        "p99": quantile(s, 0.99) if len(s) >= 100 else float("nan"),
        "min": s[0],
    }


def bootstrap_median_difference(a, b, rng, resamples):
    differences = []
    for _ in range(resamples):
        differences.append(statistics.median(rng.choices(a, k=len(a))) - statistics.median(rng.choices(b, k=len(b))))
    differences.sort()
    return quantile(differences, 0.025), quantile(differences, 0.975)


def balanced_accuracy(slow_train, fast_train, slow_test, fast_test):
    """Fit the threshold that best separates the training halves, then score the test halves."""
    candidates = sorted(set(slow_train + fast_train))
    best_threshold, best_score, slow_is_greater = candidates[0], -1.0, True
    for threshold in candidates[:: max(1, len(candidates) // 2000)]:
        above = sum(v > threshold for v in slow_train) / len(slow_train)
        below = sum(v <= threshold for v in fast_train) / len(fast_train)
        for greater, score in ((True, (above + below) / 2), (False, (2 - above - below) / 2)):
            if score > best_score:
                best_threshold, best_score, slow_is_greater = threshold, score, greater
    if slow_is_greater:
        hits = sum(v > best_threshold for v in slow_test) / len(slow_test) + sum(v <= best_threshold for v in fast_test) / len(fast_test)
    else:
        hits = sum(v <= best_threshold for v in slow_test) / len(slow_test) + sum(v > best_threshold for v in fast_test) / len(fast_test)
    return hits / 2


def medians_of(values, k, rng, count):
    return [statistics.median(rng.sample(values, k)) for _ in range(count)]


def repeatable(a, b):
    """A register probe of a new address is single-shot (it creates the account), and an eligible resend issues a real
    email at most 3 times per 15 minutes; only silent resend probes (cooldown, capped, unknown, confirmed) repeat freely."""
    if a.startswith("signin_") and b.startswith("signin_"):
        return True  # a refused sign-in can be repeated (up to the per-account-and-client limit, 10 per 15 min)
    return a.startswith("resend_") and b.startswith("resend_") and "resend_pending_eligible" not in (a, b)


def distinguishability(a, b, rng, repeatable_pair=True):
    rng_a, rng_b = a[:], b[:]
    rng.shuffle(rng_a)
    rng.shuffle(rng_b)
    ha, hb = len(rng_a) // 2, len(rng_b) // 2
    train_a, test_a, train_b, test_b = rng_a[:ha], rng_a[ha:], rng_b[:hb], rng_b[hb:]
    result = {1: balanced_accuracy(train_a, train_b, test_a, test_b)}
    if not repeatable_pair:
        return result
    for k in (3, 5):
        if min(len(test_a), len(test_b), len(train_a), len(train_b)) >= k:
            result[k] = balanced_accuracy(
                medians_of(train_a, k, rng, 500), medians_of(train_b, k, rng, 500),
                medians_of(test_a, k, rng, 500), medians_of(test_b, k, rng, 500))
    return result


def main(argv):
    files = [a for a in argv if not a.startswith("--")]
    seed = int(argv[argv.index("--seed") + 1]) if "--seed" in argv else 20261208
    resamples = int(argv[argv.index("--resamples") + 1]) if "--resamples" in argv else 10000
    files = [f for f in files if not f.isdigit()]
    data = defaultdict(lambda: defaultdict(list))
    targets = defaultdict(lambda: defaultdict(list))
    excluded = defaultdict(int)
    for path in files:
        with open(path, newline="") as handle:
            for row in csv.DictReader(handle):
                if row["warmup"] == "1":
                    excluded[(row["label"], "warm-up")] += 1
                    continue
                expected = EXPECTED_STATUS.get(row["class"])
                if (row["status"] != expected) if expected else not row["status"].startswith("2"):
                    excluded[(row["label"], f"status {row['status']}")] += 1
                    continue
                value = float(row["ms"])
                data[row["label"]][row["class"]].append(value)
                targets[row["label"]][(row["class"], row["target"])].append(value)

    rng = random.Random(seed)
    sidecars = {}
    for path in files:
        for suffix in (".settings", ".truth"):
            for candidate in (path + suffix, path[: -len(".csv")] + suffix if path.endswith(".csv") else None):
                if candidate and os.path.exists(candidate):
                    with open(candidate) as handle:
                        sidecars.setdefault(path, []).append(handle.read().strip())
    for path, texts in sidecars.items():
        print(f"<!-- {os.path.basename(path)} -->")
        for text in texts:
            print("```\n" + text + "\n```")
        print()
    for label, classes in data.items():
        print(f"## {label}\n")
        print("| Class | n | median ms | mean | sd | IQR | p95 | p99 | min |")
        print("|---|---|---|---|---|---|---|---|---|")
        for name in sorted(classes):
            d = describe(classes[name])
            print(f"| {name} | {d['n']} | {d['median']:.3f} | {d['mean']:.3f} | {d['sd']:.3f} | {d['iqr']:.3f} | {d['p95']:.3f} | {d['p99']:.3f} | {d['min']:.3f} |")
        print()
        print("| Comparison (A − B) | median diff ms | bootstrap 95 % CI | accuracy k=1 | k=3 | k=5 |")
        print("|---|---|---|---|---|---|")
        for a, b in COMPARISONS:
            if a in classes and b in classes:
                diff = statistics.median(classes[a]) - statistics.median(classes[b])
                low, high = bootstrap_median_difference(classes[a], classes[b], rng, resamples)
                acc = distinguishability(classes[a], classes[b], rng, repeatable(a, b))
                why = "n/a (single-shot)" if a.startswith("register_") else "n/a (cap 3 / 15 min)"
                k3 = f"{acc[3]:.3f}" if 3 in acc else why
                k5 = f"{acc[5]:.3f}" if 5 in acc else "n/a"
                print(f"| {a} − {b} | {diff:+.3f} | [{low:+.3f}, {high:+.3f}] | {acc[1]:.3f} | {k3} | {k5} |")
        for control in ("register_confirmed", "resend_confirmed", "signin_wrong"):
            if control in classes and len(classes[control]) >= 20:
                shuffled = classes[control][:]
                rng.shuffle(shuffled)
                half = len(shuffled) // 2
                first, second = shuffled[:half], shuffled[half:]
                diff = statistics.median(first) - statistics.median(second)
                low, high = bootstrap_median_difference(first, second, rng, resamples)
                acc = distinguishability(first, second, rng, False)
                print(f"| A/A control: {control} (random halves) | {diff:+.3f} | [{low:+.3f}, {high:+.3f}] | {acc[1]:.3f} | – | – |")
        print()
        print("Jitter model: independent Gaussian noise added to every sample (stylized; real network jitter is right-skewed).")
        print()
        print("| Jitter σ ms (added) | " + " | ".join(f"{a} − {b}, k=1" for a, b in JITTER_PAIRS) + " |")
        print("|---|" + "---|" * len(JITTER_PAIRS))
        for sigma in JITTER_SIGMAS:
            cells = []
            for a, b in JITTER_PAIRS:
                if a in classes and b in classes:
                    noisy_a = [v + rng.gauss(0, sigma) for v in classes[a]]
                    noisy_b = [v + rng.gauss(0, sigma) for v in classes[b]]
                    cells.append(f"{distinguishability(noisy_a, noisy_b, rng, False)[1]:.3f}")
                else:
                    cells.append("–")
            print(f"| {sigma:g} | " + " | ".join(cells) + " |")
        names = sorted({t for (_, t) in targets[label]})
        if len(names) > 1:
            print()
            print("| Class | " + " | ".join(f"median {t}" for t in names) + " |")
            print("|---|" + "---|" * len(names))
            for name in sorted(classes):
                cells = [f"{statistics.median(targets[label][(name, t)]):.3f}" if targets[label][(name, t)] else "–" for t in names]
                print(f"| {name} | " + " | ".join(cells) + " |")
        print()
    if excluded:
        print("Excluded rows: " + ", ".join(f"{label} {why}: {count}" for (label, why), count in sorted(excluded.items())))


if __name__ == "__main__":
    main(sys.argv[1:])
