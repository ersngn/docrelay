#!/usr/bin/env python3
"""D01-T03 storage and scanning cost model (standard library only, deterministic).

Planning hypotheses only. Workload inputs are NOT approved plan limits or measured customer behaviour, and
provider prices are list prices on the stated date (USD, taxes excluded, no discounts, no promotional credits,
no free tiers). Nothing here changes DocRelay pricing, quotas, trials or entitlements.

Usage:
  python3 scripts/storage_cost_model.py                 # markdown summary of the 9 scenarios
  python3 scripts/storage_cost_model.py --json out.json # full component breakdown as JSON
Tests: python3 -m unittest scripts/tests/test_storage_cost_model.py
"""
from __future__ import annotations

import argparse
import copy
import json
import math
import sys

PRICING_DATE = "2026-12-01"
HOURS_PER_MONTH = 730.0
DAYS_PER_MONTH = 30.0
GIB = 2 ** 30
GB = 10 ** 9

# --------------------------------------------------------------------------------------------- prices
# Every value is copied from the source named in `source`. `gb_bytes` is the provider's billing GB:
# AWS documents binary GB (2^30). Where the unit is not documented, decimal 10^9 is used because it yields
# MORE billable GB, i.e. the conservative (higher) cost; this is marked as an assumption.
PRICES: dict[str, dict] = {
    "aws_s3_frankfurt": {
        "label": "Amazon S3 Standard, eu-central-1 (Frankfurt)",
        "source": "AWS Price List API AmazonS3 eu-central-1 (published 2026-11-29); AWSDataTransfer (2026-11-19)",
        "gb_bytes": GIB, "gb_bytes_evidence": "DOCUMENTED (S3 pricing: binary GB)",
        "storage_tiers": [(51_200, 0.0245), (460_800, 0.0235), (math.inf, 0.0225)],
        "write_per_op": 0.0054 / 1000, "read_per_op": 0.00043 / 1000, "list_per_op": 0.0054 / 1000,
        "delete_per_op": 0.0,
        "egress_tiers": [(10_240, 0.09), (40_960, 0.085), (102_400, 0.07), (math.inf, 0.05)],
        "egress_free_allowance_factor": 0.0,
        "min_duration_days": 0, "min_billable_gb": 0.0,
        "colocated_compute": True,
        "audit_log_per_event": 0.10 / 100_000,  # CloudTrail data events (aws.amazon.com/cloudtrail/pricing)
        "managed_scanner": {"name": "GuardDuty Malware Protection for S3", "per_gb": 0.129, "per_object": 0.000308,
                            "fixed_monthly": 0.0, "source": "AWS Price List API AmazonGuardDuty eu-central-1 (2026-10-30)"},
    },
    "azure_blob_hot_gwc": {
        "label": "Azure Blob Storage Hot LRS, Germany West Central",
        "source": "Azure Retail Prices API (prices.azure.com), retrieved 2026-12-01; calculator verification pending",
        "gb_bytes": GB, "gb_bytes_evidence": "ASSUMPTION (unit not confirmed; decimal is the conservative choice)",
        "storage_tiers": [(51_200, 0.0196), (460_800, 0.0188), (math.inf, 0.018)],
        "write_per_op": 0.054 / 10_000, "read_per_op": 0.0043 / 10_000, "list_per_op": 0.054 / 10_000,
        "delete_per_op": 0.0,
        "egress_tiers": [(10_240, 0.087), (40_960, 0.083), (102_400, 0.07), (math.inf, 0.05)],
        "egress_free_allowance_factor": 0.0,
        "min_duration_days": 0, "min_billable_gb": 0.0,
        "colocated_compute": True,
        "audit_log_per_event": None,  # Azure diagnostic logging cost not researched: UNKNOWN, excluded and listed
        "managed_scanner": {"name": "Defender for Storage malware scanning", "per_gb": 0.15, "per_object": 0.0,
                            "fixed_monthly": 9.78, "source": "Azure Retail Prices API, Germany West Central (2026-12-01)"},
    },
    "cloudflare_r2_standard": {
        "label": "Cloudflare R2 Standard (EU jurisdiction)",
        "source": "developers.cloudflare.com/r2/pricing (retrieved 2026-12-01)",
        "gb_bytes": GB, "gb_bytes_evidence": "ASSUMPTION (unit not documented; decimal is the conservative choice)",
        "storage_tiers": [(math.inf, 0.015)],
        "write_per_op": 4.50 / 1_000_000, "read_per_op": 0.36 / 1_000_000, "list_per_op": 4.50 / 1_000_000,
        "delete_per_op": 0.0,
        "egress_tiers": [(math.inf, 0.0)],
        "egress_free_allowance_factor": 0.0,
        "min_duration_days": 0, "min_billable_gb": 0.0,
        "colocated_compute": False,
        "audit_log_per_event": None,
        "managed_scanner": None,
    },
    "backblaze_b2": {
        "label": "Backblaze B2 pay-as-you-go (EU Central)",
        "source": "backblaze.com/cloud-storage/pricing (retrieved 2026-12-01)",
        "gb_bytes": GB, "gb_bytes_evidence": "ASSUMPTION (TB price read as decimal; conservative)",
        "storage_tiers": [(math.inf, 6.95 / 1000)],
        "write_per_op": 0.0, "read_per_op": 0.0, "list_per_op": 0.0, "delete_per_op": 0.0,
        # Class D calls ($0.004 per 10k beyond 2,500/day) are not mapped to operations: UNKNOWN, listed.
        "egress_tiers": [(math.inf, 0.01)],
        "egress_free_allowance_factor": 3.0,  # free egress up to 3x average stored data
        "min_duration_days": 0, "min_billable_gb": 0.0,
        "colocated_compute": False,
        "audit_log_per_event": None,
        "managed_scanner": None,
    },
    "wasabi_payg": {
        "label": "Wasabi Hot Cloud Storage pay-as-you-go (EU)",
        "source": "wasabi.com/pricing and /pricing/faq (retrieved 2026-12-01)",
        "gb_bytes": GB, "gb_bytes_evidence": "ASSUMPTION (TB price read as decimal; conservative)",
        "storage_tiers": [(math.inf, 7.99 / 1000)],
        "write_per_op": 0.0, "read_per_op": 0.0, "list_per_op": 0.0, "delete_per_op": 0.0,
        "egress_tiers": [(math.inf, 0.0)],  # free only while monthly egress <= active storage (policy, not price)
        "egress_free_allowance_factor": 0.0,
        "egress_policy_ratio": 1.0,
        "min_duration_days": 90, "min_billable_gb": 1000.0,
        "colocated_compute": False,
        "audit_log_per_event": None,
        "managed_scanner": None,
    },
}

