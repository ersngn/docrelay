#!/usr/bin/env python3
"""D01-T03 bounded local ClamAV benchmark (synthetic data only; standard library only).

Starts the D01-approved pinned ClamAV image with the same hardening and clamd limits as the spike fixture
(tests/DocRelay.Spikes.StorageScanner/Fixtures/ClamAvFixture.cs): non-root, read-only root filesystem,
all capabilities dropped, no-new-privileges, 2 GiB memory, 1 CPU, 64 pids, tmpfs only, clamd published on
127.0.0.1 only, freshclam never started. Payloads are generated in memory (random bytes, a synthetic
PDF-like file, a synthetic OOXML/ZIP document); nothing is read from disk and no customer data is used.

This is a characterization of ONE developer machine. It is not a production SLA or capacity guarantee.

Usage: python3 scripts/d01_scanner_benchmark.py [--samples N] [--json PATH]
Requires Docker. Exit code 0 on success, 2 if Docker is unavailable, 1 on a failed sanity check.
"""
from __future__ import annotations

import argparse
import concurrent.futures
import io
import json
import os
import platform
import shutil
import socket
import statistics
import struct
import subprocess
import sys
import time
import zipfile

IMAGE = "clamav/clamav:1.5.5-debian@sha256:5d5e5c417136d53eb326985c8cb7b39427e8cd70f1d8d1ab039622d80322e7cf"
def clamd_conf(max_scan_size: str) -> str:
    """The spike fixture's clamd.conf (MaxScanSize 30M); only MaxScanSize can be varied for characterization."""
    return "\n".join([
        "Foreground yes", "TCPSocket 3310", "TCPAddr 0.0.0.0", "DatabaseDirectory /var/lib/clamav",
        "LogFile /var/log/clamav/clamd.log", "LogTime yes", "StreamMaxLength 30M", f"MaxScanSize {max_scan_size}",
        "MaxFileSize 26M", "MaxRecursion 8", "MaxFiles 50", "MaxScanTime 60000", "AlertExceedsMax yes",
        "AlertEncrypted yes", "AlertEncryptedArchive yes", "AlertEncryptedDoc yes", "AlertBrokenExecutables yes",
    ])
SIZES = {"100KB": 100_000, "1MB": 1_000_000, "5MB": 5_000_000, "10MB": 10_000_000, "25MB": 25_000_000}
CHUNK = 1 << 16


def instream_frames(payload: bytes, chunk: int = CHUNK):
    """Yield the clamd INSTREAM wire frames: 4-byte big-endian length + data, then a zero-length terminator."""
    for offset in range(0, len(payload), chunk):
        part = payload[offset:offset + chunk]
        yield struct.pack(">I", len(part)) + part
    yield struct.pack(">I", 0)


