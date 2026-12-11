#!/usr/bin/env python3
"""Validate the amended dependency plan, approvals and completions (ADR-015 §11).

The immutable baseline (docs/backlog/stories.csv, progress.json) is read, never edited. Amendments live in
docs/backlog/dependency_amendments.csv and their approvals/completions in amendment_progress.json.

Checks:
  1. Premise: the baseline plus each implicit edge is cyclic (messaging needs the registry W01 creates;
     W01 creating trials needs B01).
  2. The amended graph is acyclic and enforces the ordering rules (W00, ENT-00, GATE-ADR015, W01 !-> B01,
     every plan-gated story -> ENT-00; plan-gated operations derived from the API Specification).
  3. amendment_progress.json: gates are approved only with an Accepted ADR; completed items have evidence
     under docs/evidence, a merged commit reachable from the default branch, and complete prerequisites.
  4. progress.json never records a baseline story complete before its amendment prerequisites, and F04
     stays blocked until W00 is verifiably complete.
  5. The owner-approved F03 scope amendment points durable idempotency at F04-T04.
Read-only; no network. Exit 1 on any failure.
"""
from __future__ import annotations

import csv
import io
import json
import os
import re
import subprocess
import sys
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable

ROOT = Path(__file__).resolve().parents[1]
BACKLOG = ROOT / "docs/backlog"
EVIDENCE = ROOT / "docs/evidence"
API_SPEC = ROOT / "docs/api/API_Specification.md"

REGISTRY_DEPENDENT = ["F04", "F04-T04", "W01", "N01"]
GATED_BY_ADR015 = ["W00", "W01", "I01-T04"]
W00_MUST_NOT_REACH = ["F04", "I01", "I02", "W01"]
HELD_UNTIL_W00 = "F04"
OD6_GATE = "GATE-OD6"
# ADR-015 §10: completion evidence must cite each security test the item owns as "§10.N".
REQUIRED_SECURITY_TESTS = {
    "W00": [5, 11, 12, 14],
    "I01-T04": list(range(20, 29)) + [39, 40],
    "W01": list(range(1, 20)) + list(range(29, 39)),
}
# Requirements carried forward after W00 merged (ADR-015 implementation notes): the owning item's completion
# evidence must contain these phrases.
# ADR-015 Amendment A9 (W01 owner decision D-11) splits §10.37: W01 proves its part (no trial, subscription, entitlement or
# billing row, and no plan-gated operation reachable) and cites it as "§10.37 W01 part"; ENT-00 proves the fail-closed
# entitlement port (409 PLAN_RESTRICTED, no side effect) and cites "§10.37 PLAN_RESTRICTED". Both stay mandatory.
REQUIRED_EVIDENCE_PHRASES = {
    "W01": ["§10.11 WITH CHECK", "§10.37 W01 part"],
    "F04": ["ON DELETE RESTRICT"],
    "ENT-00": ["§10.37 PLAN_RESTRICTED"],
}
DATE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
SHA = re.compile(r"^[0-9a-f]{7,40}$")
ACCEPTED = re.compile(r"^- \*\*Status:\*\*\s*(?:\*\*)?Accepted\b", re.MULTILINE)
STATUS_LINE = re.compile(r"^- \*\*Status:\*\*.*$", re.MULTILINE)


HIDDEN = re.compile(r"<!--|^\s*(```|~~~)", re.MULTILINE)
FULLY_ACCEPTED = re.compile(r"- \*\*Status:\*\* (?:\*\*)?Accepted(?:\*\*)? by the owner on [0-9]{4}-[0-9]{2}-[0-9]{2}\.?")
# Baseline completion records written before merge information was recorded (F01, F02 as in-PR candidates; F03 with the
# ADR-015 acceptance). Exactly these three keep their historical shape; every other record cites its merged commit.
LEGACY_BASELINE_COMPLETIONS = ("F01", "F02", "F03")
HARD_STOP_GATES = ("GATE-OD6",)  # owner gates whose approval needs the exact acceptance form (BACKLOG-REPLAN-01 OR-6)
# The decision each hard-stop gate must cite, pinned in code: a CSV edit can never point the gate at another Accepted ADR.
HARD_STOP_DECISIONS = {"GATE-OD6": "docs/decisions/ADR-019-module-graph-contracts-cycles.md"}