# Self-managed scanner compute. AWS Fargate Linux/x86 eu-central-1, AWS Price List API AmazonECS (2026-11-25).
COMPUTE = {
    "label": "AWS Fargate Linux/x86, eu-central-1 (reference container price for the scanner)",
    "vcpu_hour": 0.04656, "gb_hour": 0.00511,
    "egress_per_gb_to_other_provider": 0.09,  # AWS internet egress first tier: promotion writes to a non-AWS store
    "source": "AWS Price List API AmazonECS eu-central-1 (published 2026-11-25)",
}
# Networking attributable to the isolated self-managed scanner (evaluation §10): the scanner subnet has no
# internet route, so its tasks reach ECR and CloudWatch Logs through interface endpoints (ECR api, ECR dkr,
# Logs) in 2 AZs; the signature updater needs one public IPv4 (or a NAT, which the design avoids). The S3
# gateway endpoint is free. AWS Price List API AmazonVPC eu-central-1 (published 2026-11-30).
SCANNER_NETWORK = {"interface_endpoints": 3, "availability_zones": 2, "endpoint_hour": 0.012,
                   "endpoint_per_gb": 0.01, "image_and_log_gb": 5.0, "public_ipv4_hour": 0.005}

# --------------------------------------------------------------------------------------------- workloads
WORKSPACE_COUNTS = (100, 1_000, 10_000)
PROFILES: dict[str, dict] = {
    # All are planning hypotheses (see docs/architecture/storage-cost-model.md for the reasoning).
    "low": {
        "active_ratio": 0.4, "collections_per_active": 4, "files_per_collection": 4, "avg_file_bytes": 1_500_000,
        "reupload_ratio": 0.05, "failed_upload_ratio": 0.03, "replay_ratio": 0.01, "quarantine_ratio": 0.001,
        "clean_retention_days": 90, "staging_retention_days": 2, "quarantine_retention_days": 7,
        "exports_per_active": 0.5, "collections_per_export": 2, "export_ttl_days": 1,
        # downloads_per_document: reviewer downloads per NEW clean document over its life (exports are separate)
        "downloads_per_document": 1.0, "reconcile_lists_per_active_per_day": 1,
        "scan_seconds_per_mb": None, "scan_overhead_seconds": None,  # filled from the benchmark constants below
        # A separate backup copy is required in production (SAD §13); 0.0 survives only as a sensitivity.
        "backup_copy_factor": 1.0, "scanner_min_instances": 1, "audit_logging": False,
    },
    "base": {
        "active_ratio": 0.6, "collections_per_active": 10, "files_per_collection": 6, "avg_file_bytes": 3_000_000,
        "reupload_ratio": 0.10, "failed_upload_ratio": 0.05, "replay_ratio": 0.02, "quarantine_ratio": 0.002,
        "clean_retention_days": 90, "staging_retention_days": 2, "quarantine_retention_days": 7,
        "exports_per_active": 1.0, "collections_per_export": 3, "export_ttl_days": 1,
        "downloads_per_document": 2.0, "reconcile_lists_per_active_per_day": 1,
        "scan_seconds_per_mb": None, "scan_overhead_seconds": None,
        "backup_copy_factor": 1.0, "scanner_min_instances": 1, "audit_logging": True,
    },
    "high": {
        "active_ratio": 0.8, "collections_per_active": 30, "files_per_collection": 10, "avg_file_bytes": 6_000_000,
        "reupload_ratio": 0.20, "failed_upload_ratio": 0.10, "replay_ratio": 0.05, "quarantine_ratio": 0.01,
        "clean_retention_days": 180, "staging_retention_days": 2, "quarantine_retention_days": 7,
        "exports_per_active": 4.0, "collections_per_export": 5, "export_ttl_days": 1,
        "downloads_per_document": 4.0, "reconcile_lists_per_active_per_day": 2,
        "scan_seconds_per_mb": None, "scan_overhead_seconds": None,
        "backup_copy_factor": 1.0, "scanner_min_instances": 2, "audit_logging": True,
    },
}
# Measured on ONE developer machine (Apple M2, container limited to 1 vCPU / 2 GiB, ClamAV 1.5.5; D01-T03
# benchmark, 20 distinct samples per cell): synthetic OOXML/ZIP was the slowest type at ~0.53 s per MB
# (random 0.03-0.05, PDF-like ~0.075). The worst type is used for every file as a planning assumption;
# production x86 performance is NOT measured.
SCAN_SECONDS_PER_MB = 0.55
SCAN_OVERHEAD_SECONDS = 0.05
for _profile in PROFILES.values():
    _profile["scan_seconds_per_mb"] = SCAN_SECONDS_PER_MB
    _profile["scan_overhead_seconds"] = SCAN_OVERHEAD_SECONDS