def percentile(values: list[float], p: float) -> float:
    """Nearest-rank percentile (p in 0..100) of a non-empty list."""
    if not values:
        raise ValueError("no values")
    ordered = sorted(values)
    rank = max(1, -(-len(ordered) * p // 100))  # ceil without float error
    return ordered[int(rank) - 1]


def synthetic_payload(kind: str, size: int, seed: int) -> bytes:
    """Deterministic synthetic payload of exactly `size` bytes."""
    rnd = __import__("random").Random(seed)
    if kind == "random":
        return rnd.randbytes(size)
    if kind == "pdf":
        tail = b"\nendstream endobj\ntrailer << /Root 1 0 R >>\n%%EOF\n"

        def head(length: int) -> bytes:
            return b"%PDF-1.7\n1 0 obj << /Type /Catalog >> endobj\n2 0 obj << /Length " + str(length).encode() + b" >> stream\n"

        body_len = size - len(head(size)) - len(tail)
        body_len = size - len(head(body_len)) - len(tail)
        return head(body_len) + rnd.randbytes(body_len) + tail
    if kind == "ooxml":
        # A DOCX-shaped ZIP (stored, so its size can be matched exactly) with XML parts and one binary part.
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, "w", compression=zipfile.ZIP_STORED) as archive:
            archive.writestr("[Content_Types].xml", '<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>')
            archive.writestr("word/document.xml", "<w:document>" + "<w:p>synthetic</w:p>" * 200 + "</w:document>")
            overhead = len(buffer.getvalue()) + 600  # local + central-directory records
            archive.writestr("word/media/image1.bin", rnd.randbytes(max(0, size - overhead)))
        data = buffer.getvalue()
        if len(data) > size:
            raise ValueError("ooxml overhead larger than target size")
        return data + b"\0" * (size - len(data))  # trailing padding after the ZIP end record
    raise ValueError(kind)


def eicar() -> bytes:
    # Assembled at runtime so this source file never contains the standard test string verbatim.
    return ("X5O!P%@AP[4\\PZX54(P^)7CC)7}$" + "EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*").encode("ascii")


class Clamd:
    def __init__(self, port: int, timeout: float = 90.0):
        self.port, self.timeout = port, timeout

    def command(self, name: str) -> str:
        with socket.create_connection(("127.0.0.1", self.port), timeout=self.timeout) as s:
            s.sendall(b"z" + name.encode() + b"\0")
            return self._read(s)

    def scan(self, payload: bytes) -> tuple[str, float]:
        start = time.perf_counter()
        with socket.create_connection(("127.0.0.1", self.port), timeout=self.timeout) as s:
            s.sendall(b"zINSTREAM\0")
            for frame in instream_frames(payload):
                s.sendall(frame)
            reply = self._read(s)
        return reply, time.perf_counter() - start

    @staticmethod
    def _read(s: socket.socket) -> str:
        data = b""
        while not data.endswith(b"\0"):
            part = s.recv(4096)
            if not part:
                break
            data += part
        return data.rstrip(b"\0").decode("utf-8", "replace")


def safe_scan(clamd: "Clamd", payload: bytes) -> tuple[str, float]:
    """A scan whose connection failure is recorded as a non-OK outcome (fail closed), not raised."""
    start = time.perf_counter()
    try:
        return clamd.scan(payload)
    except OSError as error:
        return f"CONNECTION-ERROR {type(error).__name__}", time.perf_counter() - start


def docker(*args: str, check: bool = True) -> str:
    return subprocess.run(["docker", *args], check=check, capture_output=True, text=True).stdout.strip()


def start_scanner(conf: str, tmpfs_size: str = "64m") -> tuple[str, int, float]:
    name = f"d01-bench-{os.getpid()}"
    started = time.perf_counter()
    docker("run", "-d", "--rm", "--name", name, "--user", "1000:1000", "--read-only", "--cap-drop", "ALL",
           "--security-opt", "no-new-privileges", "--memory", "2g", "--cpus", "1", "--pids-limit", "64",
           *[x for mount in ("/tmp", "/run/clamav", "/var/log/clamav", "/var/lock")
             for x in ("--tmpfs", f"{mount}:uid=1000,gid=1000,noexec,nosuid,nodev,size={tmpfs_size if mount == '/tmp' else '64m'}")],
           "-p", "127.0.0.1::3310", "-e", f"DOCRELAY_CLAMD_CONF={conf}", "--entrypoint", "/bin/sh", IMAGE,
           "-c", 'printf "%s\\n" "$DOCRELAY_CLAMD_CONF" > /tmp/clamd.conf && exec clamd --foreground --config-file=/tmp/clamd.conf')
    port = int(docker("port", name, "3310/tcp").rsplit(":", 1)[1])
    clamd = Clamd(port, timeout=5)
    while time.perf_counter() - started < 300:
        try:
            if clamd.command("PING") == "PONG":
                return name, port, time.perf_counter() - started
        except OSError:
            pass
        time.sleep(0.5)
    docker("rm", "-f", name, check=False)
    raise RuntimeError("clamd did not become ready within 300 s")


def memory_mib(name: str) -> float:
    raw = docker("stats", "--no-stream", "--format", "{{.MemUsage}}", name).split("/")[0].strip()
    value, unit = float(raw[:-3]), raw[-3:]
    return value * {"KiB": 1 / 1024, "MiB": 1, "GiB": 1024}[unit]


def run(samples: int, max_scan_size: str, tmpfs_size: str = "64m") -> dict:
    name, port, cold_ready = start_scanner(clamd_conf(max_scan_size), tmpfs_size)
    clamd = Clamd(port)
    results: dict = {
        "image": IMAGE, "host": {"os": platform.platform(), "machine": platform.machine(), "cpus_visible": os.cpu_count()},
        "limits": {"memory": "2 GiB", "cpus": 1, "pids": 64, "tmpfs_tmp": tmpfs_size, "MaxScanSize": max_scan_size},
        "samples_per_cell": samples,
        "note": "every sample is a distinct payload: clamd caches clean-file hashes, so repeats would measure the cache",
        "cold_start_to_ready_s": round(cold_ready, 2),
    }
    try:
        results["version"] = clamd.command("VERSION")
        results["memory_idle_mib"] = round(memory_mib(name), 1)
        verdict, first = clamd.scan(eicar())
        if "FOUND" not in verdict:
            raise SystemExit(f"sanity check failed: EICAR not detected ({verdict})")
        results["sanity_eicar"] = {"verdict": verdict, "first_scan_s": round(first, 3)}
        clean, _ = clamd.scan(synthetic_payload("random", 1000, 1))
        if not clean.endswith("OK"):
            raise SystemExit(f"sanity check failed: clean payload not OK ({clean})")
        cells, peak = [], 0.0
        for kind in ("random", "pdf", "ooxml"):
            for label, size in SIZES.items():
                timings, verdicts = [], set()
                for sample in range(samples):
                    payload = synthetic_payload(kind, size, seed=size * 1000 + sample)
                    verdict, seconds = clamd.scan(payload)
                    timings.append(seconds)
                    verdicts.add(verdict.split(":", 1)[-1].strip())
                peak = max(peak, memory_mib(name))
                cells.append({
                    "kind": kind, "size": label, "bytes": size, "n": samples, "verdicts": sorted(verdicts),
                    "median_s": round(statistics.median(timings), 4),
                    "max_s": round(max(timings), 4),
                    "p95_s": round(percentile(timings, 95), 4) if samples >= 20 else None,
                    "mb_per_s_median": round(size / 1e6 / statistics.median(timings), 1),
                })
        results["cells"] = cells
        concurrency = []
        for workers in (1, 2, 4, 8):
            payloads = [synthetic_payload("ooxml", 10_000_000, seed=workers * 100_000 + i) for i in range(workers * 4)]
            start = time.perf_counter()
            with concurrent.futures.ThreadPoolExecutor(workers) as pool:
                outcomes = list(pool.map(lambda p: safe_scan(clamd, p), payloads))
            wall = time.perf_counter() - start
            peak = max(peak, memory_mib(name))
            ok = [t for v, t in outcomes if v.endswith("OK")]
            concurrency.append({
                "workers": workers, "scans": len(outcomes), "ok": len(ok), "wall_s": round(wall, 2),
                "ok_scans_per_s": round(len(ok) / wall, 2),
                "median_ok_latency_s": round(statistics.median(ok), 3) if ok else None,
                "non_ok_replies": sorted({v for v, _ in outcomes if not v.endswith("OK")}),
            })
        results["concurrency_10MB_ooxml"] = concurrency
        results["memory_peak_sampled_mib"] = round(peak, 1)
        oversized, _ = safe_scan(clamd, b"\0" * 31_500_000)  # beyond StreamMaxLength 30M: must not be "OK"
        results["oversize_stream_31_5MB"] = oversized
    finally:
        docker("rm", "-f", name, check=False)
    return results


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--samples", type=int, default=20)
    parser.add_argument("--json", help="write results to this path")
    parser.add_argument("--max-scan-size", default="30M", help="clamd MaxScanSize (spike fixture: 30M)")
    parser.add_argument("--tmpfs-size", default="64m", help="size of the scanner's /tmp spool (spike fixture: 64m)")
    args = parser.parse_args(argv)
    if args.samples < 1:
        parser.error("--samples must be >= 1")
    if shutil.which("docker") is None or subprocess.run(["docker", "info"], capture_output=True).returncode != 0:
        print("Docker is unavailable: the benchmark cannot run (not skipped silently).", file=sys.stderr)
        return 2
    results = run(args.samples, args.max_scan_size, args.tmpfs_size)
    text = json.dumps(results, indent=2)
    if args.json:
        with open(args.json, "w", encoding="utf-8") as handle:
            handle.write(text + "\n")
    print(text)
    return 0


if __name__ == "__main__":
    sys.exit(main())