def full_sha(value: object) -> bool:
    """A commit id as a record must give it: a string of 7-40 lowercase hex digits and nothing else."""
    return isinstance(value, str) and SHA.fullmatch(value) is not None


def status_paragraph(text: str) -> str | None:
    """The FIRST `- **Status:**` line of a decision record and its continuation lines (until a blank line, a heading
    or another top-level bullet). It must be in the record's header: before the first `## ` section, and with no HTML
    comment or code fence before it (a hidden or later Status line never counts)."""
    first = STATUS_LINE.search(text)
    if first is None:
        return None
    before = text[:first.start()]
    if re.search(r"^## ", before, re.MULTILINE) or HIDDEN.search(before):
        return None
    lines = [first.group(0)]
    for line in text[first.end():].split("\n")[1:]:
        if not line.strip() or line.startswith(("- ", "#")):
            break
        lines.append(line)
    return "\n".join(lines)


# --- Record sources (BACKLOG-REPLAN-01 §8.4) -------------------------------------------------------------------------
# Every file the resolver reads goes through one source, so a selection can never mix trees. FileSource reads the
# candidate (working) tree and is the default: `validate`, CI and the existing tests. execution_plan.GitRefSource reads
# one resolved commit of the default branch for `next` and `show`.


def safe_path(path: object) -> str:
    """A repository-relative POSIX path taken from a record. Fails closed on anything that could escape the tree."""
    if not isinstance(path, str) or not path or "\0" in path or "\\" in path or path.startswith(("/", "-")):
        raise ValueError(f"unsafe record path {path!r}")
    if any(part in ("", ".", "..") for part in path.split("/")):
        raise ValueError(f"unsafe record path {path!r}")
    return path


class FileSource:
    """The candidate tree on disk (the working tree by default)."""

    def __init__(self, root: Path = ROOT):
        self.root = Path(root)

    def _contained(self, path: str) -> Path:
        """The file itself, refusing any symlink on the way (a record can never point outside its directory)."""
        path = safe_path(path)
        target = self.root / path
        if target.resolve() != self.root.resolve() / path:
            raise ValueError(f"record path {path!r} goes through a symbolic link")
        return target

    def read_text(self, path: str) -> str:
        return self._contained(path).read_text(encoding="utf-8")

    def exists(self, path: str) -> bool:
        try:
            return self._contained(path).is_file()
        except ValueError:
            return False

    def is_merged(self, commit: str) -> bool:
        return git_is_merged(commit, self.root)

    def describe(self) -> dict:
        return {"kind": "candidate-tree", "root": str(self.root)}


DEFAULT_SOURCE = FileSource()


def read_csv(name: str, src=None) -> list[dict[str, str]]:
    text = (src or DEFAULT_SOURCE).read_text(f"docs/backlog/{name}")
    return list(csv.DictReader(io.StringIO(text.lstrip("\ufeff"), newline="")))


def read_json(name: str, src=None) -> dict:
    return json.loads((src or DEFAULT_SOURCE).read_text(f"docs/backlog/{name}"))


def split(value: str) -> list[str]:
    return [p.strip() for p in value.replace("\n", ";").split(";") if p.strip()]


def baseline_graph(src=None) -> dict[str, set[str]]:
    return {r["id"]: set(split(r["deps"])) for r in read_csv("stories.csv", src)}


def plan_gated_stories(src=None) -> set[str]:
    """Stories owning an operation whose documented errors include QUOTA_EXCEEDED or PLAN_RESTRICTED."""
    spec = (src or DEFAULT_SOURCE).read_text("docs/api/API_Specification.md")
    gated = {
        m.group(1)
        for m in re.finditer(r"#### (\w+) — \w+ `[^`]+`(.*?)(?=\n#### |\n## |\Z)", spec, re.S)
        if "QUOTA_EXCEEDED" in m.group(2) or "PLAN_RESTRICTED" in m.group(2)
    }
    return {r["id"] for r in read_csv("stories.csv", src) if gated & set(split(r["operations"]))}