SCANNER_INSTANCE = {"vcpu": 1.0, "memory_gib": 4.0}       # ClamAV guidance: 3 GiB minimum, 4 GiB preferred
SIGNATURE_UPDATER = {"vcpu": 0.25, "memory_gib": 0.5}     # separate freshclam updater / private mirror
TARGET_UTILISATION = 0.7
# Peak sizing (reported, not billed as always-on: the SAD sizes workers "by backlog", i.e. autoscaled).
# Business peak: uploads spread over 22 business days x 10 hours, with a 3x peak-hour factor (assumption).
BUSINESS_DAYS, BUSINESS_HOURS, PEAK_HOUR_FACTOR = 22, 10, 3.0
# SAD §15 stress burst: 20% of a month's files within 2 hours (stated for the 100-workspace scenario).
SAD_BURST_SHARE, SAD_BURST_WINDOW_S = 0.2, 7_200

RATIO_KEYS = ("active_ratio", "reupload_ratio", "failed_upload_ratio", "replay_ratio", "quarantine_ratio")


def validate(workload: dict) -> None:
    for key in RATIO_KEYS:
        if not 0 <= workload[key] <= 1:
            raise ValueError(f"{key} must be within 0..1")
    for key, value in workload.items():
        if isinstance(value, (int, float)) and not isinstance(value, bool) and value < 0:
            raise ValueError(f"{key} must not be negative")
    if workload["avg_file_bytes"] > 25_000_000:
        raise ValueError("avg_file_bytes exceeds the canonical 25,000,000-byte file limit")
    if workload["scanner_min_instances"] < 1:
        raise ValueError("scanner_min_instances must be >= 1 (no scanner means no release)")


def tiered(quantity: float, tiers: list[tuple[float, float]]) -> float:
    """Cost of `quantity` units over cumulative tiers [(tier_size, unit_price), ...]."""
    remaining, cost = quantity, 0.0
    for size, price in tiers:
        used = min(remaining, size)
        cost += used * price
        remaining -= used
        if remaining <= 0:
            break
    return cost


