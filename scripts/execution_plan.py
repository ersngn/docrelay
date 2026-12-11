#!/usr/bin/env python3
"""BACKLOG-REPLAN-01: the approved execution plan, its validation and the deterministic selector (read-only).

The plan (docs/backlog/execution_plan.json) is the scheduling authority. It never records completion and never resolves a
gate: completion is decided by check_dependency_plan.resolve_state, from one record source. `next` and `show` read every
input from one resolved commit of the default branch (GitRefSource); `validate` reads the candidate tree (FileSource),
so a plan or completion PR can be checked without becoming active. See docs/evidence/BACKLOG-REPLAN-01.md §8.
"""
from __future__ import annotations

import json
import re
import subprocess

import check_dependency_plan as cdp

PLAN_PATH = "docs/backlog/execution_plan.json"
HUMAN_GATES = ("G04", "G05", "G06")  # baseline stories that need owner approval (progress.json ownerApprovedGates)
SELECTABLE_STATUS = "Approved"  # the only amendment new_item status that authorizes selection (§8.6)
CATEGORIES = {"external", "legal", "owner_decision"}
RELEASE_TYPES = {"adr_accepted", "gate_approved", "manual"}
OVERRIDABLE = {"order"}  # owner directive: an override may never bypass a constraint, dependency, gate or authorization


STATUS_LINE = re.compile(r"^- \*\*Status:\*\*(?P<rest>.*)$", re.MULTILINE)


def fully_accepted(decision: object, src) -> bool:
    """Stricter than the validator's gate rule: the top Status line must read Accepted with no partial qualifier.

    Used for the plan's own decision (ADR-018) and for `adr_accepted` blocker releases, where a partial or per-decision
    acceptance (ADR-017 style) must never count (BACKLOG-REPLAN-01 T-19b, T-33).
    """
    if not cdp.is_accepted(decision, src):
        return False
    line = STATUS_LINE.search(src.read_text(cdp.safe_path(decision)))
    return line is not None and not re.search(r"\bpart|partial|in part", line.group("rest"), re.IGNORECASE)


class SourceError(Exception):
    """The default-branch snapshot is unusable (missing ref, history or file). Always fail closed."""


class GitRefSource:
    """One commit of the default branch: every read and every ancestry check uses the same resolved SHA."""

    def __init__(self, ref: str = "origin/main", repo=None):
        self.repo = str(repo or cdp.ROOT)
        self.ref = ref
        shallow = self._git("rev-parse", "--is-shallow-repository", check=False)
        if shallow.returncode != 0:
            raise SourceError("git is unavailable or this is not a git repository")
        if shallow.stdout.strip() == "true":
            raise SourceError("the clone is shallow; run `git fetch --unshallow origin` (merge ancestry needs full history)")
        resolved = self._git("rev-parse", "--verify", "--quiet", f"{ref}^{{commit}}", check=False)
        if resolved.returncode != 0 or not resolved.stdout.strip():
            raise SourceError(f"the ref {ref!r} does not exist; run `git fetch origin main`")
        self.sha = resolved.stdout.strip()

    def _git(self, *args: str, check: bool = True) -> subprocess.CompletedProcess:
        result = subprocess.run(["git", "-C", self.repo, *args], capture_output=True, text=True, check=False)
        if check and result.returncode != 0:
            raise SourceError(f"git {args[0]} failed: {result.stderr.strip()[:200]}")
        return result

    def read_text(self, path: str) -> str:
        path = cdp.safe_path(path)
        result = self._git("show", f"{self.sha}:{path}", check=False)
        if result.returncode != 0:
            raise SourceError(f"{path} does not exist on {self.ref} ({self.sha[:12]}); run `git fetch origin main`")
        return result.stdout

    def exists(self, path: str) -> bool:
        try:
            path = cdp.safe_path(path)
        except ValueError:
            return False
        return self._git("cat-file", "-e", f"{self.sha}:{path}", check=False).returncode == 0

    def is_merged(self, commit: str) -> bool:
        # Bound to the resolved SHA, never to a ref that could move between reads (T-31).
        if not cdp.SHA.match(str(commit)):
            return False
        return self._git("merge-base", "--is-ancestor", commit, self.sha, check=False).returncode == 0

    def describe(self) -> dict:
        return {"kind": "default-branch", "ref": self.ref, "commit": self.sha}