def amendment_items(amendments: list[dict[str, str]], *kinds: str) -> dict[str, dict[str, str]]:
    return {a["id"]: a for a in amendments if a["kind"] in kinds}


def amended_graph(baseline: dict[str, set[str]], amendments: list[dict[str, str]]) -> dict[str, set[str]]:
    graph = {k: set(v) for k, v in baseline.items()}
    for a in amendments:
        kind, deps = a["kind"], set(split(a["depends_on"]))
        if kind in ("new_item", "owner_gate"):
            if a["id"] in graph:
                raise ValueError(f"{a['id']} already exists")
            graph[a["id"]] = deps
            if a["target"]:
                graph[a["target"]].add(a["id"])  # a task blocks its parent story's completion
        elif kind == "added_dependency":
            graph[a["target"]] |= deps
        elif kind == "scope_amendment":
            if a["target"] not in graph:
                raise ValueError(f"scope amendment for unknown item {a['target']}")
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


def evidence_text(evidence: object, src=None) -> str | None:
    """The text of an evidence file named by a record, or None when it is not a readable file under docs/evidence."""
    src = src or DEFAULT_SOURCE
    if isinstance(evidence, os.PathLike):
        evidence = Path(evidence).as_posix()  # callers may pass a relative Path (existing API)
    try:
        path = safe_path(evidence)
    except ValueError:
        return None
    if not path.startswith("docs/evidence/") or not src.exists(path):
        return None
    return src.read_text(path)


def missing_security_tests(item: str, evidence: str, src=None) -> list[int]:
    required = REQUIRED_SECURITY_TESTS.get(item, [])
    if not required:
        return []
    text = evidence_text(evidence, src) or ""
    return [n for n in required if not re.search(rf"§10\.{n}(?!\d)", text)]


def missing_evidence_phrases(item: str, evidence: str, src=None) -> list[str]:
    text = evidence_text(evidence, src) or ""
    return [phrase for phrase in REQUIRED_EVIDENCE_PHRASES.get(item, []) if phrase not in text]


def is_accepted(decision: object, src=None) -> bool:
    """True when the decision file exists in the source and its FIRST Status line reads Accepted."""
    src = src or DEFAULT_SOURCE
    try:
        path = safe_path(decision)
    except ValueError:
        return False
    if not src.exists(path):
        return False
    paragraph = status_paragraph(src.read_text(path))
    return paragraph is not None and ACCEPTED.match(paragraph) is not None


def fully_accepted(decision: object, src=None) -> bool:
    """Stricter than is_accepted: the first Status paragraph is exactly one line,
    `- **Status:** **Accepted** by the owner on YYYY-MM-DD.` (an allowlist; any qualifier, condition or continuation
    fails). Used for hard-stop gates, the plan's decision (ADR-018) and `adr_accepted` blocker releases."""
    if not is_accepted(decision, src):
        return False
    paragraph = status_paragraph((src or DEFAULT_SOURCE).read_text(safe_path(decision)))
    return paragraph is not None and FULLY_ACCEPTED.fullmatch(paragraph.strip()) is not None


def git_env() -> dict[str, str]:
    """The environment for git: no inherited GIT_* variables (repository, object directory, alternates), no replace
    objects and no grafts (an .git/info/grafts entry could make an unmerged commit look merged)."""
    return {k: v for k, v in os.environ.items() if not k.startswith("GIT_")} | {"GIT_NO_REPLACE_OBJECTS": "1",
                                                                                 "GIT_GRAFT_FILE": os.devnull}


def git_is_merged(commit: str, root: Path = ROOT) -> bool:
    """Candidate validation's merge check: `commit` is an ancestor of refs/remotes/origin/main in `root`'s repository.
    DEFAULT_BRANCH_REF is honoured only with BACKLOG_SELECTOR_TEST=1 (tests); otherwise any override fails closed."""
    ref = os.environ.get("DEFAULT_BRANCH_REF", "refs/remotes/origin/main")  # full name: never shadowed by a local ref
    if "DEFAULT_BRANCH_REF" in os.environ and os.environ.get("BACKLOG_SELECTOR_TEST") != "1":
        return False
    if not ref.startswith("refs/remotes/") or not full_sha(commit):
        return False
    result = subprocess.run(
        ["git", "--no-replace-objects", "-C", str(root), "merge-base", "--is-ancestor", commit, ref],
        capture_output=True, check=False, env=git_env())
    return result.returncode == 0