def derive(workspaces: int, w: dict) -> dict:
    """Provider-independent monthly quantities (bytes and operation counts), steady state."""
    validate(w)
    active = workspaces * w["active_ratio"]
    uploads = active * w["collections_per_active"] * w["files_per_collection"] * (1 + w["reupload_ratio"])
    failed = uploads * w["failed_upload_ratio"]
    replays = uploads * w["replay_ratio"]
    staged = uploads + failed + replays
    quarantined = uploads * w["quarantine_ratio"]
    clean = uploads - quarantined
    size = w["avg_file_bytes"]
    exports = active * w["exports_per_active"]
    export_files = exports * w["collections_per_export"] * w["files_per_collection"]
    export_bytes = export_files * size
    downloads = clean * w["downloads_per_document"]
    lists = active * w["reconcile_lists_per_active_per_day"] * DAYS_PER_MONTH
    export_parts = exports * max(1, math.ceil(w["collections_per_export"] * w["files_per_collection"] * size / 16_000_000))
    backup_writes = clean * w["backup_copy_factor"]
    return {
        "workspaces": workspaces, "active_workspaces": active,
        "uploads": uploads, "failed_uploads": failed, "replayed_versions": replays, "staged_objects": staged,
        "quarantined": quarantined, "clean_documents": clean, "exports": exports, "downloads": downloads,
        "bytes_ingested": staged * size, "bytes_clean_new": clean * size, "bytes_exported": export_bytes,
        # byte-months (steady state): objects * size * days retained / 30
        "byte_months": {
            "staging": staged * size * w["staging_retention_days"] / DAYS_PER_MONTH,
            "clean": clean * size * w["clean_retention_days"] / DAYS_PER_MONTH,
            "quarantine": quarantined * size * w["quarantine_retention_days"] / DAYS_PER_MONTH,
            "exports": export_bytes * w["export_ttl_days"] / DAYS_PER_MONTH,
            "backup": clean * size * w["clean_retention_days"] / DAYS_PER_MONTH * w["backup_copy_factor"],
        },
        # objects written per month by storage class, with how long each lives (for minimum-duration billing)
        "object_lifetimes": [
            (staged * size, w["staging_retention_days"]),
            (clean * size, w["clean_retention_days"]),
            (quarantined * size, w["quarantine_retention_days"]),
            (export_bytes, w["export_ttl_days"]),
            (clean * size * w["backup_copy_factor"], w["clean_retention_days"]),
        ],
        "ops": {
            "write": staged + clean + quarantined + export_parts + backup_writes,
            # finalize HEAD + scanner GET + promotion read-back GET per upload; downloads; export source reads
            "read": uploads * 3 + downloads + export_files,
            "list": lists,
            "delete": staged + clean + quarantined + exports + backup_writes,
        },
        # bytes leaving the storage provider to the scanner/worker (scan read + clean read-back)
        "bytes_internal_read": uploads * size + clean * size + export_bytes,  # + export source reads
        # bytes the worker writes into storage (promotion + quarantine + export artifact). The backup copy is made
        # by provider-side replication (its storage and write operations are counted above), not by the worker.
        "bytes_internal_write": clean * size + quarantined * size + export_bytes,
        "bytes_egress_internet": downloads * size + export_bytes,
        "scan_cpu_seconds": uploads * (size / 1e6 * w["scan_seconds_per_mb"] + w["scan_overhead_seconds"]),
    }


def scanner_peaks(q: dict, w: dict) -> dict:
    """Instances needed at peak (capacity planning, not cost)."""
    per_instance = SCANNER_INSTANCE["vcpu"] * TARGET_UTILISATION
    business = q["scan_cpu_seconds"] / (BUSINESS_DAYS * BUSINESS_HOURS * 3600) * PEAK_HOUR_FACTOR / per_instance
    sad = q["scan_cpu_seconds"] * SAD_BURST_SHARE / SAD_BURST_WINDOW_S / per_instance
    floor = w["scanner_min_instances"]
    return {"business_peak": max(floor, math.ceil(business)), "sad_burst": max(floor, math.ceil(sad))}


def scanner_instance_hours(q: dict, w: dict) -> float:
    """Autoscaled: the always-on minimum, or the scan work at target utilisation, whichever is larger."""
    work_hours = q["scan_cpu_seconds"] / 3600 / (SCANNER_INSTANCE["vcpu"] * TARGET_UTILISATION)
    return max(w["scanner_min_instances"] * HOURS_PER_MONTH, work_hours)


def scanner_network_month() -> float:
    n = SCANNER_NETWORK
    return (n["interface_endpoints"] * n["availability_zones"] * HOURS_PER_MONTH * n["endpoint_hour"]
            + n["image_and_log_gb"] * n["endpoint_per_gb"] + HOURS_PER_MONTH * n["public_ipv4_hour"])


def container_hours(spec: dict, hours: float) -> float:
    return hours * (spec["vcpu"] * COMPUTE["vcpu_hour"] + spec["memory_gib"] * COMPUTE["gb_hour"])


