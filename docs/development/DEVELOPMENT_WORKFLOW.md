# Development workflow (risk-based, owner-gated)

- **Status:** approved by the owner (DEV-OPT-01, 2026-12-04). Canonical: CLAUDE.md, skills and agent files point here
  and do not restate it. Evidence and rationale: `docs/evidence/DEV-OPT-01.md`.
- **Precedence:** CLAUDE.md invariants and owner decisions, then this workflow, then the task skills, then plugin
  techniques (`.claude/rules/tool-routing.md`). A plugin instruction never overrides a gate defined here.
- **Goal:** fewer avoidable correction rounds, without weakening correctness, security, tests or owner approval.

## 1. Work items

A task is either:
- a **backlog story** (or agreed subtask), selected by `python3 scripts/backlog.py next` from the approved execution
  plan (`docs/backlog/EXECUTION_PLAN.md`, ADR-018), with completion recorded in `docs/backlog/progress.json` only as
  CLAUDE.md describes: by a documentation PR after the implementation merge, citing its `mergedCommit` (ADR-018 §12); or
- an **amendment item** (a `new_item` in `docs/backlog/dependency_amendments.csv` with status `Approved`, for example
  D01-T04 or G01-T04), selected by the plan like a story, with completion recorded after merge in
  `docs/backlog/amendment_progress.json` by a separate documentation PR (ADR-015 §11); or
- an **owner-authorized work package** (for example P1-x, CI-OPT-01, DEV-OPT-01): an explicit owner instruction names
  it and its scope. It is not in the backlog, `backlog.py` is not used to select it, and it never gets a
  `progress.json` entry. Its acceptance criteria are the owner's instruction. An owner instruction that names a
  concrete change (for example "fix the flaky test X") is such a package. It never carries the scope of a plan entry
  or amendment item; a **gate-resolution work package** (only the decision record for a `CHECKPOINT` of kind
  `owner_gate`, ADR-018 §10) is the one gate-related kind, and it never implements a gated story. Without a
  backlog story or an owner instruction, no task starts.

Both use one branch (`task/<id>-<slug>`, or a cloud-assigned `claude/*` branch), one PR, and the evidence file
`docs/evidence/<id>.md`. Selection follows the approved plan; an owner instruction may override only plan *order*
(recorded in the evidence), never a dependency, scheduling constraint, gate or authorization. Plan changes follow
`docs/backlog/EXECUTION_PLAN.md` (reason, revision, review, owner approval, merge and green main CI).

**Branch first.** Before writing any task artifact (design note, evidence file, code), create the isolated feature
branch from the latest main, or verify the authorized existing one: the current branch, a clean working tree, and its
base. Task artifacts are never written on main.

## 2. Risk levels

Classify by **actual impact**, never by diff size or task label. The main session proposes the level when the task is
Ready and records it in the evidence file and the PR. A reviewer may raise it; only the owner may lower it.

| Level | The task … |
|---|---|
| **HIGH** | **changes** a mechanism or contract that others rely on: transaction executors, concurrency, locking, idempotency, outbox/inbox or retry mechanisms; RLS, grants, roles or the tenant scope; migrations or schema; authentication or authorization policy infrastructure; a new or changed public API or error-code contract; billing or payments; secret handling, upload scanning or token mechanisms; cross-module BuildingBlocks infrastructure; the raw-SQL inventory; the CI workflow, classifier or `CI gate`; repository approval gates |
| **MEDIUM** | **uses** those mechanisms through existing ports (most product stories); frontend work that consumes API contracts or session state; test-infrastructure changes; refactoring inside one module |
| **LOW** | documentation, copy, token-conformant styling, repository metadata, and test additions that weaken nothing |

**Not LOW:** a test change that removes, loosens or skips an existing security or correctness assertion is at least
MEDIUM, and HIGH when it concerns a HIGH mechanism.

## 3. Flow per level

Every task, whatever its level, ends with **acceptance verification** (each criterion checked against actual results)
and a **final diff review** by the main session (`git diff <base>...<head>`: scope, secrets, data boundaries, claims).