def check_graph(baseline, amendments, gated_stories) -> tuple[list[str], dict[str, set[str]] | None]:
    errors: list[str] = []
    for edge, label in ((("F04", "W01"), "messaging -> registry owned by W01"), (("W01", "B01"), "W01 creating trials via B01")):
        implied = {k: set(v) for k, v in baseline.items()}
        implied[edge[0]].add(edge[1])
        if find_cycle(implied) is None:
            errors.append(f"expected the baseline + implicit edge ({label}) to be cyclic; the premise changed")

    graph = amended_graph(baseline, amendments)
    if cycle := find_cycle(graph):
        return errors + ["amended plan has a cycle: " + " -> ".join(cycle)], None

    for item in REGISTRY_DEPENDENT:
        if not reaches(graph, item, "W00"):
            errors.append(f"{item} must depend (transitively) on W00")
    for item in GATED_BY_ADR015:
        if not reaches(graph, item, "GATE-ADR015"):
            errors.append(f"{item} must depend (transitively) on GATE-ADR015")
    for item in W00_MUST_NOT_REACH:
        if reaches(graph, "W00", item):
            errors.append(f"W00 must not depend on {item}")
    if not reaches(graph, "N01", "I01-T04"):
        errors.append("N01 must depend (transitively) on I01-T04, which owns the email-sender abstraction")
    if reaches(graph, "I01-T04", "N01"):
        errors.append("I01-T04 must not depend on N01 (ADR-015 revision 5)")
    if not reaches(graph, "B01", "ENT-00"):
        errors.append("B01 must depend on ENT-00 (it replaces the fail-closed entitlement default; ADR-015 §7, A9)")
    if reaches(graph, "W01", "B01"):
        errors.append("W01 must not depend on B01 (trial provisioning belongs to B01)")
    for story in sorted(gated_stories):
        if not reaches(graph, story, "ENT-00"):
            errors.append(f"plan-gated story {story} must depend (transitively) on ENT-00")
    # BACKLOG-REPLAN-01 OR-1: once registered, the OD-6 module-cycle gate protects B01 and every plan-gated story. The
    # edges exist only for B01, K01 and W03; every other protected item must reach the gate through the graph.
    if OD6_GATE in graph:
        for item in sorted({"B01"} | set(gated_stories)):
            if not reaches(graph, item, OD6_GATE):
                errors.append(f"{item} must depend (transitively) on {OD6_GATE} (OD-6 module-cycle decision)")
    return errors, graph


def check_progress(graph, amendments, progress, amendment_progress, is_merged: Callable[[str], bool], src=None) -> list[str]:
    return evaluate_progress(graph, amendments, progress, amendment_progress, is_merged, src)[0]