def cost(provider_key: str, workspaces: int, w: dict, scanner: str = "self_managed", prices: dict | None = None) -> dict:
    """Monthly USD cost components for one provider and workload (steady state)."""
    p = (prices or PRICES)[provider_key]
    q = derive(workspaces, w)
    unit = p["gb_bytes"]
    stored_gb = sum(q["byte_months"].values()) / unit
    if p["min_duration_days"]:
        # every object is billed for at least the minimum duration (Wasabi "timed deleted storage")
        stored_gb = sum(b * max(d, p["min_duration_days"]) / DAYS_PER_MONTH for b, d in q["object_lifetimes"]) / unit
    billable_gb = max(stored_gb, p["min_billable_gb"])
    c: dict[str, float] = {}
    c["storage"] = tiered(billable_gb, p["storage_tiers"])
    c["requests"] = (q["ops"]["write"] * p["write_per_op"] + q["ops"]["read"] * p["read_per_op"]
                     + q["ops"]["list"] * p["list_per_op"] + q["ops"]["delete"] * p["delete_per_op"])
    egress_gb = q["bytes_egress_internet"] / unit
    internal_read_gb = q["bytes_internal_read"] / unit
    chargeable_egress = egress_gb + (0 if p["colocated_compute"] else internal_read_gb)
    free = stored_gb * p["egress_free_allowance_factor"]
    c["egress_internet"] = tiered(max(0.0, chargeable_egress - free), p["egress_tiers"])
    # promotion/export writes leave the compute host when storage is not co-located with it
    # (AWS bills binary GB with tiers: PRICES["aws_s3_frankfurt"]["egress_tiers"])
    c["compute_host_egress"] = 0.0 if p["colocated_compute"] else tiered(q["bytes_internal_write"] / GIB, PRICES["aws_s3_frankfurt"]["egress_tiers"])
    events = sum(q["ops"].values())
    c["audit_logging"] = events * p["audit_log_per_event"] if (w["audit_logging"] and p["audit_log_per_event"]) else 0.0
    if scanner == "self_managed":
        peaks = scanner_peaks(q, w)
        c["scanner_compute"] = container_hours(SCANNER_INSTANCE, scanner_instance_hours(q, w))
        c["signature_updater"] = container_hours(SIGNATURE_UPDATER, HOURS_PER_MONTH)
        c["scanner_networking"] = scanner_network_month()
        c["managed_scanner"] = 0.0
    else:
        m = p["managed_scanner"]
        if m is None:
            raise ValueError(f"{provider_key} has no managed scanner")
        peaks = {"business_peak": 0, "sad_burst": 0}
        c["scanner_compute"] = c["signature_updater"] = c["scanner_networking"] = 0.0
        c["managed_scanner"] = q["bytes_ingested"] / unit * m["per_gb"] + q["staged_objects"] * m["per_object"] + m["fixed_monthly"]
    total = sum(c.values())
    egress_policy = p.get("egress_policy_ratio")
    return {
        "provider": provider_key, "workspaces": workspaces, "scanner": scanner, "components": c,
        "monthly_total": total, "annual_total": total * 12, "stored_gb_billable": billable_gb,
        "scanner_peak_instances": peaks,
        "per_workspace": total / workspaces,
        "per_active_workspace": total / q["active_workspaces"] if q["active_workspaces"] else 0.0,
        "per_clean_document": total / q["clean_documents"] if q["clean_documents"] else 0.0,
        "egress_policy_exceeded": bool(egress_policy and egress_gb + internal_read_gb > stored_gb * egress_policy),
        "quantities": q,
    }


def scenarios(prices: dict | None = None) -> list[dict]:
    out = []
    for profile, w in PROFILES.items():
        for n in WORKSPACE_COUNTS:
            for provider in (prices or PRICES):
                r = cost(provider, n, w, prices=prices)
                r["profile"] = profile
                out.append(r)
    return out


def growth(provider: str, workspaces: int, w: dict, months: int = 12, ramp: bool = False) -> list[dict]:
    """Month-by-month cost while retained storage fills up (and, with ramp, while workspaces grow linearly)."""
    series = []
    retention_months = w["clean_retention_days"] / DAYS_PER_MONTH
    for m in range(1, months + 1):
        n = workspaces * m / months if ramp else workspaces
        cohort_w = copy.deepcopy(w)
        # retained clean data accumulates until the retention window is full. Conservative simplifications: a
        # filling month is billed at its end-of-month stock, and with `ramp` the current workspace count is used for
        # the whole retention window; both OVERSTATE storage (FinOps review).
        fill = min(m, retention_months) / retention_months if retention_months else 1.0
        cohort_w["clean_retention_days"] = w["clean_retention_days"] * fill
        r = cost(provider, max(1, round(n)), cohort_w)
        series.append({"month": m, "workspaces": round(n), "monthly_total": r["monthly_total"],
                       "stored_gb": r["stored_gb_billable"]})
    return series