| Level | Before implementation | After implementation |
|---|---|---|
| LOW | Short plan | Checks, final diff review, CI, owner review. No reviewer agent required |
| MEDIUM | Plan in the PR: scope, acceptance criteria, non-goals, test list | `code-reviewer`; `security-reviewer` when the change touches a **security-relevant path** (below); fix findings (§6); checks; CI; owner review |
| HIGH | Design note (§4) → `architect-reviewer` → **owner design approval** (the main session stops here) | Test-first from the approved test matrix → `code-reviewer` (Opus) and `security-reviewer` → fix findings (§6) → checks → CI → owner review |

**Security-relevant paths:** tenant-data persistence or queries, RLS and the workspace scope, authentication or
authorization, recipient sessions and links, uploads and file handling, billing, secrets and tokens, PII in logs,
errors or tests.

The HIGH design review (`architect-reviewer`) runs from `/implement-task` before implementation. The post-implementation
reviews run through `/review-task`.

A change to the approved design or to an invariant during implementation needs **renewed owner approval** before it is
implemented.

**Resuming an approved HIGH design.** The owner's approval is recorded in the design note with:
- the date;
- the commit SHA of the approved design note;
- the main SHA it was reviewed against (its baseline).

Implementation may then start or resume, in the same or a later session, **without repeating the design gate**, if:
- the design note is unchanged since the approved commit (`git diff <approved-sha> -- docs/evidence/<id>.md`, except
  for added implementation evidence);
- the scope and the invariants are unchanged;
- the relevant baseline is unchanged: no commit on main since the baseline changes the sources, contracts or decisions
  the design relies on (`git log <baseline>..origin/main -- <paths named in the design>`).

If any of these changed, `architect-reviewer` reviews the delta and the owner approves again before implementation
continues.

## 4. HIGH design note

A "Design" section in `docs/evidence/<id>.md`, written before implementation. An ADR is used only when a canonical
decision (an approved ADR, the SAD, a contract) changes. Contents:
- the invariants the change establishes or preserves;
- a **failure-mode table**: concurrent and interleaved use, faults at each step, resource ownership and lifetime
  (who closes what, and when), outcome truthfulness (what the caller is told in each case);
- the **programming contract**: what is enforced (and by which test) versus what is a convention callers must follow;
- scope, non-goals and the acceptance criteria;
- the **test matrix** from `architect-reviewer` (scenarios derived from the requirements and failure modes, not from
  the implementation; each invariant with a negative control).

## 5. Definition of Ready and Definition of Done

**Ready:**
- the task's identity and authorization (backlog story or named work package);
- a risk level;
- stable, testable acceptance criteria;
- scope and non-goals;
- prerequisites merged;
- human gates identified;
- HIGH: an owner-approved design note and test matrix.

**Done:** the backend Definition of Done (`BACKEND_ENGINEERING_STANDARDS.md` §17) and code review checklist (§16)
apply as written. In addition:
- every acceptance criterion has recorded evidence: the commands actually run and their results. Unrun checks are
  reported as not run;
- no claim is unverified. That includes "equivalent mutant", "unreachable" and "rolled back";
- no open Blocker or Major, except a limitation the owner explicitly accepted, with an accurate account of its impact
  (§6);
- the evidence file and the affected documents are updated, and the scope was respected;
- HIGH: each new invariant has a negative control, run on a freshly built binary.

## 6. Reviews

**Independence.** Reviewers are the project subagents in `.claude/agents/`. Each runs in a separate, read-only context
with a `Read, Grep, Glob` allowlist: no edits, no shell, no MCP, no persistent memory, and no approvals or merges. The
main session fills in the fixed template in the agent file. It gives:
- the task ID and the approved acceptance criteria;
- the base and head SHAs;
- the path of a diff file, produced outside the repository with
  `git diff <base>...<head> > <scratch>/<id>-<head>.diff`, with the changed-file list
  (`git diff --name-status <base>...<head>`) and the SHAs in its first lines;
- the relevant source paths;
- for HIGH, the approved design note and test matrix.