# ---------------------------------------------------------------------------------------------------------------------
# Plan loading and validation
# ---------------------------------------------------------------------------------------------------------------------

PLAN_KEYS = {"schemaVersion", "id", "revision", "status", "approval", "scope", "milestones", "constraints", "gatePolicy",
             "blockers", "progressBlocked"}
APPROVAL_KEYS = {"approvedOn", "record", "designCommit", "decision"}
MILESTONE_KEYS = {"id", "title", "entries"}
CONSTRAINT_KEYS = {"id", "before", "after", "traceOnly"}
BLOCKER_KEYS = {"item", "category", "evidence", "requiredAction", "release", "independentProgress"}


def load_plan(src) -> dict:
    return json.loads(src.read_text(PLAN_PATH))


def plan_order(plan: dict) -> list[str]:
    return [entry for milestone in plan["milestones"] for entry in milestone["entries"]]


def milestone_of(plan: dict) -> dict[str, str]:
    return {entry: m["id"] for m in plan["milestones"] for entry in m["entries"]}


def gates_of(state) -> set[str]:
    owner_gates = {a["id"] for a in state.amendments if a["kind"] == "owner_gate"}
    return owner_gates | set(HUMAN_GATES)


def new_items_of(state) -> dict[str, dict]:
    return {a["id"]: a for a in state.amendments if a["kind"] == "new_item"}


def constraint_edges(plan: dict, order: list[str], include_trace: bool = False, skip: str | None = None) -> dict[str, set[str]]:
    """after -> before, for enforced constraints (and trace-only ones on request); "*" expands to every other entry."""
    edges: dict[str, set[str]] = {}
    for constraint in plan.get("constraints", []):
        if constraint.get("id") == skip or (constraint.get("traceOnly") and not include_trace):
            continue
        for after in constraint["after"]:
            before = [e for e in order if e != after] if constraint["before"] == ["*"] else constraint["before"]
            edges.setdefault(after, set()).update(before)
    return edges


def _reaches(edges_a: dict[str, set[str]], edges_b: dict[str, set[str]], start: str, target: str) -> bool:
    seen, todo = set(), [start]
    while todo:
        node = todo.pop()
        if node == target:
            return True
        if node in seen:
            continue
        seen.add(node)
        todo.extend(sorted(edges_a.get(node, ())))
        todo.extend(sorted(edges_b.get(node, ())))
    return False