# ------------------------------------------- expanded security architecture estimate (CR-T03-03, CR-T03-10)
# Adds the document-specific components required by ADR-017's PROPOSED architecture on top of the reference
# estimate above. "Expanded" means more components are priced; it does NOT mean security or cost verification
# is complete (remote verification is NOT_TESTED, unpriced items remain). AWS eu-central-1, official AWS Price List API, read 2026-12-01 (publication dates in comments).
# Components without an official price are listed in UNPRICED and are never added as zero.
SECURITY = {
    # AWS KMS (awskms, 2026-11-25): $1 per customer managed key-month; $0.03 per 10,000 symmetric requests.
    "kms_key_month": 1.0, "kms_per_request": 0.03 / 10_000,
    # staging, clean, export, backup account (one key per trust boundary; proposal). The self-managed scanner
    # path adds a dedicated signature-mirror key (CR-T03-09): the scanner task may decrypt only that key.
    "kms_keys": 4, "mirror_kms_keys": 1,
    # S3 Bucket Keys reduce KMS requests "by up to 99 percent" (AWS docs). The retained fraction depends on
    # object/key churn and is NOT measured: 10% is a conservative planning value (range 1-10%).
    "bucket_key_retained_fraction": 0.10,
    # D8 task identities (Fargate x86, AmazonECS 2026-11-25), always-on minimums:
    "scan_verify_task": {"vcpu": 0.25, "memory_gib": 0.5, "count": 1},
    "promote_export_task": {"vcpu": 0.5, "memory_gib": 1.0, "count": 1},
    "deletion_task_hours": 30 * 10 / 60, "deletion_task": {"vcpu": 0.25, "memory_gib": 0.5},  # daily 10 min
    # D4-c variant c1: a separate verifier host (2 tasks for availability). Variant c2 (job-mediated) adds none.
    "verifier_task": {"vcpu": 0.25, "memory_gib": 0.5, "count": 2},
    # Private signature mirror (S3 prefix): ~1 GiB of CVD files; requests negligible.
    "mirror_gib": 1.0,
    # Updater egress options. AmazonVPC (2026-11-30): public IPv4 $0.005/h. AWSNetworkFirewall (2026-11-23):
    # $0.395 per endpoint-hour + $0.065/GB. NAT gateway: see NAT_GATEWAY (vpc/pricing page).
    "fqdn_proxy_task": {"vcpu": 0.25, "memory_gib": 0.5, "count": 1},
    "network_firewall_endpoint_hour": 0.395, "network_firewall_per_gb": 0.065, "updater_gb_month": 5.0,
    # CloudWatch (2026-11-25): $0.10 per standard alarm-month; $0.63/GB log ingestion; $0.0324/GB-month storage.
    "alarms": 12, "alarm_month": 0.10, "log_gb_month": 2.0, "log_ingest_per_gb": 0.63, "log_storage_per_gb": 0.0324,
    # S3 Inventory (AmazonS3 2026-11-29): $0.0027 per million objects listed; daily for the reconciliation sweep.
    "inventory_per_object": 0.0027 / 1_000_000, "inventory_runs_per_month": 30,
    # Restore drill: quarterly, restore a 1% sample of retained clean objects (GET + PUT), compute excluded.
    "restore_sample_fraction": 0.01, "restore_drills_per_month": 1 / 3,
    # GuardDuty result consumer: EventBridge rule (AWS service events) -> SQS standard ($0.40 per million
    # requests, AWSQueueService 2026-11-25) -> worker. ~3 SQS requests per result + long-polling receives.
    "sqs_per_request": 0.40 / 1_000_000, "sqs_requests_per_result": 3, "sqs_poll_requests_month": 3 * 60 * 24 * 30,
    "guardduty_alarms": 3,
    # Interface endpoints serve every subnet of the VPC: on the GuardDuty path the D8 tasks still need the
    # ECR (api, dkr) and Logs endpoints, and the SQS consumer needs an SQS endpoint (AmazonVPC 2026-11-30).
    "sqs_endpoint_azs": 2, "log_retention_months": 12,
}
# NAT gateway, eu-central-1: $0.052/hour and $0.052/GB processed (AWS Price List API, EUC1-NatGateway-*,
# read 2026-12-01). Set to None to treat it as unpriced.
NAT_GATEWAY = {"hour": 0.052, "per_gb": 0.052}
# Fargate ephemeral storage (AmazonECS 2026-11-25): first 20 GiB per task included; $0.000132 per GB-hour above.
# The scanner spool needs well under 1 GiB (concurrency x StreamMaxLength x expansion), so 20 GiB is kept.
FARGATE_EPHEMERAL = {"included_gib": 20, "per_gb_hour": 0.000132, "scanner_gib": 20}
UNPRICED = [
    "EventBridge delivery of AWS service events to the default bus and same-account rule delivery to SQS "
    "(AWS states management events are ingested free; GuardDuty result events are not named explicitly)",
    "Optional KMS-signed scan proof (asymmetric key-month + Sign/Verify requests) if the owner chooses it (CR-T03-08)",
    "A squid-type FQDN proxy image for the updater would be a new dependency (approval required; compute is priced)",
    "Engineering, operations and on-call time; security review; IaC",
    "Remote verification spike (bounded by the sandbox plan, < $10)",
    "Customer-managed KMS key for Fargate ephemeral storage (optional; one more key-month if used)",
]


def kms_requests(q: dict, w: dict, bucket_keys: bool) -> float:
    """Symmetric KMS requests for SSE-KMS: one GenerateDataKey per encrypted write, one Decrypt per read of an
    encrypted object (GET, HEAD with checksum mode, copy/replication source)."""
    # + replication source reads (backup copy) + promotion CopyObject source reads (one per clean document).
    # Finalize HEAD uses checksum mode (needs kms:Decrypt) and is part of ops["read"].
    raw = q["ops"]["write"] + q["ops"]["read"] + q["clean_documents"] * (w["backup_copy_factor"] + 1)
    return raw * (SECURITY["bucket_key_retained_fraction"] if bucket_keys else 1.0)


