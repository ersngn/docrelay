# G01-T04: Secret scan hygiene and false-positive management

**Registration (owner, 2026-12-10).**
- **Backlog:** `G01-T04` (`docs/backlog/dependency_amendments.csv`, `new_item`, parent G01).
- **Type:** security hardening.
- **Severity:** Minor.
- **Priority:** development Low; production release Medium.
- **Owner:** the G01 release hardening track.
- **Completion:** before production release.
- **Status:** approved and registered; implementation not started.

This record contains no credential or test-token values. Findings are identified only by their Gitleaks fingerprint
(`commit:file:rule:line`), their origin and their classification.

## 1. Owner security dispositions (2026-12-10)

These are dispositions of individual findings. They are **not** authorization to suppress, allowlist or weaken any scanner
rule. Scanner hygiene changes, if any, belong to this task and need their own review.

### 1.1 Five findings inherited from `main` (accepted as non-credential false positives)

They were found with Gitleaks 8.30.1 (rule `generic-api-key`) on `main` `a6a117f`, in a whole-tree scan and in a history
scan restricted to the three files. The W01 branch changes none of these files.

| # | Fingerprint (origin commit : file : rule : line) | Line at `a6a117f` | Origin | Classification | Owner disposition |
|---|---|---|---|---|---|
| 1 | `a5f028f149ece3ef7d3673943bad64c0c383645c:src/Modules/Identity/DocRelay.Identity.Infrastructure/Persistence/Migrations/20261202201055_IdentityAccounts.cs:generic-api-key:154` | 154 | I01-T01 (`a5f028f`) | SHA-256 content pin of a frozen migration SQL script (64 hex characters, a public content hash) | accepted, false positive |
| 2 | `a5f028f149ece3ef7d3673943bad64c0c383645c:src/Modules/Identity/DocRelay.Identity.Infrastructure/Persistence/Migrations/20261202201055_IdentityAccounts.cs:generic-api-key:168` | 168 | I01-T01 (`a5f028f`) | SHA-256 content pin of a frozen migration SQL script | accepted, false positive |
| 3 | `f804dd26244dc0fa524ab7e5e19a4245300d0223:tests/DocRelay.UnitTests/Identity/VerificationTokenFormatTests.cs:generic-api-key:17` | 17 | I01-T01 (`f804dd2`) | known-answer verification token, derived from the test's fixed key bytes 0..31; verifies against nothing outside the test | accepted, false positive |
| 4 | `f804dd26244dc0fa524ab7e5e19a4245300d0223:tests/DocRelay.UnitTests/Identity/VerificationTokenFormatTests.cs:generic-api-key:19` | 19 | I01-T01 (`f804dd2`) | known-answer digest of the same fixed test key | accepted, false positive |
| 5 | `364bd8dec670aadcad2c56ddd5660ace679295c3:tests/DocRelay.IntegrationTests/Messaging/TenantOwnershipTests.cs:generic-api-key:159` | 161 | P1-D.2 (`364bd8d`) | fixed 32-hex test value written to the transaction-ownership setting inside a test transaction; not an authentication value | accepted, false positive |

### 1.2 Four historical findings of the W01 branch (accepted)