def validate_plan(plan: dict, state, src, require_active: bool) -> tuple[list[str], list[str]]:
    """Every §8.2 rule. Returns (errors, notices). `require_active` adds the activation rules of `next` and `show`."""
    errors: list[str] = []
    notices: list[str] = []
    if state.graph is None or state.errors:
        return [f"dependency state invalid: {e}" for e in (state.errors or ["unresolved graph"])], notices
    if not isinstance(plan, dict) or plan.get("schemaVersion") != 1:
        return ["plan schemaVersion must be 1"], notices
    if extra := set(plan) - PLAN_KEYS:
        errors.append(f"plan has unknown keys {sorted(extra)}")
    if not isinstance(plan.get("revision"), int) or plan["revision"] < 1:
        errors.append("plan revision must be a positive integer")
    if plan.get("status") not in ("approved", "proposed"):
        errors.append("plan status must be 'approved' or 'proposed'")
    if plan.get("scope") != "MVP":
        errors.append("plan scope must be 'MVP'")
    approval = plan.get("approval") or {}
    if set(approval) - APPROVAL_KEYS:
        errors.append(f"plan approval has unknown keys {sorted(set(approval) - APPROVAL_KEYS)}")
    if plan.get("status") == "approved" and any(not approval.get(k) for k in APPROVAL_KEYS):
        errors.append("an approved plan needs approval.approvedOn, record, designCommit and decision")
    if require_active:
        if plan.get("status") != "approved":
            errors.append("the plan is not approved; active selection refuses a proposed plan")
        elif not fully_accepted(approval.get("decision"), src):
            errors.append(f"the plan's decision {approval.get('decision')} is not Accepted on this source; active selection refuses it")

    milestones = plan.get("milestones")
    if not isinstance(milestones, list) or not milestones:
        return errors + ["plan milestones must be a non-empty list"], notices
    seen_ids: set[str] = set()
    for m in milestones:
        if not isinstance(m, dict) or set(m) - MILESTONE_KEYS or not m.get("id") or not isinstance(m.get("entries"), list):
            errors.append(f"malformed milestone {m!r}")
            continue
        if m["id"] in seen_ids:
            errors.append(f"duplicate milestone id {m['id']}")
        seen_ids.add(m["id"])
        if not m["entries"]:
            errors.append(f"milestone {m['id']} has no entries")
    if errors:
        return errors, notices

    order = plan_order(plan)
    stories = {r["id"]: r for r in state.stories}
    items = new_items_of(state)
    gates = gates_of(state)
    graph, complete = state.graph, state.complete
    pos = {e: i for i, e in enumerate(order)}
    dupes = sorted({e for e in order if order.count(e) > 1})
    if dupes:
        errors.append(f"duplicate plan entries {dupes}")
    for entry in order:
        if entry in stories:
            if stories[entry]["phase"] != "MVP":
                errors.append(f"{entry} is a {stories[entry]['phase']} story; only MVP stories may be planned")
        elif entry in items:
            pass
        else:
            errors.append(f"{entry} is not a baseline MVP story or an amendment new_item (gates, work packages and other tracks are never plan entries)")
    remaining = sorted(r["id"] for r in state.stories if r["phase"] == "MVP" and r["id"] not in complete)
    if missing := [r for r in remaining if r not in pos]:
        errors.append(f"remaining MVP stories missing from the plan {missing}")
    open_authorized = sorted(i for i, a in items.items() if i not in complete and a["status"] == SELECTABLE_STATUS)
    if missing := [i for i in open_authorized if i not in pos]:
        errors.append(f"open authorized amendment items missing from the plan {missing}")
    for entry in order:
        for dep in sorted(graph.get(entry, ())):
            if dep in complete:
                continue
            if dep in pos:
                if pos[dep] > pos[entry]:
                    errors.append(f"{entry} is ordered before its hard prerequisite {dep}")
            elif dep not in gates:
                errors.append(f"{entry} depends on {dep}, which is not complete, not a gate and not an earlier entry")

    # Constraints.
    constraint_ids: set[str] = set()
    for c in plan.get("constraints", []):
        if not isinstance(c, dict) or set(c) - CONSTRAINT_KEYS or not c.get("id") or not c.get("before") or not c.get("after"):
            errors.append(f"malformed constraint {c!r}")
            continue
        if c["id"] in constraint_ids:
            errors.append(f"duplicate constraint id {c['id']}")
        constraint_ids.add(c["id"])
        if "*" in c["after"] or ("*" in c["before"] and c["before"] != ["*"]):
            errors.append(f"constraint {c['id']}: '*' is allowed only as the whole 'before' list")
            continue
        for ref in (c["after"] + ([] if c["before"] == ["*"] else c["before"])):
            if ref not in pos:
                errors.append(f"constraint {c['id']} references {ref}, which is not a plan entry")
        if c["before"] == ["*"] and c["after"] != [order[-1]]:
            errors.append(f"constraint {c['id']}: the 'after' of a '*' constraint must be the last entry")
    if errors:
        return errors, notices
    for c in plan.get("constraints", []):
        befores = [e for e in order if e not in c["after"]] if c["before"] == ["*"] else c["before"]
        others = constraint_edges(plan, order, skip=c["id"])
        for after in c["after"]:
            for before in befores:
                if pos[before] > pos[after]:
                    errors.append(f"constraint {c['id']}: {before} must precede {after} in the order")
                implied = _reaches(graph, others, after, before)
                if c.get("traceOnly") and not implied:
                    errors.append(f"constraint {c['id']} is traceOnly but {after} -> {before} is not implied")
                if not c.get("traceOnly") and implied and c["before"] != ["*"]:
                    errors.append(f"constraint {c['id']} is enforced but {after} -> {before} is already implied; mark it traceOnly")

    # Gate policy.
    policy = plan.get("gatePolicy", {})
    for gate, rule in policy.items():
        if gate not in gates:
            errors.append(f"gatePolicy names {gate}, which is not a gate")
        if not isinstance(rule, dict) or set(rule) != {"independentProgress"} or not isinstance(rule["independentProgress"], bool):
            errors.append(f"gatePolicy {gate} must be {{'independentProgress': bool}}")
    for gate in sorted(gates):
        reachable = any(gate in graph.get(e, ()) for e in order) or gate in pos
        if reachable and gate not in policy and gate not in complete and gate not in state.approved_gates:
            errors.append(f"gate {gate} guards a plan entry but has no gatePolicy")

    # Blockers.
    blocked = set(state.progress.get("blocked", {}))
    blocker_items: set[str] = set()
    for b in plan.get("blockers", []):
        if not isinstance(b, dict) or set(b) != BLOCKER_KEYS:
            errors.append(f"malformed blocker {b!r} (fields {sorted(BLOCKER_KEYS)})")
            continue
        item = b["item"]
        if item not in pos:
            errors.append(f"blocker names {item}, which is not a plan entry")
            continue
        if item in blocker_items:
            errors.append(f"duplicate blocker for {item}")
        blocker_items.add(item)
        if item in blocked:
            errors.append(f"{item} is both in progress.json 'blocked' and a plan blocker")
        if b["category"] not in CATEGORIES:
            errors.append(f"blocker {item}: category must be one of {sorted(CATEGORIES)}")
        if not isinstance(b["independentProgress"], bool):
            errors.append(f"blocker {item}: independentProgress must be a boolean")
        if not cdp.evidence_text(b["evidence"], src) and not src.exists(str(b["evidence"])):
            errors.append(f"blocker {item}: evidence {b['evidence']} does not exist")
        release = b["release"] if isinstance(b["release"], dict) else {}
        kind = release.get("type")
        if kind not in RELEASE_TYPES:
            errors.append(f"blocker {item}: release type must be one of {sorted(RELEASE_TYPES)}")
        elif kind == "adr_accepted":
            try:
                cdp.safe_path(release.get("decision"))
            except ValueError:
                errors.append(f"blocker {item}: unsafe or missing release decision path")
        elif kind == "gate_approved":
            gate = release.get("gate")
            if gate not in gates or gate == item:
                errors.append(f"blocker {item}: release gate must be another existing gate")
        if release.get("item") == item or release.get("gate") == item:
            errors.append(f"blocker {item}: a release may never be the item's own completion or gate")
        if item in complete:
            notices.append(f"blocker on {item} is retired: {item} is complete")
    if "progressBlocked" in plan:
        rule = plan["progressBlocked"]
        if not isinstance(rule, dict) or set(rule) != {"independentProgress"} or not isinstance(rule["independentProgress"], bool):
            errors.append("progressBlocked must be {'independentProgress': bool}")
    for item in sorted(blocked):
        if item not in pos and item not in complete:
            errors.append(f"progress.json blocks {item}, which is not a plan entry")
    return errors, notices