def expanded_security_estimate(workspaces: int, w: dict, scanner: str = "self_managed", encryption: str = "sse_kms_bucket_keys",
                      d4: str = "c2", updater_egress: str = "fqdn_proxy") -> dict:
    """Reference estimate (S3 Frankfurt) + the components required by the proposed architecture (expanded
    security architecture estimate; not a statement that verification is complete)."""
    if encryption not in ("sse_kms_bucket_keys", "sse_kms", "sse_s3"):
        raise ValueError("encryption")
    if d4 not in ("c1", "c2"):
        raise ValueError("d4")
    if updater_egress not in ("public_ipv4", "fqdn_proxy", "network_firewall", "nat_gateway"):
        raise ValueError("updater_egress")
    ref = cost("aws_s3_frankfurt", workspaces, w, scanner=scanner)
    q = ref["quantities"]
    x: dict[str, float] = {}
    s = SECURITY
    if encryption != "sse_s3":
        keys = s["kms_keys"] + (s["mirror_kms_keys"] if scanner == "self_managed" else 0)
        x["kms_keys"] = keys * s["kms_key_month"]
        x["kms_requests"] = kms_requests(q, w, encryption == "sse_kms_bucket_keys") * s["kms_per_request"]
    x["d8_scan_verify_task"] = container_hours(s["scan_verify_task"], HOURS_PER_MONTH * s["scan_verify_task"]["count"])
    x["d8_promote_export_task"] = container_hours(s["promote_export_task"], HOURS_PER_MONTH * s["promote_export_task"]["count"])
    x["d8_deletion_task"] = container_hours(s["deletion_task"], s["deletion_task_hours"])
    x["d4c_verifier_host"] = container_hours(s["verifier_task"], HOURS_PER_MONTH * s["verifier_task"]["count"]) if d4 == "c1" else 0.0
    # logs: monthly ingestion + steady-state storage of `log_retention_months` months of logs
    x["monitoring"] = (s["alarms"] * s["alarm_month"] + s["log_gb_month"] * s["log_ingest_per_gb"]
                       + s["log_gb_month"] * s["log_retention_months"] * s["log_storage_per_gb"])
    stock = q["clean_documents"] * w["clean_retention_days"] / DAYS_PER_MONTH
    # Conservative: the reference already bills LIST-based reconciliation; Inventory would replace most of it.
    x["inventory_reconciliation"] = stock * (1 + w["backup_copy_factor"]) * s["inventory_per_object"] * s["inventory_runs_per_month"]
    sample = stock * s["restore_sample_fraction"] * s["restore_drills_per_month"]
    x["restore_drill_requests"] = sample * (PRICES["aws_s3_frankfurt"]["read_per_op"] + PRICES["aws_s3_frankfurt"]["write_per_op"])
    unpriced = list(UNPRICED)
    if scanner == "self_managed":
        extra_gib = max(0, FARGATE_EPHEMERAL["scanner_gib"] - FARGATE_EPHEMERAL["included_gib"])
        x["scanner_ephemeral_storage"] = extra_gib * FARGATE_EPHEMERAL["per_gb_hour"] * scanner_instance_hours(q, w)
        x["signature_mirror"] = s["mirror_gib"] * PRICES["aws_s3_frankfurt"]["storage_tiers"][0][1]
        if updater_egress == "fqdn_proxy":
            x["updater_egress"] = container_hours(s["fqdn_proxy_task"], HOURS_PER_MONTH)
        elif updater_egress == "network_firewall":
            # One firewall endpoint (single-AZ updater; ~2x for two AZs). Internet egress still needs a NAT
            # gateway (its hourly and per-GB charges are waived 1:1 when associated) or the updater's public IP.
            x["updater_egress"] = s["network_firewall_endpoint_hour"] * HOURS_PER_MONTH + s["updater_gb_month"] * s["network_firewall_per_gb"]
        elif updater_egress == "nat_gateway":
            # The NAT's Elastic IP ($0.005/h) equals the updater IPv4 already counted in scanner_networking.
            if NAT_GATEWAY["hour"] is None:
                unpriced.append("NAT gateway for the updater (price not retrieved)")
                x["updater_egress"] = 0.0
            else:
                x["updater_egress"] = NAT_GATEWAY["hour"] * HOURS_PER_MONTH + s["updater_gb_month"] * NAT_GATEWAY["per_gb"]
        else:
            x["updater_egress"] = 0.0  # public IPv4 is already in scanner_networking
    else:
        results = q["staged_objects"]
        # GuardDuty object tagging is disabled (results come only from EventBridge; tags are never the verdict).
        x["guardduty_consumer"] = ((results * s["sqs_requests_per_result"] + s["sqs_poll_requests_month"]) * s["sqs_per_request"]
                                   + s["guardduty_alarms"] * s["alarm_month"]
                                   + s["sqs_endpoint_azs"] * HOURS_PER_MONTH * SCANNER_NETWORK["endpoint_hour"])
        n = SCANNER_NETWORK
        x["document_task_endpoints"] = (n["interface_endpoints"] * n["availability_zones"] * HOURS_PER_MONTH * n["endpoint_hour"]
                                        + n["image_and_log_gb"] * n["endpoint_per_gb"])
    reference = ref["monthly_total"]
    added = sum(x.values())
    return {"workspaces": workspaces, "scanner": scanner, "encryption": encryption, "d4": d4, "updater_egress": updater_egress,
            "reference_monthly": reference, "added": x, "added_monthly": added, "monthly_total": reference + added,
            "annual_total": (reference + added) * 12, "unpriced": unpriced,
            "per_clean_document": (reference + added) / q["clean_documents"] if q["clean_documents"] else 0.0}


