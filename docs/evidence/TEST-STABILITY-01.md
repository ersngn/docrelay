# TEST-STABILITY-01 — Inherited test stabilization (T_B23, path-allocation test)

- **Kind:** owner-authorized work package, not a backlog item. It gets no `progress.json` entry.
  - Authorized by "T02-T01 Closeout and Feature-First MVP Development" (2026-12-16) §3.
  - Revised by "TEST-STABILITY-01 Final Closeout" (2026-12-16) §1.
  - It implements the proposals in `docs/evidence/T02-T01.md` §20.6–§20.7, which are on the PR #70 branch.
- **Base:** `main` `b0368ffa551465ed3f0f7cd124aaed2a9ca7d390` (PR #69 merge). Automatic push run 49106803505 `CI gate`
  succeeded on it. The manual baseline run 49550228299 failed on T_B23; the diagnosis is in T02-T01 §20.6.
- **Branch:** `task/TEST-STABILITY-01-inherited-test-stabilization`.
- **Risk: MEDIUM** (test-infrastructure change). T_B23 guards SEC-BOOTSTRAP-01's resource-protection invariant, so
  `security-reviewer` runs as well as `code-reviewer`.
- **Single writer:** T02-T01 (PR #70, draft, head `f9ba719`) is paused while this package is active. It resumes after
  this PR is merged and automatic main CI is green.

## 1. Scope and acceptance criteria

**Scope** (test code only; no file under `src/` changes):
- `tests/DocRelay.IntegrationTests/Api/BodyLimit/BodyLimitKestrelHost.cs`;
- `tests/DocRelay.IntegrationTests/Api/BodyLimit/BodyLimitKit.cs` (`BodyRecorder`, connection observation);
- `tests/DocRelay.IntegrationTests/Api/BodyLimit/BodyLimitKestrelTests.cs` (T_B23 only);
- `tests/DocRelay.UnitTests/Templates/RequirementFieldTrimCharacterizationTests.cs`
  (`RequirementFieldPathAllocationTests` only);
- this file.

**T_B23** (final closeout directive §1):

| # | Criterion |
|---|---|
| R-1 | Separate the server connection-close check deterministically from client connection-pool reuse (no `Socket.Poll` synchronization) |
| R-2 | Keep the small-body same-connection reuse control |
| R-3 | Keep the oversized request's server-side 403 and 0 application bytes read |
| R-4 | Keep the explicit server connection-close assertion |
| R-5 | The close is attributable to the server, not to the client's disposal |
| R-6 | After the server close, the follow-up goes through a fresh, independent connection pool |
| R-7 | Keep the follow-up request and the different-connection assertion |
| R-8 | Document that this verifies the server's close and subsequent availability, not the original pool's eviction timing |
| R-9 | No production change, arbitrary sleep, automatic retry, increased timeout, skipped test or weakened security assertion |
| R-10 | One campaign: 1 000 iterations without and 1 000 with CPU load, with zero lost requests and the failed request recorded; the server-drain negative control; SEC-BOOTSTRAP-01 NC1 and NC7 targeted at T_B23; an independent review of the final delta. A failure stops the package |

**Allocation test** (first directive §3; unchanged since the first round, and its campaign is not repeated):

| # | Criterion |
|---|---|
| A-1 | Minimum of five warmed measurements per prefix; exact equality kept |
| A-2 | The deterministic pooled-buffer interference reproduction is verified |
| A-3 | The eager path-string negative control is still detected |

**Non-goals:** these stay deferred, with their existing obligations open:
- the production `Connection: close` on SEC-BOOTSTRAP-01's 403;
- the Npgsql client timeout mapping;
- GC or memory work;
- test-infrastructure redesign;
- further calibration;
- the `BrowserCorsTests` environment failures;
- PR #70.

## 2. Changes (final head; T_B23 revision commit `67b99ff`)

**T_B23 — what it verifies.** T_B23 checks that the server closes the oversized request's connection and then still
serves new connections. It deliberately does not check when the original client's pool evicts the closed connection.

The 403 carries no `Connection: close` (deferred production behaviour). A keep-alive client can therefore reuse the
connection before it has seen the close and lose that request. That race made the previous test flaky: about 2.5 % per
sequence locally, and 3 of 4 routes in CI run 49622067061.

**T_B23 — the sequence:**
1. Two small unread bodies on one client must share a connection (the reuse control, unchanged).
2. The 1 MB body: server status 403 and 0 bytes read by the application (unchanged; now asserted first).
3. A bounded wait of 30 s for the server-side close record of that connection.
   - It asserts that the connection closed ("did not close … within 30 s" otherwise).
   - It asserts that the server initiated the close ("ended by the client, not closed by the server" otherwise).
   - The first client is not disposed until the test ends.
4. A follow-up request through a new client (`_host.ClientAsync()` creates its own `SocketsHttpHandler`, so its own pool).
   - Server status 403 (an added assertion).
   - A different connection from the oversized request (kept for continuity; with a fresh pool it no longer carries the
     invariant, which the close assertions now carry).

**Close recording and attribution** (test host only):
- A Kestrel connection middleware is installed with `ConfigureEndpointDefaults`. The production host configures no
  endpoint defaults, so it replaces nothing.
- It wraps each connection's transport input in `ClientEndObservingReader`. That reader notes whether the server ever
  observed the client's end of the connection: a completed read (FIN) or a `ConnectionResetException` (reset).
- When the server's HTTP processing of the connection ends, the middleware fixes `serverInitiated` = "no client end
  observed". When the transport's `ConnectionClosed` fires, it records the close with that flag in `BodyRecorder`.
- `ClosedWithinAsync` waits with `Task.WaitAsync(bound, Ct)`. It returns null on timeout and cancels its timer.

**Allocation test** (commit `954cb46`, unchanged since): `Allocated` warms up once, takes five measurements and returns
the minimum. Every parse must still succeed, and the two prefixes must still be exactly equal.

## 3. Verification of the final revision (one campaign, head `67b99ff`)

Environment: SDK 10.0.405, macOS arm64 (8 cores), Docker 29.3.1, Testcontainers PostgreSQL.
- Temporary diagnostics and mutations were never committed.
- Each mutation was built fresh, with exit code 0 checked, and then restored with `git checkout`. Afterwards there were
  no tracked changes.
- Raw outputs are in the session scratchpad (`ts01/tb23-loop-rev2.jsonl`, `ts01/tb23-controls-rev2.txt`).

**Result: every criterion passed.**

| # | Check | Result |
|---|---|---|
| F-1 | Build of both test projects | 0 warnings, 0 errors |
| F-2 | `DocRelay.IntegrationTests.Api.BodyLimit` (210 tests, including T_B23 × 4 routes) | 210 / 210 passed |
| F-3 | `RequirementFieldPathAllocationTests` | 1 / 1 passed |
| F-4 | Loop, no load: the revised T_B23 sequence 1 000 times, fresh clients, routes rotating; each failure recorded by stage | **1 000 / 1 000 passed**: 0 lost requests, 0 "not server-initiated", 0 close timeouts (122 s) |
| F-5 | The same, 16 busy threads | **1 000 / 1 000 passed**, 0 failures of any kind (957 s) |
| F-6 | Server-drain negative control: the recorder lifts an unread oversized body's limit, so Kestrel drains it and keeps the connection alive | detected: 4 / 4 routes fail with "did not close … within 30 s" |
| F-7 | SEC-BOOTSTRAP-01 NC1, once per route: that route's `WithRequestBodyLimit` marker removed | detected: only that route fails, on "did not close … within 30 s" (register, verify, resend, session); the other 3 pass each time |
| F-8 | SEC-BOOTSTRAP-01 NC7: a middleware after routing and before CSRF buffers the body | detected: 4 / 4 routes fail on the large request's status (expected 403, actual 413) |
| F-9 | Attribution control (both reviews' request): the F-6 drain, plus the test disposes the first client before the close wait | detected: 4 / 4 routes fail with "ended by the client, not closed by the server" |

- **What the client saw for the oversized request in F-4 and F-5:** a complete 403 in 125 and 691 iterations, and a
  transport error while still uploading in 875 and 309. Both paths passed every time.
- **`dotnet format whitespace --verify-no-changes`** on the changed files reports three whitespace issues on lines
  outside this change (`BodyLimitKestrelTests.cs:596` and `BodyLimitKit.cs:111`, from SEC-BOOTSTRAP-01 commit `26fe229`).
  They were left untouched. CI does not run `dotnet format`.

**Allocation test (first round, on `954cb46`; the implementation is unchanged, so these are not repeated):**
- **A-2, the reproduction:** another thread drains the shared 512-byte pool buffers before the former single
  measurement. It fails with 12 032 vs 11 496, the exact CI values.
- **A-2, the new test under the same interference:** with the drain before one of the five measurements it passes.
  Prefix `"f"` measured 11 496, 11 496, 12 032, 11 496, 11 496, and the long prefix 11 496 five times.
- **A-3:** an eager path string in the codec's success path is detected (11 656 vs 13 160).

**Acceptance criteria:**

| # | Status | Evidence |
|---|---|---|
| R-1 | met | §2; F-4, F-5 |
| R-2, R-3, R-4 | met | §2; F-2; F-6 – F-8 |
| R-5 | met | F-9 shows the attribution check fails when the client ends the connection; F-4 and F-5 never attributed a close to the client |
| R-6, R-7 | met | §2; F-2 |
| R-8 | met | `BodyLimitKestrelTests.cs` comment at the follow-up; §2 |
| R-9 | met | no `src/` change (`git diff --name-only b0368ff...HEAD -- src` is empty); no sleep, retry or skip; the recorder's 60 s and the client's 90 s are unchanged; the 30 s close bound is new |
| R-10 | met | F-4 – F-9; §4 |
| A-1, A-2, A-3 | met | first round (above) |

## 4. Reviews

**Final delta** (`954cb46..67b99ff`, plus the full test diff from `main`): reviewed on the immutable head `67b99ff` in a
clean detached checkout. Neither reviewer ran anything.

**`code-reviewer`:**
- **Major, conditional on the loop:** the attribution could report a false "ended by the client" if the client's reaction
  reached the server before its HTTP processing ended. **Cleared by F-4 and F-5:** 0 of 2 000.
- **Minor:** the attribution means "no client end observed before the server's processing ended". That is the
  definition used in §2. Its negative control was requested and is F-9.
- **Minor:** a server abort that completes the input could be counted as a client end. That would produce a false
  failure, never a false pass, and it did not occur in F-4 and F-5.
- **Minor:** the evidence was stale. This file is the fix.
- **Nits:** the different-connection assertion is near-tautological (noted in §2); `_closed` grows per connection.

**`security-reviewer`:** no Blocker or Major.
- **Minor-1:** the attribution branch needed a negative control (F-9).
- **Minor-2:** stale evidence (this file).
- **Minor-3:** SEC-BOOTSTRAP-01's T-B23, NC1 and NC7 rows describe the old test. Deferred: that record is not edited
  here. The revised T-B23 and its NC1 and NC7 results are recorded in §2 and in F-7 and F-8.
- **Nits:**
  - the different-connection assertion is near-tautological;
  - `ConfigureEndpointDefaults` replaces rather than chains (none exist in `src/`);
  - `_closed` grows per connection.
- **Pre-existing gap, for tracking:** neither the old nor the revised T_B23 detects a server that drains the whole body
  and then closes. Kestrel's own drain bypasses the application byte counter. Not a regression. A fix needs separate
  authorization.

**Reproduction requests:** all were run (F-4 to F-9).

**First round (`954cb46`):** neither review found a Blocker or Major. Both identified the residual client-pool race that
the first campaign then measured (§5).

**Deferred non-blocking items** (Minor and Nit, no code change):
- the SEC-BOOTSTRAP-01 evidence note (Minor-3);
- `ConfigureEndpointDefaults` chaining;
- the growth of `_closed`;
- the near-tautological different-connection assertion;
- the pre-existing drain-then-close gap.

## 5. History: first revision (`954cb46`) and its failed campaign

The first design waited for the server's close event and then reused the original client.
- **Loop:** 998 / 1 000 passed with no load and 996 / 1 000 with load. Each failure was a request that never reached the
  server. The race was narrowed (baseline: 5 / 200 and 3 / 200) but not removed, so the package stopped and was
  reported.
- **What held:** the drain negative control was detected, and the allocation criteria passed.
- **Not counted as runs:** harness defects in my verification tooling. They were a diagnostic compile error, an
  unsupported test-platform option, a control that failed to build twice, and a hand-written drain control that hung.
  None produced a result.
- **Owner's response:** the revision in §2.

## 6. CI

The automatic change-aware PR run on the head commit is the gate; its result is reported in the PR description (recording it here would need another commit and another run). No manual run is needed: the change is backend tests and documentation only.

## 7. Owner directives recorded (2026-12-16)

**"T02-T01 Closeout and Feature-First MVP Development".** Its T02-T01 decisions are recorded in
`docs/evidence/T02-T01.md` when T02-T01 resumes.
- **§1:** Option 2 is approved as the development configuration, with a 1.5 GiB (1 536 MiB) API reference container.
  - Values: M 480 MiB; write k 10; read k 5; c 1 MiB; R_max and R_top 80 MiB; P_cap/P_u/W_cap/U_cap 96/96/192/192 MiB;
    S_max 11 534 336 bytes; statement timeout 15 s; T_pre_max 120 s; T_resp_max 300 s. Everything else is unchanged.
  - Committing these development defaults is authorized within T02-T01.
  - The ~12 s pre-header margin is accepted for development.
  - Calibration is closed.
- **§2:** deferred production-readiness findings to record in T02-T01. The Npgsql timeout mapping is unchanged.
- **§3:** this package.
- **§4:** completing PR #70 after it.
- **§5–§7:** the feature-first policy, the delivery sequence and the reporting format.

**"TEST-STABILITY-01 Final Closeout":**
- the T_B23 revision (§1–§3 here);
- the allocation test kept unchanged, with no separate PR;
- the deferred items listed in §1 non-goals;
- the Delivery Priorities proposal kept in the evidence only;
- submission for owner merge approval, without merge.
- The delivery sequence is T02-T01 → T02-T02 → T02-T03 → T02 completion → T03.

**Proposed Delivery Priorities section** (not applied; a separate documentation change would need the owner's
approval). Add to `docs/development/DEVELOPMENT_WORKFLOW.md`:
- the priority order of the feature-first directive §5;
- no unsolicited foundation, redesign, refactoring, benchmark, stress, extra mutation or speculative-scale work without
  an owner instruction;
- a performance finding interrupts a task only when it violates an applicable mandatory requirement or creates a
  material risk;
- non-blocking Minor and Nit findings are deferred with a traceable record.
