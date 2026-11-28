#!/usr/bin/env python3
"""Validate the amended dependency plan (ADR-015) without editing the immutable baseline backlog.

Reads docs/backlog/stories.csv (baseline) and docs/backlog/dependency_amendments.csv, then checks:
  1. The baseline plus the implicit "messaging needs the workspace registry, owned by W01" edge is cyclic
     (the problem ADR-015 solves).
  2. The amended graph (baseline + new items + added dependencies) is acyclic.
  3. Every registry-dependent item reaches W00, and every bootstrap-related item reaches GATE-ADR015.
  4. F04 stays held in progress.json until W00 is completed, so `backlog.py next` cannot select it early.
  5. The F03 scope amendment exists and points durable idempotency at F04-T04.
Read-only; no network. Exit 1 on any failure.
"""
from __future__ import annotations

import csv
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
BACKLOG = ROOT / "docs/backlog"

REGISTRY_DEPENDENT = ["F04", "F04-T04", "W01", "N01"]
GATED_BY_ADR015 = ["W00", "W01", "I01-T04"]


def read_csv(name: str) -> list[dict[str, str]]:
    with (BACKLOG / name).open(encoding="utf-8-sig", newline="") as f:
        return list(csv.DictReader(f))


def split(value: str) -> list[str]:
    return [p.strip() for p in value.replace("\n", ";").split(";") if p.strip()]


def baseline_graph() -> dict[str, set[str]]:
    return {r["id"]: set(split(r["deps"])) for r in read_csv("stories.csv")}


def amended_graph(baseline: dict[str, set[str]], amendments: list[dict[str, str]]) -> dict[str, set[str]]:
    graph = {k: set(v) for k, v in baseline.items()}
    for a in amendments:
        kind, deps = a["kind"], set(split(a["depends_on"]))
        if kind in ("new_item", "owner_gate"):
            if a["id"] in graph:
                raise ValueError(f"{a['id']} already exists in the baseline")
            graph[a["id"]] = deps
            if a["target"]:
                graph[a["target"]].add(a["id"])  # a task blocks its parent story's completion
        elif kind == "added_dependency":
            graph[a["target"]] |= deps
        elif kind == "scope_amendment":
            continue
        else:
            raise ValueError(f"unknown amendment kind {kind!r}")
    unknown = {d for deps in graph.values() for d in deps} - graph.keys()
    if unknown:
        raise ValueError(f"unknown dependencies: {sorted(unknown)}")
    return graph


def find_cycle(graph: dict[str, set[str]]) -> list[str] | None:
    state: dict[str, int] = {}
    stack: list[str] = []

    def visit(node: str) -> list[str] | None:
        state[node] = 1
        stack.append(node)
        for dep in sorted(graph[node]):
            if state.get(dep) == 1:
                return stack[stack.index(dep):] + [dep]
            if dep not in state and (cycle := visit(dep)):
                return cycle
        stack.pop()
        state[node] = 2
        return None

    for node in sorted(graph):
        if node not in state and (cycle := visit(node)):
            return cycle
    return None


def reaches(graph: dict[str, set[str]], start: str, target: str) -> bool:
    seen, todo = set(), [start]
    while todo:
        node = todo.pop()
        if node == target:
            return True
        if node not in seen:
            seen.add(node)
            todo.extend(graph[node])
    return False


def topological(graph: dict[str, set[str]], focus: list[str]) -> list[str]:
    order: list[str] = []
    done: set[str] = set()

    def visit(node: str) -> None:
        if node in done:
            return
        done.add(node)
        for dep in sorted(graph[node]):
            visit(dep)
        order.append(node)

    for node in focus:
        visit(node)
    return order


def check(baseline: dict[str, set[str]], amendments: list[dict[str, str]], progress: dict) -> list[str]:
    errors: list[str] = []

    implied = {k: set(v) for k, v in baseline.items()}
    implied["F04"].add("W01")  # messaging tables need the registry that W01 creates in the baseline
    if find_cycle(implied) is None:
        errors.append("expected the baseline + implicit registry edge to be cyclic; the premise changed")

    graph = amended_graph(baseline, amendments)
    if cycle := find_cycle(graph):
        errors.append("amended plan has a cycle: " + " -> ".join(cycle))
        return errors

    for item in REGISTRY_DEPENDENT:
        if not reaches(graph, item, "W00"):
            errors.append(f"{item} must depend (transitively) on W00")
    for item in GATED_BY_ADR015:
        if not reaches(graph, item, "GATE-ADR015"):
            errors.append(f"{item} must depend (transitively) on GATE-ADR015")
    if reaches(graph, "W00", "W01") or any(reaches(graph, "W00", s) for s in ("I01", "I02", "F04")):
        errors.append("W00 must not depend on F04, I01, I02 or W01")

    completed = progress.get("completed", {})
    if "W00" not in completed and "F04" not in progress.get("blocked", {}) and "F04" not in completed:
        errors.append("F04 must stay in progress.json 'blocked' until W00 is completed")

    scope = [a for a in amendments if a["kind"] == "scope_amendment" and a["target"] == "F03"]
    if not scope or "F04-T04" not in scope[0]["notes"]:
        errors.append("F03 scope amendment must point durable idempotency at F04-T04")
    return errors


def main() -> int:
    baseline = baseline_graph()
    amendments = read_csv("dependency_amendments.csv")
    progress = json.loads((BACKLOG / "progress.json").read_text(encoding="utf-8"))
    try:
        errors = check(baseline, amendments, progress)
    except (KeyError, ValueError) as error:
        errors = [str(error)]
    if errors:
        for error in errors:
            print("DEPENDENCY PLAN INVALID: " + error, file=sys.stderr)
        return 1
    graph = amended_graph(baseline, amendments)
    chain = topological(graph, ["N01"])
    print("OK: amended plan is acyclic. Order to N01: " + " -> ".join(chain))
    return 0


if __name__ == "__main__":
    sys.exit(main())