def scanner_break_even(profile: str = "base", **options) -> dict:
    """Smallest workspace count at which GuardDuty (with its consumer) costs more than self-managed ClamAV
    (with mirror, endpoints and updater egress), both on the expanded estimate; scanned in steps of 50."""
    w = PROFILES[profile]
    for n in range(50, 200_001, 50):
        clam = expanded_security_estimate(n, w, "self_managed", **options)["monthly_total"]
        gd = expanded_security_estimate(n, w, "managed", **{k: v for k, v in options.items() if k != "updater_egress"})["monthly_total"]
        if gd > clam:
            return {"profile": profile, "workspaces": n, "clamav": clam, "guardduty": gd}
    return {"profile": profile, "workspaces": None}


SENSITIVITIES = {
    "2x storage (file size)": lambda w: {**w, "avg_file_bytes": min(25_000_000, w["avg_file_bytes"] * 2)},
    "2x downloads": lambda w: {**w, "downloads_per_document": w["downloads_per_document"] * 2},
    "2x scanner compute": lambda w: {**w, "scan_seconds_per_mb": w["scan_seconds_per_mb"] * 2},
    "scanner at measured PDF-like speed (0.075 s/MB)": lambda w: {**w, "scan_seconds_per_mb": 0.075},
    "2x re-uploads": lambda w: {**w, "reupload_ratio": min(1.0, w["reupload_ratio"] * 2)},
    "365-day retention": lambda w: {**w, "clean_retention_days": 365},
    "3x failed uploads and replays (abuse)": lambda w: {**w, "failed_upload_ratio": min(1.0, w["failed_upload_ratio"] * 3),
                                                        "replay_ratio": min(1.0, w["replay_ratio"] * 3)},
    "3x exports (egress)": lambda w: {**w, "exports_per_active": w["exports_per_active"] * 3},
    "no separate backup copy (sensitivity only; backup is required)": lambda w: {**w, "backup_copy_factor": 0.0},
}


def price_change(prices: dict, factor: float) -> dict:
    changed = copy.deepcopy(prices)
    for p in changed.values():
        p["storage_tiers"] = [(s, v * factor) for s, v in p["storage_tiers"]]
        p["egress_tiers"] = [(s, v * factor) for s, v in p["egress_tiers"]]
        for key in ("write_per_op", "read_per_op", "list_per_op"):
            p[key] *= factor
    return changed


def sensitivity(workspaces: int = 1_000, profile: str = "base") -> list[dict]:
    base_w = PROFILES[profile]
    rows = []
    for provider in PRICES:
        base = cost(provider, workspaces, base_w)["monthly_total"]
        row = {"provider": provider, "base": base}
        for name, change in SENSITIVITIES.items():
            row[name] = cost(provider, workspaces, change(base_w))["monthly_total"]
        row["+25% storage/request/egress prices"] = cost(provider, workspaces, base_w, prices=price_change(PRICES, 1.25))["monthly_total"]
        rows.append(row)
    return rows


def markdown(results: list[dict]) -> str:
    lines = ["| Profile | Workspaces | " + " | ".join(PRICES[k]["label"].split(",")[0] for k in PRICES) + " |",
             "|---|---:|" + "---:|" * len(PRICES)]
    for profile in PROFILES:
        for n in WORKSPACE_COUNTS:
            cells = [f"${r['monthly_total']:,.2f}" for r in results if r["profile"] == profile and r["workspaces"] == n]
            lines.append(f"| {profile} | {n:,} | " + " | ".join(cells) + " |")
    return "\n".join(lines)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="D01-T03 storage cost model")
    parser.add_argument("--json", help="write the full breakdown to this path")
    args = parser.parse_args(argv)
    results = scenarios()
    print(f"Pricing date {PRICING_DATE}; USD; taxes excluded; steady state; planning hypotheses only.\n")
    print(markdown(results))
    if args.json:
        payload = {
            "pricing_date": PRICING_DATE, "prices": {k: {**v, "storage_tiers": str(v["storage_tiers"]),
                                                         "egress_tiers": str(v["egress_tiers"])} for k, v in PRICES.items()},
            "compute": COMPUTE, "profiles": PROFILES, "scenarios": results,
            "sensitivity_1000_base": sensitivity(),
            "growth_aws_1000_base_fixed": growth("aws_s3_frankfurt", 1_000, PROFILES["base"]),
            "growth_aws_1000_base_ramp": growth("aws_s3_frankfurt", 1_000, PROFILES["base"], ramp=True),
            "growth_aws_1000_base_365d": growth("aws_s3_frankfurt", 1_000, {**PROFILES["base"], "clean_retention_days": 365}),
        }
        with open(args.json, "w", encoding="utf-8") as handle:
            json.dump(payload, handle, indent=1, default=str)
    return 0


if __name__ == "__main__":
    sys.exit(main())