def evaluate_progress(graph, amendments, progress, amendment_progress, is_merged: Callable[[str], bool], src=None):
    """Errors, the verified amendment completions and the valid gate approvals (one computation for both tools)."""
    errors: list[str] = []
    gates = amendment_items(amendments, "owner_gate")
    items = amendment_items(amendments, "new_item")
    baseline_done = set(progress.get("completed", {}))

    if amendment_progress.get("schemaVersion") != 1:
        errors.append("amendment_progress.json schemaVersion must be 1")
    extra = set(amendment_progress) - {"schemaVersion", "_note", "approvedGates", "completed"}
    if extra:
        errors.append(f"amendment_progress.json has unknown keys {sorted(extra)}")
    approved = amendment_progress.get("approvedGates", {})
    completed = amendment_progress.get("completed", {})

    valid_gates: set[str] = set()
    for gate, record in approved.items():
        if gate not in gates:
            errors.append(f"approved gate {gate} is not an owner_gate in dependency_amendments.csv")
            continue
        missing = [k for k in ("decision", "approvedOn", "approvedBy", "record") if not record.get(k)]
        if missing:
            errors.append(f"gate {gate} approval lacks {missing}")
            continue
        if not DATE.match(record["approvedOn"]):
            errors.append(f"gate {gate} approvedOn must be YYYY-MM-DD")
            continue
        try:
            decision_exists = (src or DEFAULT_SOURCE).exists(safe_path(record["decision"]))
        except ValueError:
            decision_exists = False
        if record["decision"] != gates[gate]["decision"] or not decision_exists:
            errors.append(f"gate {gate} must cite its decision file {gates[gate]['decision']}")
            continue
        if not is_accepted(record["decision"], src):
            errors.append(f"gate {gate} cites {record['decision']}, whose Status is not Accepted")
            continue
        if gate in HARD_STOP_DECISIONS and record["decision"] != HARD_STOP_DECISIONS[gate]:
            errors.append(f"gate {gate} must cite {HARD_STOP_DECISIONS[gate]} (pinned for a hard-stop gate)")
            continue
        if gate in HARD_STOP_GATES and not fully_accepted(record["decision"], src):
            errors.append(f"gate {gate} cites {record['decision']}, whose Status is not exactly "
                          "'- **Status:** **Accepted** by the owner on YYYY-MM-DD.' (a hard-stop gate needs full acceptance)")
            continue
        valid_gates.add(gate)

    def complete(node: str, verified: set[str]) -> bool:
        return node in baseline_done or node in valid_gates or node in verified

    verified: set[str] = set()
    for item in sorted(completed, key=lambda i: len(topological(graph, [i])) if i in graph else 0):
        record = completed[item]
        if item not in items:
            errors.append(f"completed {item} is not a new_item in dependency_amendments.csv")
            continue
        evidence = str(record.get("evidence", ""))
        if not record.get("evidence") or evidence_text(evidence, src) is None:
            errors.append(f"completed {item} needs an evidence file under docs/evidence")
            continue
        commit = record.get("mergedCommit")
        if not full_sha(commit) or not is_merged(commit):
            errors.append(f"completed {item} needs a mergedCommit reachable from the default branch")
            continue
        if not record.get("pr"):
            errors.append(f"completed {item} needs the merged PR reference")
            continue
        missing = [d for d in sorted(graph[item]) if not complete(d, verified)]
        if missing:
            errors.append(f"completed {item} has incomplete prerequisites {missing}")
            continue
        if absent := missing_security_tests(item, evidence, src):
            errors.append(f"completed {item} evidence does not cite ADR-015 security tests {absent}")
            continue
        if missing_phrases := missing_evidence_phrases(item, evidence, src):
            errors.append(f"completed {item} evidence lacks required statements {missing_phrases}")
            continue
        verified.add(item)

    for gate, decision in sorted(HARD_STOP_DECISIONS.items()):
        if gate in gates and gates[gate]["decision"] != decision:
            errors.append(f"owner gate {gate} must name the decision {decision} (pinned for a hard-stop gate)")
    for story, record in sorted(progress.get("completed", {}).items()):
        if not (isinstance(record, dict) and record.get("evidence")):
            continue  # an evidence-less record is rejected by backlog.check_integrity (validate, next, show)
        # BACKLOG-REPLAN-01 owner correction B: a baseline completion counts only with a merge commit reachable from the
        # default branch (the source's resolved commit for `next`/`show`; origin/main for candidate validation, where a
        # completion PR cites the implementation merge that is already on main). Only the legacy records have none.
        if "mergedCommit" in record:
            commit = record["mergedCommit"]
            if not full_sha(commit) or not is_merged(commit):
                errors.append(f"progress.json {story} mergedCommit is not a commit reachable from the default branch")
        elif story not in LEGACY_BASELINE_COMPLETIONS:
            errors.append(f"progress.json {story} needs mergedCommit (its merged implementation PR); only "
                          f"{', '.join(LEGACY_BASELINE_COMPLETIONS)} are legacy records without one")
        evidence = record["evidence"]
        if story in REQUIRED_SECURITY_TESTS and (absent := missing_security_tests(story, evidence, src)):
            errors.append(f"progress.json {story} evidence does not cite ADR-015 security tests {absent}")
        if missing := missing_evidence_phrases(story, evidence, src):
            errors.append(f"progress.json {story} evidence lacks required statements {missing}")

    amendment_nodes = set(items) | set(gates)
    for story in sorted(baseline_done):
        if story in graph:
            missing = [d for d in sorted(graph[story]) if d in amendment_nodes and not complete(d, verified)]
            if missing:
                errors.append(f"progress.json records {story} complete before amendment prerequisites {missing}")

    if "W00" not in verified and HELD_UNTIL_W00 not in progress.get("blocked", {}):
        errors.append(f"{HELD_UNTIL_W00} must stay in progress.json 'blocked' until W00 is verifiably complete")
    return errors, verified, valid_gates