They are recorded in full in `docs/evidence/W01.md` §16.9 (PR #41) and ADR-015 A9.8. They are repeated here so the
disposition is durable on `main` before PR #41 merges. All four are in W01 branch history only, and none is present at the
W01 head `46464e79e5b4f6008d96b31fa985360aba54683c`.

| Fingerprint | Classification |
|---|---|
| `fa42de0fdf19089b7e2a4b1246170cf0cfd27e31:apps/portal/test/workspaces.test.ts:generic-api-key:16` | synthetic portal idempotency test value |
| `54d2603ef35ed6f0d8c5e22ac1c3a404faa815d3:tests/DocRelay.IntegrationTests/Workspaces/WorkspaceDatabaseSecurityTests.cs:generic-api-key:304` | synthetic database reservation test value |
| `39511d44ecb28a136777f42e5f5c8a108361e76c:src/Modules/Workspaces/DocRelay.Workspaces.Infrastructure/Persistence/Migrations/20261209170844_WorkspaceOnboarding.cs:generic-api-key:150` | SHA-256 content pin of a frozen migration script |
| `e0aa4e8700e0fe2d6f10d28eabf2b7ff59b0c224:tests/DocRelay.IntegrationTests/Workspaces/WorkspaceRedactionTests.cs:generic-api-key:23` | synthetic D-16 sentinel idempotency key, used only in that test |

### 1.3 Two historical findings of the C01-T01 branch (accepted, owner decision C, 2026-12-10)

These were found with Gitleaks 8.30.1 (rule `generic-api-key`) in the history scan `e6ddbca..HEAD` of
`task/C01-T01-contact-aggregate` (PR #47). Full record: `docs/evidence/C01.md` §16.5.
- Both exist only in branch history. Commit `5707974` renamed them away, so they appear nowhere at the C01 head, and a
  whole-tree scan of that head reports only the five findings in §1.1.
- **Provenance:** both values were verified locally without reproducing them. Each is a hand-written token of letters,
  digits and hyphens (23 and 25 characters), not hex or base64 shaped, and introduced only in `5a3aff3`.
- **Use:** each was the `Idempotency-Key` of synthetic requests to the in-process test host, and a redaction sentinel
  asserted absent from logs.
- **No credential capability:** an idempotency key is a client-chosen request identifier, scoped after authorization to
  the workspace, the actor, the operation and the key. It authenticates nothing; authentication is the session cookie
  plus CSRF.

| Fingerprint | Classification | Owner disposition |
|---|---|---|
| `5a3aff3577f494e5c48f7d69cf13ac24492eca1c:tests/DocRelay.UnitTests/Contacts/ContactLifecycleTests.cs:generic-api-key:123` | synthetic idempotency-key and redaction sentinel in a unit test; not derived from any secret | accepted, false positive |
| `5a3aff3577f494e5c48f7d69cf13ac24492eca1c:tests/DocRelay.IntegrationTests/Contacts/ContactRedactionTests.cs:generic-api-key:25` | synthetic idempotency-key and redaction sentinel in an integration test; not derived from any secret | accepted, false positive |

They are additional inputs to this task: the history-scan disposition list (§2, acceptance) must carry them. No history
rewrite, allowlist or rule change was made for them.

### 1.4 One historical finding of the C01-T02 branch (accepted, owner decision C, 2026-12-10)

| Fingerprint | Classification | Disposition |
|---|---|---|
| `af068eb12e0b94628d1954800662e98368a9fe23:apps/portal/test/contacts.test.ts:generic-api-key:19` | a hand-written synthetic Idempotency-Key test vector (`c01t02-` and counting digits) in a portal unit test; not derived from any secret; an idempotency key is no credential | accepted, false positive (owner, 2026-12-10, at the PR #50 approval) |

It was renamed forward to `SAMPLE_OPERATION` in the same branch, so the tree scans clean. No history rewrite, allowlist
or rule change. Full record: `docs/evidence/C01-T02.md` §13 and §15. The C01-T03 branch adds no finding (C01-T03.md §8).

## 2. Scope of G01-T04 (not started)

1. **Re-verify each finding of §1.1 at implementation time,** without printing values:
   - `git log -S` over all refs shows each value only in its origin file; it never appears in configuration, environment
     files, CI or any non-test path;
   - for the migration pins, recompute the SHA-256 of the pinned script and compare;
   - for the token vectors, recompute them from the fixed test key;
   - for the transaction value, confirm it is used only inside the test transaction.
2. **Choose a reviewed hygiene measure**, one of:
   - rename identifiers so the generic rule no longer matches test vectors (the approach W01 used);
   - an exact-fingerprint exception file, if the owner approves it. Fingerprints only: no path-wide, rule-wide or regex
     allowlist, and no rule weakening.
3. **Decide whether secret scanning becomes a CI step.** Today it is a local evidence step, and CI's secret guard is
   `scripts/check_repo_hygiene.py`. This needs its own design and a pinned, checksum-verified tool, following the oasdiff
   precedent.
4. **Acceptance:**
   - a whole-tree scan of the release candidate reports no undisposed finding;
   - the history scan's findings each have a recorded disposition;
   - a real credential, if one is ever found, is a security blocker: stop, rotate, report. It is never accepted as a
     false positive.

## 2a. Proposed related check: source integrity, bidi and invisible characters (recorded 2026-12-10; not authorized)

This is a follow-up recorded under this task's governance by the owner's C01-T02 directive (§17). It is **not
implemented**: it needs its own authorization, design and review. It is noted here because the C01-T01 review found
literal bidi controls in two test files (a Trojan-Source pattern, CVE-2021-42574). C01-T02 then found that a tool turned
`\uXXXX` escapes into literal characters. Both were fixed by hand and checked with an ad hoc scan.

- **Goal:** reject a dangerous literal invisible character in source, without rejecting Unicode in general.
- **Would be flagged:** literal bidi embedding, override and isolate controls (U+202A–U+202E, U+2066–U+2069) and the
  other invisible format characters (Cf, for example U+200B, U+FEFF) in `src/`, `tests/`, `apps/`, `packages/` and
  `scripts/` sources.
- **Would not be flagged:**
  - escaped test vectors (`\u202E`, `\u{E0041}`, `String.fromCodePoint(0x202E)`);
  - ordinary Turkish and international text in source and localization catalogs (letters, combining marks, CJK,
    Arabic, Hebrew);
  - binary and generated files.
- **Open design points:**
  - whether ZWJ and ZWNJ in localization catalogs need an explicit, reviewed exception list (none exists today);
  - where it runs: a `check_repo_hygiene.py` rule with its own unit tests is the precedent;
  - how existing history is treated (report only; no rewrite).
- **Constraints:** no blanket Unicode rejection, no change to unrelated CI jobs, and the same no-weakening rules as
  §3.

## 3. Constraints
- No Git history rewrite.
- No broad allowlist.
- No disabled or weakened detection rule.
- No change to unrelated application code.
- No credential or token value in any record.
