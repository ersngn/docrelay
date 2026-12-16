# TEST-STABILITY-01 — Inherited test stabilization (T_B23, path-allocation test)

- **Kind:** owner-authorized work package. Authorized by the owner directive "T02-T01 Closeout and Feature-First MVP
  Development" (2026-12-16), §3. Not a backlog item and not a plan change; it gets no `progress.json` entry. It
  implements the two proposals in `docs/evidence/T02-T01.md` §20.7, which is on the PR #70 branch, unmerged.
- **Base:** `main` `b0368ffa551465ed3f0f7cd124aaed2a9ca7d390` (PR #69 merge). Automatic push run 49106803505 `CI gate`
  succeeded on it. The manual baseline run 49550228299 failed on T_B23; the diagnosis is in T02-T01 §20.6.
- **Branch:** `task/TEST-STABILITY-01-inherited-test-stabilization`.
- **Risk: MEDIUM** (§2: test-infrastructure change). T_B23 guards SEC-BOOTSTRAP-01's resource-protection invariant, so
  `security-reviewer` runs as well as `code-reviewer`. No assertion is removed, loosened or skipped, and one is added.
- **Single writer:** T02-T01 (PR #70, draft, head `f9ba719`) is paused while this package is active (directive §3). It
  resumes after this PR is merged and automatic main CI is green.

## 1. Plan

**Scope** (test code only):
- `tests/DocRelay.IntegrationTests/Api/BodyLimit/BodyLimitKestrelHost.cs`;
- `tests/DocRelay.IntegrationTests/Api/BodyLimit/BodyLimitKit.cs` (`BodyRecorder`);
- `tests/DocRelay.IntegrationTests/Api/BodyLimit/BodyLimitKestrelTests.cs` (T_B23 only);
- `tests/DocRelay.UnitTests/Templates/RequirementFieldTrimCharacterizationTests.cs` (`RequirementFieldPathAllocationTests`
  only);
- this file.

**Acceptance criteria** (directive §3):

| # | Criterion |
|---|---|
| AC-1 | T_B23 records the server's actual connection-close event |
| AC-2 | T_B23 asserts that the oversized request's connection is closed |
| AC-3 | T_B23 waits for that event with a bounded wait before the follow-up request |
| AC-4 | Every existing T_B23 security assertion is kept (403, 0 bytes read by the application, a different connection for the follow-up) |
| AC-5 | No arbitrary sleeps, no retries, no increased test timeout, no skipped tests, no production middleware or server behaviour changes |
| AC-6 | The allocation test takes the minimum of five warmed measurements per prefix and keeps exact equality |
| AC-7 | The deterministic pooled-buffer interference reproduction is verified |
| AC-8 | The eager path-string negative control is still detected |
| AC-9 | §20.7 bounded verification: T_B23 diagnostic loop ≥ 1 000 iterations with and without CPU load, 0 failures; the T_B23 negative control (a host that drains and keeps the connection alive) fails on AC-2; independent review |
| AC-10 | The verification campaign runs once; a failure is reported, not investigated open-endedly or retried |

**Non-goals:**
- the missing `Connection: close` on SEC-BOOTSTRAP-01's 403 (production behaviour; recorded as deferred in T02-T01);
- other flaky or environment failures (for example the Playwright apt 403 in `BrowserCorsTests`);
- any other test-infrastructure improvement;
- PR #70.

**Test list:**
- T_B23 (4 routes);
- the `BodyLimitKestrelTests` class;
- `RequirementFieldPathAllocationTests`;
- the temporary verification diagnostics and mutations in §3 (never committed);
- the full backend suite through the automatic PR CI.

## 2. Changes

**T_B23.**
- The Kestrel test host installs a test-only connection middleware through
  `ConfigureKestrel(o => o.ConfigureEndpointDefaults(listen => listen.Use(...)))`. For each connection it registers on
  the transport's `ConnectionContext.ConnectionClosed` token and records the connection id in `BodyRecorder`.
  - That token fires once the transport has shut the socket down. This is later than the return of the HTTP connection
    loop, so the close has already been sent to the client.
  - The production host configures no Kestrel endpoint defaults (`grep` over `src/` and `tests/` finds none before this
    change), so the call replaces nothing.
- `BodyRecorder.ClosedWithinAsync(connectionId, bound)` waits for that record. It uses `Task.WhenAny` with a
  `Task.Delay` bound and is cancelled with the test; it does not sleep.
- T_B23 asserts `ClosedWithinAsync(large.Server.ConnectionId, 30 s)` before it sends the follow-up request. The existing
  assertions are unchanged.
  - The 30 s bound is new. It is not an increase of any existing timeout: the recorder's 60 s wait and the client's
    90 s are unchanged.
  - The connection id is `HttpContext.Connection.Id`, which the recorder already stores per request. The passing run in
    §3 shows it equals the transport's `ConnectionContext.ConnectionId`.

**Allocation test.** `Allocated` warms up once as before, then takes five measurements and returns the minimum. Every
measured parse must still succeed, and the assertion is still exact equality between the two prefixes.

No production file changed (`git diff --name-only b0368ff...HEAD -- src` is empty).

## 3. Verification (run once)

Implementation commit `954cb462dfdb343a660619510be2b7326c2f57bb` (tests only). SDK 10.0.405, macOS arm64 (8 cores),
Docker 29.3.1, Testcontainers PostgreSQL. The temporary diagnostics and mutations below were never committed. The
mutations were restored with `git checkout` after each run, and the working tree was clean afterwards. Raw outputs are
in the session scratchpad (`ts01/`).

**Result: the campaign FAILED on AC-9.** The T_B23 loop had 6 failures in 2 000 iterations (the criterion is 0). Per
directive §3 it was not re-run or investigated further.

| # | Check | Result |
|---|---|---|
| V-1 | `dotnet build` of both test projects | 0 warnings, 0 errors |
| V-2 | `BodyLimitKestrelTests` class (T_B23 × 4 routes and the rest of the class) | 168 / 168 passed |
| V-3 | `RequirementFieldPathAllocationTests` | 1 / 1 passed |
| V-4 | T_B23 loop, no load: the stabilized sequence (two small unread bodies, the 1 MB body, the bounded close wait, the follow-up), 1 000 iterations, fresh client each, routes rotating | **998 passed, 2 failed** |
| V-5 | the same, 16 busy threads | **996 passed, 4 failed** |
| V-6 | T_B23 negative control: Kestrel drains the oversized body and keeps the connection alive | **detected**: all 4 routes fail on the new assertion ("the server did not close the oversized request's connection … within 30 s", after 30.2–30.5 s), with 4 oversized bodies drained. Mutation: after the pipeline, the recorder lifts an unread oversized body's `MaxRequestBodySize`, so Kestrel drains it itself |
| V-7 | AC-7 reproduction on the former single measurement: another thread drains the shared 512-byte pool buffers before the measurement | fails with **expected 12 032, actual 11 496**, the exact CI values |
| V-8 | AC-7 on the new minimum of five, with the same drain before measurement 3 of prefix `"f"` | passes. Prefix `"f"` measured 11 496, 11 496, **12 032**, 11 496, 11 496; the 190-character prefix 11 496 five times |
| V-9 | AC-8: the codec builds an eager path string (`new ProblemPath(pathPrefix, index).Of("label")`) per field in the success path | **detected**: fails with expected 11 656, actual 13 160 |

**V-4 and V-5 in detail.**
- Every failure is the same kind: one of the iteration's four requests never reached the server, so the recorder's
  60 s wait timed out. The diagnostic did not record which request it was. Per directive §3 that was not re-run to
  find out.
- No failure was a false pass. No iteration found the follow-up on the oversized request's connection, saw the close
  wait time out, or saw a status or bytes-read deviation. The server-side invariant (403, 0 bytes read by the
  application) held in all 2 000 iterations.
- What the client saw for the oversized request: a complete 403 in 271 (no load) and 676 (load) iterations, and a
  transport error while still uploading in the rest.
- For comparison, the unchanged test on the baseline (T02-T01 §20.6) failed 5 in 200 without load and 3 in 200 under
  load. The change lowers the observed rate from 1.5–2.5 % to 0.2–0.4 % per run of the sequence. It does not remove the
  race.
- Probable cause, consistent with both reviewers' findings (§4), but not verified here: Kestrel's
  `ConnectionContext.ConnectionClosed` fires when the server's receive loop ends. That need not be after the FIN has
  reached the client, so a client can still reuse the pooled connection after the event.

**Harness defects in my own verification tooling.** These produced no results and are not counted as runs:
- the first loop attempt did not compile (my diagnostic violated analyzer xUnit1051);
- the first allocation-control attempt passed an option the test platform rejects, so 0 tests ran (exit code 5);
- mutation V-8 twice failed to build because of a string literal in my control script. The stale binary that then ran
  was discarded; V-8 counts only from a build with exit code 0;
- the first V-6 mutation drained the body by hand (`CopyToAsync`) and hung after the first oversized request. It was
  stopped, the file restored, and replaced by V-6 as recorded.

**Acceptance criteria:**

| AC | Status |
|---|---|
| AC-1 | met in substance. The recorded event is the server transport's observation that the connection closed; it does not attribute who closed it (security review Minor-1) |
| AC-2, AC-3, AC-4, AC-6 | met (§2; both reviews) |
| AC-5 | met. No sleep, retry, timeout increase or skip; no file under `src/` changed |
| AC-7 | met (V-7, V-8) |
| AC-8 | met (V-9) |
| AC-9 | **not met**: 6 / 2 000 loop failures. The negative control is detected (V-6). Independent review: done |
| AC-10 | met. One campaign; the failure is reported and nothing was re-run |

## 4. Reviews

Both reviews ran on the immutable head `954cb46`, in a clean detached checkout, with the diff file
`TEST-STABILITY-01-954cb46.diff`. Neither reviewer ran anything.

**`code-reviewer` (Sonnet): no Blocker or Major.**
- Minor: the server's close event does not prove the client has seen the FIN, so the flake is narrowed, not provably
  eliminated. V-4 and V-5 confirm this.
- Minor: `ClosedWithinAsync` never cancels its delay timer. Optional to fix.
- Nit: nothing enforces the comment that the host replaces no production endpoint defaults.

**`security-reviewer` (session model): no Blocker or Major.**
- Minor-1: `ConnectionClosed` fires when the receive loop ends, whoever closes. The comments and AC-1 claim more than
  that.
- Minor-2: `ConfigureEndpointDefaults` replaces any earlier defaults instead of chaining them. It suggests `Listen(...)`
  or a guard test.
- Minor-3: the AC-7 to AC-10 evidence was not in the revision it reviewed (this section is it). The SEC-BOOTSTRAP-01
  NC1 and NC7 rows that list T_B23 now describe the old test.
- Minor-4: the same residual race as the code review's first Minor.
- Nits: a cancelled run reports a misleading "did not close"; `_closed` grows per connection; the minimum of five
  lowers but does not remove the allocation flake.

**Reproduction requests:**
- Run: the code review's 1–4 and the security review's R3 and R5 (first two items) are V-4 to V-9.
- Not run:
  - R1 and R2 (re-running SEC-BOOTSTRAP-01's NC1 and NC7 against T_B23);
  - R4 (attributing the close through Debug logs);
  - R5's third item (a drain before all five measurements, expected to fail).

  They go beyond the §20.7 campaign the owner authorized, and the campaign had already failed. They are listed for the
  owner.

The Minors were not fixed: AC-9 failed, so the approach itself needs the owner's decision first (§7).

## 5. CI

Not run. The branch was not pushed and no PR was opened, because the verification campaign failed AC-9 (§3, §7).

## 6. Owner directive record (2026-12-16)

The directive is recorded here because this is the first package it authorizes. Its T02-T01 decisions (§1, §2, §4) are
recorded in `docs/evidence/T02-T01.md` on the PR #70 branch when T02-T01 resumes. Summary:
- **§1 calibration decisions:**
  - Option 2 is approved as the development configuration, with a 1.5 GiB (1 536 MiB) API reference container.
  - The values: M 480 MiB; write k 10; read k 5; c 1 MiB; R_max and R_top 80 MiB; P_cap/P_u/W_cap/U_cap 96/96/192/192
    MiB; S_max 11 534 336 bytes; statement timeout 15 s; T_pre_max 120 s; T_resp_max 300 s. All other settings are
    unchanged.
  - Committing these development defaults is authorized within T02-T01. The ~12 s pre-header margin is accepted for
    development. The calibration campaign is closed.
- **§2:** a list of deferred production-readiness findings to record in T02-T01. The Npgsql timeout mapping is not
  changed.
- **§3:** this package.
- **§4:** completing PR #70 after this package merges.
- **§5–§7:** the feature-first engineering policy, the delivery sequence (T02-T01 closeout → T02-T02 → T02-T03 → T02
  completion → T03 → W02 → D01-T04) and the reporting format.
- No deployment, merge, completion-record fabrication or human-gate closure is authorized.

**Proposed minimum canonical workflow update** (directive §7). This is not made here; it needs the owner's approval as
a separate documentation change. Add a short section to `docs/development/DEVELOPMENT_WORKFLOW.md`, "Delivery
priorities", that states:
- the priority order of directive §5 (working functionality, acceptance criteria, security and tenant isolation, data
  integrity and truthful outcomes, contract compatibility, required tests and CI, maintainability, optional performance);
- that unsolicited foundation remediation, redesigns, broad refactoring, benchmark or stress campaigns, extra mutation
  campaigns beyond mandatory invariant checks, and speculative scale work are not started without an owner instruction;
- that a performance finding interrupts a task only when it violates an applicable mandatory requirement or creates a
  material risk;
- that non-blocking Minor and Nit findings are deferred with a traceable record.

The existing §2 risk table, §6 merge criteria and §7 stop rules already cover the rest of directive §5.

## 7. Owner decision required (stop point)

AC-9 failed, so the package stops here, unpushed: nothing was pushed and no PR was opened. Commit `954cb46` and this
evidence stay local on the branch. PR #70 remains paused.

**Allocation test.** It met every criterion (V-3, V-7 to V-9). It could go forward alone if the owner wants it
separated.

**T_B23 options:**
1. **(Recommended) A client-side wait, test-only.**
   - Keep the server close assertion. In addition, the test client captures its socket through
     `SocketsHttpHandler.ConnectCallback`.
   - Before the follow-up, it waits with `Socket.Poll(bound, SelectRead)` until the client's own socket has received
     the server's FIN. That is a kernel event wait, not a sleep. A socket the client already discarded counts as
     closed.
   - After that, the pool's reuse check sees EOF synchronously and cannot reuse the connection, which removes the race
     rather than narrowing it.
   - It deviates from §20.7, so it needs authorization. The same campaign would then run once: ≥ 1 000 iterations with
     and without load, the drain negative control, and a review.
2. **Production change (out of this package's scope).** Send `Connection: close` on a response after which the server
   will close an unread oversized body's connection. That fixes every keep-alive client, but it changes SEC-BOOTSTRAP-01
   behaviour and needs its own authorized package.
3. **Accept as is.** The change lowers the local rate (V-4, V-5), but CI runners failed T_B23 much more often (3 of 4
   routes in run 49622067061), so automatic CI would probably stay intermittently red.
