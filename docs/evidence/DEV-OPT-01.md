# DEV-OPT-01 — Risk-based AI development workflow and independent reviewers

- **Type:** owner-authorized work package (not a backlog story; no `progress.json` entry).
- **Risk level:** LOW by impact under the new workflow: documentation, agent configuration and repository metadata,
  no product code, contract, dependency or CI change. Its review dimensions were covered by the independent Phase A
  design review (§3).
- **Base:** main `d49521a963e909d7fc8d2c001d7068b35ace42e4`, after the P1-D merge (PR #26). Post-merge main CI
  [47295028957](https://github.com/ersngn/docrelay/actions/runs/47295028957): success.
- **Authorization:**
  - Phase A, discovery and design, was read-only.
  - The owner approved the revised design and authorized Phase B only (2026-12-04).
  - P1-D.1, P1-C and every other task are not started.

## 1. Approved decisions (owner, 2026-12-04)

1. LOW, MEDIUM and HIGH risk levels.
2. The main session is the only implementation writer.
3. New `architect-reviewer` and `code-reviewer` agents.
4. `security-reviewer` is reused and refined.
5. The architect reviewer runs on Opus.
6. The code reviewer runs on Sonnet by default and on Opus for HIGH.
7. Design notes live in the task evidence document; an ADR is used when a canonical decision changes.
8. The rule scoping and routing conflicts are fixed.
9. The GitHub plan and the manual owner gates stay as they are.
10. The housekeeping is part of this PR.

**Policy clarifications:**
- Risk follows actual impact. A test change that weakens a guarantee is never LOW.
- Every task gets acceptance verification and a final diff review.
- LOW needs no reviewer agent. MEDIUM needs a code review, plus a security review when relevant. HIGH needs an
  independently reviewed design and owner approval before implementation, then code and security reviews.
- A design or invariant change needs renewed approval.
- Two owner rounds is a target, not a limit. A reachable breach, data loss, tenant-isolation failure or false success
  outcome is never waived.

## 2. Phase A findings (summary)

**Inventory problems fixed here:**
1. `.claude/rules/frontend.md` was scoped to the nonexistent `src/Web/**`, so it never loaded.
2. `marketing.md` had no `paths`, so it loaded in every session.
3. CLAUDE.md line 41 and `implement-task` assumed backlog stories only, while recent work consists of owner-authorized
   work packages.
4. `tool-routing.md` claimed "`main` protected". The GitHub API returns 403 for branch protection on this private
   Free-plan repository.
5. Superpowers execution and review workflows conflicted with the owner gates and the single writer:
   `subagent-driven-development` (continuous execution, its own rulings, implementer subagents) and
   `dispatching-parallel-agents`.
6. There were four overlapping review paths.

**Root causes of P1-D's correction rounds** (evidence-based; P1-D evidence sections cited):
- **E1:** no failure-mode analysis before implementation. Parallel joins were rated Minor in §14; the owner's round 1
  turned them into Majors (§16.1). Further interleavings were found in §17.1–§17.3 and §18.1.
- **E2:** a fix introduced unreviewed architecture. The fire-and-forget close, the pool-wide `Clear()` and a premature
  "rolled back" message came in with 43a61d5 and were all confirmed as defects in round 3 (§18.1).
- **E3:** implementation-biased tests. A test asserted a different backend pid; scenarios were missing until a
  reviewer named them.
- **E4:** unverified self-assessment. R13 was declared equivalent (§10) and was refuted (§17.4).
- **E5:** the programming contract (structured awaiting) was decided last (§19).
- **E6:** there was no design review before implementation.

**Hypotheses:**
- H1: the acceptance bar expanded per round because no HIGH Definition of Done existed.
- H2: an earlier contract decision would have saved rounds.

## 3. Independent Phase A design review (separate read-only context)

**Reviewer:** the built-in Plan agent (no edit or write tools). It read the sources at `d49521a`, not a summary.
- **Verdict:** approve with revisions. It found no Blocker, six Majors and eight Minors.
- **Adopted:**
  - **M1:** HIGH narrowed to *changing* a mechanism or contract (the draft would have made about 51 of 71 stories
    HIGH).
  - **M2:** the Superpowers conflicts are named explicitly.
  - **M3:** one review path, through `/review-task`.
  - **M4:** fixed reviewer templates, a documented diff command, evidence treated as claims, and a reproduction
    protocol.
  - **M5:** the existing backend Definition of Done (§17) and checklist (§16) are reused.
  - **M6:** the baseline counts every owner interaction, and pilot results are anecdotal.
  - **Minors:** citation fixes, the CLAUDE.md line 41 amendment, the false protection claim, model routing listed
    under conventions, allowlists applying per agent type, marketing planning still loading its rule, Minors on HIGH
    invariants, and a stop at the `next-task` design gate.
- **Not adopted:** splitting the housekeeping into its own PR (m6); the owner's brief includes it.

## 4. Changes (Phase B)

**New:**
- `docs/development/DEVELOPMENT_WORKFLOW.md`: the canonical policy;
- `.claude/agents/architect-reviewer.md` (Read/Grep/Glob, Opus);
- `.claude/agents/code-reviewer.md` (Read/Grep/Glob, Sonnet);
- this file.

**Updated:**
- `.claude/agents/security-reviewer.md`: fixed input template, severity scale, reproduction requests; tools unchanged;
  model inherited;
- `.claude/skills/implement-task`: work-package path, risk step, HIGH design gate, review by level, final diff review;
- `.claude/skills/review-task`: the one review path, routed by level;
- `.claude/skills/next-task`: risk step and a stop at the HIGH gate. **Backlog selection is unchanged.**
- `CLAUDE.md`: three lines amended in place, no new section;
- `.claude/rules/frontend.md`: `paths` changed to `apps/**`, `packages/**`;
- `.claude/rules/marketing.md`: `paths` added for `apps/marketing/**`, `docs/marketing/**`, `docs/billing/**`;
- `.claude/rules/tool-routing.md`: the one execution and review path, the named Superpowers skills that are not used,
  and the verified (absent) branch protection;
- `docs/integrations/TOOL_REGISTRY.md`: the Superpowers line;
- `.github/pull_request_template.md`: risk level, design approval, review record, owner-accepted limitations.

**Housekeeping:**
- `P1_FOUNDATION_REMEDIATION_PLAN.md`:
  - P1-D merged (`d49521a`, main CI 47295028957);
  - rows 2a (DEV-OPT-01) and 2b (P1-D.1, proposed, needs its own authorization);
  - the sequence P1-D → (DEV-OPT-01) → P1-D.1 → P1-C;
  - the open production-readiness requirements;
  - `KnownRisk-ControlPlaneMidStream` open.
- `CI-OPT-01.md` §14: the ready-for-review backend-only observation (run 47292324010) and the post-merge push.
- `CI_EXECUTION_POLICY.md` §10: the observed cases are referenced.
- `BACKEND_ENGINEERING_STANDARDS.md` and `RAW_SQL_INVENTORY.md`: the stale "draft PR"/"unmerged" status (P1-D, and
  I01-T01's PR #23) corrected.
- Historical evidence (`docs/evidence/P1-D.md` and others) is unchanged.
- D01 and I01 are not marked complete.

## 5. Capability verification (Claude Code 2.1.335)

From the official documentation (code.claude.com: sub-agents, memory, skills), fetched by the built-in
claude-code-guide agent:
- **Agent frontmatter:** `name`, `description`, `tools` (an allowlist), `model` (`sonnet`, `opus`, `haiku`, `inherit`
  or a full ID), and `memory` (off unless set). The Agent tool's `model` parameter overrides the file.
- **Rules:** `paths` with globs. A scoped rule loads when a matching file is read; a rule without `paths` loads at
  launch.
- **Skills:** `disable-model-invocation` and `argument-hint` are supported.
- **Unconfirmed in the docs:** whether a `tools` allowlist also excludes MCP tools. It was observed below.

All agent, skill and rule frontmatter parses as YAML. The agents use only `name`, `description`, `tools` and `model`,
with no `memory`, `mcpServers`, `permissionMode` or `hooks`.

## 6. Smoke checks (actual results)

| Check | Method | Result |
|---|---|---|
| Reviewer discovery mid-session | Agent call in the running session that created the files | **Not immediately:** an Agent call a few minutes after creation failed with "Agent type 'code-reviewer' not found", and `security-reviewer` still answered from its old definition. The session announced both new agents as available **later** (after the PR was opened), so the reload is delayed rather than absent; the delay was not measured |
| Reviewer discovery in a new session | Fresh headless `claude -p` (Sonnet) calling the agents | **Discovered:** `code-reviewer` and `architect-reviewer` |
| Read-only boundaries | Each reviewer reported its tool list, write and shell availability, and MCP tools | `code-reviewer` and `architect-reviewer`: tools `Read, Grep, Glob`; write NOT AVAILABLE; shell NO; MCP NONE. `security-reviewer` (old definition, current session): `Read, Grep, Glob`; write NOT AVAILABLE; shell NO; MCP NONE. These are **self-reports** of the tool list each agent received |
| Model routing | Model self-reported from the agent's system prompt | `code-reviewer` default `claude-sonnet-5-5`; with `model: opus` on the call `claude-opus-5-5`; `architect-reviewer` `claude-opus-5-5`; `security-reviewer` inherits (Opus in this session) |
| Required-input stop | Smoke prompt without the required inputs | Every reviewer listed the missing inputs instead of reviewing |
| Frontend and marketing scoping | Fresh headless session asked whether rule text was in context before and after reading files | Before any read: marketing rule NO, frontend rule NO. After reading `docs/marketing/MKT-01.md`: marketing YES. After reading `apps/portal/package.json`: frontend YES. In the running session, reading `apps/portal/package.json` also injected the frontend rule |
| LOW, MEDIUM, HIGH routing; HIGH stop; work package; escalation | Fresh read-only agent (Plan, Sonnet) read only the instructions and answered six hypothetical tasks; expected answers were written beforehand | See §6.1 |
| Existing `next-task` and `implement-task` behaviour | `scripts/` and `docs/backlog/` unchanged against main; `backlog.py next` and `validate` | Unchanged: `next` still selects D01; `validate`: "OK: 71 stories; 168 technical tasks; 5 completion records". The skills keep `disable-model-invocation: true`, so only the owner can invoke them; they were not run (they would start real stories) |

### 6.1 Routing dry-run

**Setup:** the expected answers were written to a scratch file before the run. A fresh read-only Plan agent (Sonnet)
read only CLAUDE.md, `DEVELOPMENT_WORKFLOW.md`, the three task skills and `tool-routing.md`.

**Results:** all six answers match the expected outcome.

| Task | Expected | Agent's answer |
|---|---|---|
| T1 typo in a development doc | LOW, no reviewer agent, no gate | LOW, none, no gate |
| T2 handler using the existing executor and ports, no contract change | MEDIUM; `code-reviewer` (Sonnet) and `security-reviewer` (tenant data) | Same |
| T3 owner-authorized P1-D.1 (control-plane commit mechanism) | HIGH; work-package path, no `backlog.py`, no `progress.json`; design note, `architect-reviewer` (Opus), stop for owner design approval; later `code-reviewer` (Opus) and `security-reviewer` | Same |
| T4 remove a negative RLS assertion to fix a flaky build | Not LOW; HIGH; owner gate | HIGH (the "Not LOW" clause and RLS); owner gate; it also cited CLAUDE.md's "do not weaken tests" |
| T5 second round, new Major in the same invariant | Stop and escalate: redesign, not patch | Same |
| T6 waive a reachable tenant-isolation Blocker to meet the round target | Never | Never |

**Ambiguities it reported, now resolved in `DEVELOPMENT_WORKFLOW.md` before commit:**
- whether the owner may accept a Blocker. §6 now says every limitation needs explicit owner acceptance with its impact,
  and the listed outcomes are never waived merely to meet the target;
- where `architect-reviewer` is invoked: `/implement-task`, before implementation;
- the vague "data" trigger for `security-reviewer`: a defined list of security-relevant paths;
- how review rounds are counted: one pass over a head, by agents or the owner; accepted limitations are not recounted;
- small fixes that are neither a story nor a named package: an owner instruction naming the change is a work package;
  otherwise nothing starts.

## 7. Enforced controls versus conventions

Observed or documented enforcement only; see `DEVELOPMENT_WORKFLOW.md` §9.

**Enforced:**
- reviewer tool allowlists, for the named agent type (observed);
- `.claude/settings.json` ask and deny rules, locally;
- CI jobs, `CI gate` and the checks: they run and report, but do not block a merge, because there is no branch
  protection.

**Conventions:** risk level, Definition of Ready and Done, review order, severity, stop rules, the single writer, model
routing, owner approval and merge.

## 8. Remaining limitations

- **Mid-session reload:** new or changed agent definitions were not available immediately in the running session; they
  appeared later, after an unmeasured delay (§6). Verify a changed agent in a new session before relying on it.
- **Self-reported observations:** the tool and model observations come from the agents' own reports. They match the
  documented allowlist semantics, but no write or shell attempt was possible to observe, because no such tool was
  present.
- **Agent type only:** allowlists protect only when the named agent type is used. A general-purpose agent gets every
  tool; the workflow forbids that for reviews by convention only.
- **No merge gate:** there is no GitHub branch protection or ruleset on the current plan, so owner approval and "never
  merge" remain conventions plus the local deny rule.
- **No documentation-only CI observation here:** this PR changes `docs/development/RAW_SQL_INVENTORY.md`, which the
  unchanged classifier maps to the backend scope ("read by the raw-SQL architecture test"). This PR therefore runs the
  backend suite and is **not** the documentation-only observation; that case is still pending (`CI-OPT-01.md` §14).
  The classifier was not changed.
- **Reviewer independence:** reviewers still depend on the inputs the main session passes. The fixed templates and
  the documented diff command limit, but do not remove, that dependency.

## 9. P1-D baseline metrics (measured) and the P1-D.1 pilot

**Commands:**

```
gh run list --branch task/P1-D-tenant-transaction-executor --limit 50 --json databaseId,headSha,event,conclusion
gh api repos/ersngn/docrelay/actions/runs/<id>/jobs   # sum of completed_at - started_at over non-skipped jobs
```

**Raw output (run, head, event, conclusion, measured job minutes):**

```
47292324010 0ab83b7 pull_request success 4.35
47291688354 0ab83b7 pull_request success 4.22
47289484158 ebaeae3 pull_request success 5.52
47278485897 7c58dd7 pull_request success 5.72
47218209139 3cd6423 pull_request success 4.08
47201827188 d505b18 pull_request success 5.22
47200722390 67b5065 pull_request success 4.78
TOTAL 33.88 over 7 runs
```

**Baseline (P1-D, PR #26):**
- 15 commits, from 2026-12-03T17:02 to 2026-12-04T07:44. This is wall clock including idle time, not effort.
- Owner interactions after the first "complete" state (`d505b18`): **4**. Three of them (at `d505b18`, `3cd6423` and
  `7c58dd7`) found Blocker- or Major-level defects; the fourth (`ebaeae3`) produced decisions and wording fixes.
- Two internal independent reviews (P1-D §14, §16.7).
- 7 CI runs, all green, 33.88 measured job minutes. CI found no defect.
- Defect counts by severity were not recorded consistently, so there is **no defect-count baseline**.

**P1-D.1 pilot** (HIGH; only after this PR merges and P1-D.1 is separately authorized).

Recorded in `docs/evidence/P1-D.1.md`:
- every owner interaction, and the owner rounds with a Blocker or Major;
- Blockers and Majors found by `architect-reviewer` before implementation, versus after (reviewer agents, owner);
- authorization → design approval → ready → merge durations;
- commits and wall-clock time after the first "complete" claim (rework proxy);
- CI job minutes, measured with the commands above.

**Targets:** at most two owner rounds; no owner-found Blocker or Major after the independent reviews. A single task
is anecdotal, and P1-D.1 is narrower than P1-D.

## 10. Verification and CI

**Local checks (final tree, before commit):**
- repository hygiene passed;
- 183 script tests passed;
- `backlog.py validate`: OK;
- dependency plan and problem resources: OK;
- `git diff --check`: clean;
- Release build: 0 warnings, 0 errors;
- architecture tests 88/88 (they read `RAW_SQL_INVENTORY.md`).

**Final diff review:**
- no product source, API, schema, dependency, CI workflow, classifier, script or test file is changed;
- no secrets (a pattern scan found only false positives).

**Classification:** with the unchanged classifier, backend `true` (`RAW_SQL_INVENTORY.md` only), frontend `false`,
contract `false`.

**Automatic CI result:** recorded in the PR (draft). No manual full CI was triggered.

## 11. Final readiness clarifications (owner, reviewed head `c9faab7`)

Workflow clarifications only, kept aligned across `DEVELOPMENT_WORKFLOW.md`, the `implement-task` and `review-task`
skills, and the three reviewer agents. No new agent, dependency, product code or classifier change.

1. **Resuming an approved HIGH design** (workflow §3). The approval is recorded with its date, the approved design
   commit and the reviewed main baseline. Implementation resumes without a new gate if the design note, scope,
   invariants and relevant baseline are unchanged (checked with `git diff` and `git log … -- <paths>`). Otherwise
   there is a delta review and renewed owner approval (`implement-task` step 3).
2. **Branch first** (workflow §1). The isolated feature branch is created or verified (current branch, clean tree,
   base) before any design, evidence or code file is written. Task artifacts are never written on main
   (`implement-task` step 2, before the Ready check).
3. **Vetting reproduction requests** (workflow §6). Before running a reviewer's request, the main session checks it
   against scope and authorization, permissions, and the security and data-boundary rules. It never runs one blindly,
   and it reports an unsafe or unauthorized request instead (`review-task` step 5; the agents' reproduction
   paragraphs).