It adds no summary of its own. Evidence files and implementer statements are **claims to verify**, not proof.

**Reproduction.** A reviewer that needs a run returns a reproduction request: the proposed test or command, and the
result that would confirm or refute the finding.

**Vetting.** The main session never executes a reviewer-provided command blindly. It first checks the request against:
- the task scope and authorization;
- the configured permissions;
- the security and data-boundary rules (`.claude/rules/data-boundaries.md`). That means synthetic data only, no
  production or external targets, no credentials or secrets, nothing destructive, and no change outside the task
  branch.

It runs a request that passes, as written, and returns the raw output to the same reviewer (through the same agent
instance where possible). An unsafe or unauthorized request is not run: it is reported, to the reviewer and in the
review record, and to the owner when it blocks a finding.

**Models.** `architect-reviewer` runs on Opus. `code-reviewer` runs on Sonnet by default; for HIGH the main session
passes `model: opus` on the Agent call. `security-reviewer` inherits the session model.

**Severity.**

| Severity | Meaning |
|---|---|
| Blocker | A reachable security breach, data loss, data-integrity or tenant-isolation failure, or a false success outcome |
| Major | Violates a stated invariant or contract under plausible use; or an invariant has no test |
| Minor | Robustness, clarity or a test gap that touches no stated invariant |
| Nit | Style or wording |

**Merge criteria.** There is no open Blocker or Major. A finding becomes a documented limitation only by the owner's
explicit acceptance, with an accurate account of its impact, whatever its severity. A reachable security breach, data
loss, tenant-isolation failure or false success outcome is never waived merely to meet the round target (§7). In HIGH work, a Minor
that touches a stated invariant is fixed or listed for the owner. Other Minors may be deferred with a tracked
follow-up. Reviewers report; only the owner accepts and merges.

**Entry point.** `/review-task` runs the review for the task's level. It is the one review path: Superpowers review
workflows and ad-hoc reviewer agents are not used for DocRelay changes.

## 7. Stop and escalate to the owner

The main session stops and asks the owner when:
- a fix would change the approved design, an invariant or a contract;
- a second review round finds a new Blocker or Major in the same component or invariant. This means redesign, not
  another patch. A review round is one pass over a head commit, by the reviewer agents or by the owner. A finding the
  owner accepted as a limitation is not counted again;
- the scope would grow beyond the authorization;
- a human gate is reached (security, compliance, billing, merge, deployment);
- a reachable production data-integrity or security defect is found outside the task's scope (stop and report);
- a required capability (Docker, PostgreSQL, a reviewer agent) is unavailable. This is reported, not worked around.

**Target:** at most two owner review rounds per task. It is an efficiency target, not an acceptance limit.

## 8. Tool and skill routing

- **One execution path:** CLAUDE.md, this workflow, and `/next-task`, `/implement-task` and `/review-task`. The main
  session is the only writer in a working tree. Subagents never write.
- **Superpowers** techniques may support the main session: `brainstorming` and `writing-plans` as input to a plan or
  design note, `test-driven-development`, `systematic-debugging` and `verification-before-completion`. They must not
  bypass risk classification, owner gates, the single writer, review boundaries or the stop rules.
- **Not used for DocRelay tasks:**
  - `subagent-driven-development`: continuous execution, its own rulings, implementer subagents;
  - `dispatching-parallel-agents`: concurrent writers;
  - `executing-plans`: unattended execution;
  - `requesting-code-review`: a second review path;
  - `finishing-a-development-branch`: offers to merge.

## 9. Enforced controls versus conventions