def check_scope(amendments) -> list[str]:
    scope = [a for a in amendments if a["kind"] == "scope_amendment" and a["target"] == "F03"]
    if not scope or "F04-T04" not in scope[0]["notes"] or scope[0]["status"] != "Approved":
        return ["F03 scope amendment must be owner-approved and point durable idempotency at F04-T04"]
    return []


def check(baseline, amendments, progress, amendment_progress, gated_stories=None, is_merged=git_is_merged, src=None) -> list[str]:
    return evaluate(baseline, amendments, progress, amendment_progress, gated_stories, is_merged, src)[0]


def evaluate(baseline, amendments, progress, amendment_progress, gated_stories=None, is_merged=git_is_merged, src=None):
    """All of check()'s errors, the amended graph, the verified amendment completions and the valid gate approvals."""
    gated_stories = plan_gated_stories(src) if gated_stories is None else gated_stories
    errors, graph = check_graph(baseline, amendments, gated_stories)
    if graph is None:
        return errors, None, set(), set()
    progress_errors, verified, valid_gates = evaluate_progress(graph, amendments, progress, amendment_progress, is_merged, src)
    return errors + progress_errors + check_scope(amendments), graph, verified, valid_gates


@dataclass
class State:
    """The resolved backlog state of one source (BACKLOG-REPLAN-01 §8.4): what is complete is decided here only."""

    errors: list[str]
    graph: dict[str, set[str]] | None
    complete: set[str]
    approved_gates: set[str]
    stories: list[dict[str, str]]
    amendments: list[dict[str, str]]
    progress: dict
    amendment_progress: dict
    gated: set[str] = field(default_factory=set)


def resolve_state(src=None, is_merged: Callable[[str], bool] | None = None) -> State:
    """The amended graph and the verified complete set of one source, with every error check() would report."""
    src = src or DEFAULT_SOURCE
    is_merged = is_merged or src.is_merged
    stories = read_csv("stories.csv", src)
    amendments = read_csv("dependency_amendments.csv", src)
    progress = read_json("progress.json", src)
    amendment_progress = read_json("amendment_progress.json", src)
    gated = plan_gated_stories(src)
    baseline = {r["id"]: set(split(r["deps"])) for r in stories}
    try:
        errors, graph, verified, valid_gates = evaluate(baseline, amendments, progress, amendment_progress, gated, is_merged, src)
    except (KeyError, ValueError) as error:
        return State([str(error)], None, set(), set(), stories, amendments, progress, amendment_progress, gated)
    complete = set(progress.get("completed", {})) | set(valid_gates) | set(verified)
    return State(errors, graph, complete, set(valid_gates), stories, amendments, progress, amendment_progress, gated)


def main() -> int:
    baseline = baseline_graph()
    amendments = read_csv("dependency_amendments.csv")
    try:
        errors = check(baseline, amendments, read_json("progress.json"), read_json("amendment_progress.json"))
    except (KeyError, ValueError, OSError) as error:
        errors = [str(error)]
    if errors:
        for error in errors:
            print("DEPENDENCY PLAN INVALID: " + error, file=sys.stderr)
        return 1
    graph = amended_graph(baseline, amendments)
    print("OK: amended plan is acyclic; approvals and completions verified.")
    print("Order to K01: " + " -> ".join(topological(graph, ["K01"])))
    return 0


if __name__ == "__main__":
    sys.exit(main())