# ---------------------------------------------------------------------------------------------------------------------
# Selection (§8.5)
# ---------------------------------------------------------------------------------------------------------------------


def _blocker_released(blocker: dict, state, src) -> bool:
    release = blocker["release"]
    if release["type"] == "adr_accepted":
        return fully_accepted(release.get("decision"), src)
    if release["type"] == "gate_approved":
        return release.get("gate") in state.complete
    return False  # manual: only an owner-approved plan change releases it


def evaluate(plan: dict, state, src) -> tuple[dict, dict[str, dict]]:
    """The selection result and the per-entry deferral reasons (plan order)."""
    order = plan_order(plan)
    graph, complete = state.graph, state.complete
    gates = gates_of(state)
    items = new_items_of(state)
    policy = plan.get("gatePolicy", {})
    constraints = constraint_edges(plan, order)
    blockers = {b["item"]: b for b in plan.get("blockers", [])}
    blocked = state.progress.get("blocked", {})
    blocked_independent = plan.get("progressBlocked", {}).get("independentProgress", False)
    approved_human = set(state.progress.get("ownerApprovedGates", []))
    deferred: dict[str, dict] = {}

    def gate_open(g: str) -> bool:
        return g not in complete

    for entry in order:
        if entry in complete:
            continue
        waits = sorted({d for d in graph.get(entry, ()) if d not in complete} | {d for d in constraints.get(entry, ()) if d not in complete})
        if waits and all(w in deferred for w in waits):
            deferred[entry] = {"class": "behind", "items": waits}
            continue
        outside = [w for w in waits if w not in deferred]
        if outside:
            non_gates = [w for w in outside if w not in gates]
            if non_gates:
                return {"status": "BLOCKED", "item": entry, "reasons": [{"class": "hard", "items": non_gates}]}, deferred
            stop = [g for g in outside if gate_open(g) and not policy.get(g, {}).get("independentProgress", False)]
            if stop:
                return {"status": "CHECKPOINT", "checkpoint": {"id": stop[0], "kind": "owner_gate", "item": entry,
                                                               "action": f"owner approval of {stop[0]} (amendment_progress.json approvedGates, citing its Accepted ADR)"}}, deferred
            deferred[entry] = {"class": "gate", "gates": outside}
            continue
        if entry in blocked:
            if blocked_independent:
                deferred[entry] = {"class": "blocked", "reason": blocked[entry]}
                continue
            return {"status": "BLOCKED", "item": entry, "reasons": [{"class": "blocked", "detail": blocked[entry]}]}, deferred
        if entry in blockers and not _blocker_released(blockers[entry], state, src):
            b = blockers[entry]
            if b["independentProgress"]:
                deferred[entry] = {"class": "blocker", "category": b["category"], "requiredAction": b["requiredAction"],
                                   "release": b["release"]["type"]}
                continue
            return {"status": "BLOCKED", "item": entry, "reasons": [{"class": "blocker", "requiredAction": b["requiredAction"]}]}, deferred
        if entry in HUMAN_GATES and entry not in approved_human:
            if policy.get(entry, {}).get("independentProgress", False):
                deferred[entry] = {"class": "gate", "gates": [entry]}
                continue
            return {"status": "CHECKPOINT", "checkpoint": {"id": entry, "kind": "human_gate", "item": entry,
                                                           "action": f"owner approval of {entry} (progress.json ownerApprovedGates)"}}, deferred
        if entry in items and items[entry]["status"] != SELECTABLE_STATUS:
            return {"status": "CHECKPOINT", "checkpoint": {"id": entry, "kind": "authorization", "item": entry,
                                                           "action": f"{entry} has status {items[entry]['status']!r}; owner authorization (status Approved) or its verified completion record is required"}}, deferred
        return {"status": "NEXT", "id": entry}, deferred
    if all(e in complete for e in order):
        return {"status": "COMPLETE"}, deferred
    pending = []
    for entry, reason in deferred.items():
        if reason["class"] in ("gate",):
            pending.extend(g for g in reason["gates"] if g not in pending)
        elif reason["class"] in ("blocker", "blocked"):
            pending.append(entry)
    return {"status": "BLOCKED", "item": None, "reasons": [{"class": "deferred"}], "pendingOwnerActions": pending}, deferred


def deferred_list(deferred: dict[str, dict]) -> list[dict]:
    return [{"id": k} | v for k, v in deferred.items()]