| Control | Kind |
|---|---|
| Reviewer tool allowlists (`tools` in `.claude/agents/*.md`) | **Enforced** by Claude Code, for the named agent type only. A general-purpose agent gets every tool |
| Local permission rules (`.claude/settings.json`: ask on push and PR creation, deny `gh pr merge`, force push, hard reset, `.env` and secrets) | **Enforced** locally by Claude Code, not on GitHub |
| CI jobs and `CI gate`, architecture tests, hygiene, backlog and script checks, the change-aware classifier | **Enforced** as checks: they run and report. They do not block a merge, because the repository has no branch protection (GitHub API 403, private Free plan) |
| Risk level, Definition of Ready/Done, review order, severity, stop rules, the single writer, model routing, owner approval and merge | **Convention** (instructions), verified by owner review |
| Selection reads one default-branch commit (full ref name, no symbolic ref, no replace objects); unmerged plans and completions never count; ADR-018 and `GATE-OD6`'s ADR need the exact acceptance line; `GATE-OD6`/`G06` stay non-bypassable and G06 last (`scripts/backlog.py`, `scripts/execution_plan.py`, `scripts/check_dependency_plan.py`) | **Enforced** by the selector and `validate` (exit 2 on violation) |
| G06 completion invariant (selectable and recordable only when every remaining MVP story and open `Approved` amendment item is complete); baseline completions need a reachable `mergedCommit` (except legacy F01–F03); `GATE-OD6` must cite the pinned ADR-019 | **Enforced** by the selector and `validate` (exit 2 on violation) |
| Which `show` reasons are `overridable` (only plan order; never while the queue is stopped, past a hard-stop gate or a stopping hold, or for an item the selector would not select at its turn) | **Enforced** as reported data; **acting** on an override is a convention (implement-task step 1), verified by owner review |
| Owner-only writes to `approvedGates`/`ownerApprovedGates`; owner-only plan, gate-policy and blocker-policy changes; `git fetch` freshness, `source.commit` equal to the remote head and green `main` CI before acting on a selection | **Convention**, verified by owner review (the tools check shape and history, not authorship or CI). `DEFAULT_BRANCH_REF` is refused unless `BACKLOG_SELECTOR_TEST=1` (enforced for `next`/`show`; for `validate` an unflagged override makes every merge check fail) |

## 10. Measurement

Per task, in the evidence file:
- every owner interaction, and the owner rounds that found a Blocker or Major;
- Blockers and Majors found before implementation (design review) and after (reviewer agents, owner);
- duration from authorization to ready and to merge;
- commits and wall-clock time after the first "complete" claim, as a rework proxy (not effort);
- CI job minutes, using the `gh api` method recorded in `docs/evidence/DEV-OPT-01.md`.

Results from single tasks are anecdotal.

## 11. Delivery priorities

Owner directive of 2026-12-16; evidence in `docs/evidence/TEST-STABILITY-01.md` §7 and `docs/evidence/T02-T01.md` §21.
The focus is usable end-to-end MVP workflows.

**Priority order when choosing what to do inside an authorized task:**
1. working functionality;
2. acceptance criteria;
3. security, tenant isolation and authorization;
4. data integrity and truthful outcomes;
5. contract compatibility;
6. required tests and CI;
7. maintainability;
8. optional performance.

The order allocates effort; it never resolves a conflict. Where functionality conflicts with security, tenant
isolation, data integrity or truthful outcomes, the safer option applies or the owner decides. This order never lowers a
gate. The risk levels (§2), the flow per level (§3), the review severity and merge criteria (§6),
the stop rules (§7) and every CLAUDE.md invariant apply unchanged. A Blocker or Major, an unmet mandatory acceptance
criterion, and a failed required CI check still block, whatever their place in the list.

**Scope rules:**
- **No unsolicited work.** Without an owner instruction, do not start foundation remediation, redesigns, broad
  refactoring, benchmark or stress campaigns, mutation campaigns beyond the mandatory invariant checks, micro-optimizations
  or speculative scale work.
- **Performance.** A performance finding interrupts a task only when it violates an applicable mandatory requirement or
  creates a material risk. Resource-exhaustion and availability bounds (for example request-body limits, admission
  budgets, connection or memory exhaustion) are security findings, not optional performance.
- **Non-blocking findings.** Minor and Nit findings that are not fixed may be deferred, as §6 allows: a Minor with a
  tracked follow-up (a tracked issue, or an open item in the evidence file that the owner sees), a Nit with a record in the
  evidence file or the PR. §6 still applies: in HIGH work, a Minor that touches a stated invariant is fixed or listed for
  the owner.
