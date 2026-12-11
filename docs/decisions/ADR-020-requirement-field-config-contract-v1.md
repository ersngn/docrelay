# ADR-020: Requirement field configuration — version 1 contract clarifications

- **Status:** **Accepted** by the owner on 2026-12-11.
- **Acceptance record:** the owner accepted C-1 to C-9 individually with no fallback selected, confirmed the C-6 step-5
  order (canonical length, then required/whitespace-only, then member rules), set the C-9 budget at exactly
  16 777 216 bytes and authorized the transport-restriction clarification in C-9; reviewed design commit `e3661a7`
  (T01 evidence §18).
- **Story:** T01 "Universal requirement config" (FR-014). Binding for every consumer of the requirement-field
  configuration: T02, T03, K01, K03, K05, A03, D02, R01, R02, R03 (T01 evidence §12).
- **Identifier:** ADR-019 is reserved for the OD-6 module-cycle decision (`dependency_amendments.csv` `GATE-OD6`);
  ADR-020 was verified unused in `docs/`, `scripts/`, `.claude/` and `CLAUDE.md`.
- **Owner decisions recorded in this text:** MA-1 option A (2026-12-11): both the received text and the canonical text
  must satisfy the contract's length limits. No fallback was selected; the fallback sections below are kept as the
  record of the alternatives considered.
- **Amends (on acceptance):** no OpenAPI schema keyword. The accepted clarifications are recorded in
  `API_Specification.md` §2 and in the `description` texts of the affected `openapi.yaml` schemas. C-9 additionally
  adds a documented `413` response (`PAYLOAD_TOO_LARGE`) to `createTemplate`, `replaceTemplateFields` and
  `replaceDraftRequirements` in `openapi.yaml`, adds `PAYLOAD_TOO_LARGE` to their "Errors:" lines in
  `API_Specification.md` (:727, :790, :864) and to their Errors column in `docs/api/endpoint_catalog.csv` (rows 66, 73,
  81). `error_catalog.json` already defines `PAYLOAD_TOO_LARGE` (413) and needs no change. An added response is not a
  breaking change under `oasdiff`; this was not run locally (no `oasdiff` binary) and is verified by the CI
  `oasdiff` job on the PR that adds it.

## Context

`openapi.yaml` defines `FieldInput` (a `oneOf` of six field schemas discriminated by `type`) and six config schemas
with `schemaVersion: const 1`. `API_Specification.md` §2 requires strict and semantic validation (unknown properties
rejected, null only when allowed, date-only values, "validate date ranges/min<=max, ordered fields unique", "reject
whitespace-only mandatory strings", trim/normalization); API-24 requires JSON precision with a typed client. Some
schema-valid inputs cannot be stored or round-tripped safely, and the schema is silent on equality, whitespace,
normalization and size. Scratch experiments for T01 (evidence §2.1–§2.3) established:

- `.NET JsonElement.TryGetDecimal("0.1000000000000000000000000000001")` returns `true` with `0.1`: digits beyond
  `decimal` precision are lost silently;
- `.NET decimal` and PostgreSQL `jsonb` kept every tested value exactly, including `9007199254740993`; the TypeScript
  client (`JSON.parse`/`JSON.stringify`, IEEE-754 double) turned `9007199254740993` into `9007199254740992`, while every
  tested value of at most 15 significant digits returned unchanged;
- PostgreSQL rejects `\u0000` in `jsonb`;
- `JsonDocument` keeps the last of duplicate members unless duplicates are disallowed;
- JavaScript `"kıl".toUpperCase() === "kil".toUpperCase()` is `true`, `.NET` disagrees; `.NET` invariant ignore-case
  comparison treats `"a"` and `"a\u200B"` as equal;
- NFC can lengthen text: U+0958 becomes 2 code points, U+FB2C becomes 3 (identically in .NET and JavaScript); NFD
  `"e\u0301"` shrinks to 1;
- `ajv` (2020-12) counts `maxLength` in code points on the string as received: a 160-character label plus one trailing
  space is invalid; 158 characters plus two spaces is valid;
- the largest valid `createTemplate` body is 10.24 MiB with 4-byte UTF-8 text and mandatory escapes only, but
  **15.23 MiB as written by `System.Text.Json` with default options and 15.27 MiB by Python `json.dumps` defaults**
  (both escape every non-ASCII character as `\uXXXX`; measured with Turkish `ş` text); with every character
  `\u`-escaped, including ASCII letters, it is 30.77 MiB;
- PostgreSQL rejects a raw control character (U+0001) inside JSON text ("must be escaped") and accepts it escaped;
- .NET `Regex.IsMatch("abc\n", "^[a-z][a-z0-9_]*$")` is `true` (`$` matches before a final LF) while JavaScript's is
  `false`.

**Required by the contract or a standard, not clarifications** (the boundary): every OpenAPI bound on the text as
received (MA-1 option A); min ≤ max and "ordered fields unique" (API §2); unknown members and `null` rejected (API §2);
whitespace-only mandatory strings rejected (API §2); unique option values (UX BUS-12, "stabil option ID"); duplicate JSON
members rejected (RFC 8259 §4: names SHOULD be unique, behaviour otherwise unpredictable; accepting them loses
information before validation); NUL and unpaired surrogates rejected (storage safety: PostgreSQL cannot store them;
they are not valid text).

**What an independent JSON Schema validator can and cannot check:** `ajv` sees parsed JSON values. It enforces the
received-text length limits, patterns, ranges, item counts, enums and required/unknown members. It cannot see duplicate
members, the original number text (`1.0` versus `1`, `1.50` versus `1.5`, digits a double cannot carry), escape
sequences, normalization, canonical lengths or equality rules. Fixtures are therefore split into: schema-representable
(the `ajv` verdict must equal the expectation), lexeme-dependent (".NET only") and normalization or semantic rules
(schema-valid, rejected by a named clarification). Every input `ajv` rejects is also rejected by the server.

## Decision

Each clarification lists: existing behaviour; proposal; rationale; compatibility; alternative; fallback if declined;
backend; frontend; schema-validator coverage; tests (T01 evidence §14).

### C-1 Number bounds: 15-digit decimal envelope

- **Existing:** `NumberConfig.min`/`max`: `type: number`, no bounds; `scale` 0–6.
- **Proposal:**
  1. A bound is decided on its **token text**, before any numeric conversion: sign, coefficient digits and exponent
     are read from the text; the exponent is applied symbolically (the coefficient is never expanded); leading integer
     zeros and trailing fraction zeros are removed; any zero (including `-0`, `0e-1000`) becomes `0`.
  2. **Envelope (400 `VALIDATION_FAILED`, `INVALID_FORMAT`):** after normalization, at most **6 fraction digits**,
     and at most **15 digits from the first non-zero digit to the last kept digit**. (This digit span already
     implies |value| < 10^15.) Underflow (more than 6 fraction digits, e.g. `1e-7`) and overflow (e.g. `1e15`,
     `1e400`) are rejected, never rounded.
  3. **Relations (422 `DOMAIN_VALIDATION_FAILED`, `OUT_OF_RANGE`):** a bound's fraction digits must not exceed the
     field's `scale`; and, for each bound present, its integer digits plus `scale` must not exceed 15. When both bounds
     are present every answer value they allow (R02) is inside the envelope; when a bound is absent, R02 applies the
     envelope to answers directly.
  4. **Canonical form:** plain decimal notation, no exponent, no `+`, no leading or trailing zeros, `-` only for
     negative values (`1.5`, `0.000001`, `100`, `-12.25`, `0`). Equality is decimal equality (`1.50` ≡ `1.5` ≡
     `15e-1`). The 6-fraction-digit limit also keeps `JSON.stringify` output out of exponent notation.
- **Rationale:** not that such values are exact in binary floating point (0.1 is not), but that every decimal of at
  most 15 significant digits converts to the nearest IEEE-754 double and back to the same shortest decimal string,
  which `JSON.stringify` prints; so the TypeScript client never changes a bound (API-24). `.NET decimal` and
  PostgreSQL `numeric`/`jsonb` hold every such value exactly (§2.2).
- **Compatibility:** tightens schema-valid input; no client or stored data exists.
- **Alternative:** accept any decimal and let the UI round long bounds — a stored bound would change silently.
- **Fallback (declined):** bounds are still decided on the token text and stored exactly; the 15-digit envelope and
  relation 3's magnitude rule are dropped (relation 3's scale rule stays); the TypeScript client may round values
  beyond 15 significant digits, which leaves API-24 unresolved for them (a later decision, e.g. a string-typed bound in
  `schemaVersion` 2). Silent server-side rounding is never introduced; a bound that the port type (`decimal`) cannot
  represent exactly is still rejected (400 `INVALID_FORMAT`).
- **Backend:** codec token parser; Domain relation rules. **Frontend:** digit counting on the typed string (never on
  a `Number`), locale decimal input (`1,5` → `1.5`), canonical decimal sent. **Schema validator:** sees values only;
  envelope fixtures are schema-valid and marked "400 by C-1"; values a double cannot carry are ".NET only".
- **Tests:** TM-18, TM-19, TM-20, TM-21, TM-24.

### C-2 Integer-valued properties written as `1.0` or `1e0`

- **Existing:** `type: integer` (JSON Schema 2020-12: a number with a zero fractional part).
- **Proposal:** accept any number token whose exact value, decided on the token text, is an integer within the
  property's bound (`1.0`, `1e0`, `100e-2`, `0.5e1`, `2.5e7` for `maxBytes` = 25 000 000); canonicalize to the plain
  integer. A non-zero fractional part (`1.5`, `1.0000000000000000000001`) → 400 `INVALID`, decided on the text, so a
  value that a lossy conversion would round to an integer is still rejected. An integral value outside the bound
  (`maxFiles: 1e20`, `-1e400`) → 400 `OUT_OF_RANGE`, decided by digit count without expanding the exponent.
- **Rationale:** follows the canonical schema; no tightening.
- **Compatibility:** none. DTOs bound through `ApiJson` elsewhere reject `1.0`; this applies only to `FieldInput`.
- **Alternative:** reject non-plain lexemes for consistency with `ApiJson` DTOs — a tightening a conformant client
  could trip over.
- **Fallback (declined):** reject `1.0`, `1e0` and other non-plain integer lexemes with 400 `INVALID_FORMAT`.
- **Backend:** codec parser. **Frontend:** sends plain integers. **Schema validator:** agrees on values it can
  represent; `1.0000000000000000000001` is parsed by JavaScript as `1`, so `ajv` accepts it while the server rejects it
  (".NET only" fixture).
- **Tests:** TM-07, TM-10, TM-67.

### C-3 Date bounds: no year 0000

- **Existing:** `DateConfig.min`/`max`: `format: date` (RFC 3339 `full-date`; `0000-01-01` lexically valid).
- **Proposal:** strict `YYYY-MM-DD`; years 0001–9999; real calendar dates (Gregorian leap rule); no sign, time, offset
  or extended year; year 0000 → 400 `INVALID_FORMAT`; min > max → 422 `OUT_OF_RANGE` at `config.max`. No time-zone
  conversion of date-only values anywhere.
- **Rationale:** `DateOnly` and the platform calendar have no year 0; PostgreSQL reads `0000-01-01` as 1 BC.
- **Compatibility:** tightens one lexically valid value; no data exists.
- **Alternative:** a custom date type that represents year 0 — complexity without a use case.
- **Fallback (declined):** none that keeps the platform consistent: year 0000 cannot be represented by `DateOnly`, so
  it would still be rejected as unrepresentable until a custom type is decided. This is a genuine incompatibility left
  for a further owner decision, not an acceptance.
- **Backend:** Domain date rule. **Frontend:** `YYYY-MM-DD` strings only (no `Date`), the same year range. **Schema
  validator:** accepts `0000-01-01` (fixture "400 by C-3"); rejects `2023-02-29`.
- **Tests:** TM-22, TM-23.

### C-4 `helpText` line endings

- **Existing:** `helpText`: `type: string`, 0–2000.
- **Proposal:** after the received-length check (C-6 step 3), CR LF and a lone CR are replaced by LF; LF and TAB are the
  only control characters allowed in `helpText`; the canonical text (after line endings, trimming and NFC) must also be
  at most 2000 code points; stored and emitted text contains LF only.
- **Rationale:** ordinary pasted multiline text is accepted; browsers submit textarea values with LF; the result is
  deterministic.
- **Compatibility:** accepts CR that a rejection rule would refuse; received text longer than 2000 code points is
  rejected even when its normalized form would fit (MA-1 option A).
- **Alternative:** reject CR — refuses ordinary Windows-pasted text.
- **Fallback (declined):** CR is kept as sent and counted; C-6's `helpText` rule then also allows CR; the canonical
  writer escapes it as `\r` (fallback interactions).
- **Backend:** Domain text rule. **Frontend:** the same normalization before counting and sending. **Schema
  validator:** checks the received length (CR counts); fixtures with CR expect their LF canonical form.
- **Tests:** TM-51, TM-72.

### C-5 Number and order of reported errors

- **Existing:** `Problem.errors` `maxItems: 100`; `FieldError.field` 1–200 characters; the F03 pipeline concatenates
  every validator's errors into one 400 and a handler's domain error yields 422.
- **Proposal:**
  - A body that cannot be read (content type not JSON, invalid UTF-8, malformed JSON, depth over the limit, unknown or
    duplicate envelope member, `fields` not an array) → exactly **one** 400 error at `body`; an oversized body → 413
    (C-9).
  - Otherwise at most **10** errors per response, in **canonical order** (field index, then the contract's member
    order, then array index), independent of input member order. The codec evaluates whole fields: after each field it
    sorts that field's problems, and it stops only at a field boundary once at least `cap` problems are collected, so
    the listed errors never depend on member order. `Truncated` is true when more than `cap` problems were found or
    fields remained unevaluated when collection stopped. The cap (`maxProblems`) must be 1–100; any other value is a
    programming error (`ArgumentOutOfRangeException`). Consumers keep the cap across all fields and validators.
  - The structural and value stage (400) runs first; the relation stage (422) runs only when the first found nothing.
  - A request with any problem never succeeds: the cap limits only what is listed.
  - Unknown member names are never echoed (errors at the parent path); paths never exceed 200 characters.
- **Rationale:** bounded responses, deterministic output, enough detail for an editor that also validates locally.
- **Compatibility:** none (within `maxItems: 100`). Contacts reports one error per response; templates have up to 100
  fields.
- **Alternative:** one error per response; up to 100 errors.
- **Fallback (declined):** every error up to the contract's 100, in canonical order; still one error for an unreadable
  body.
- **Backend:** codec and the consumer validator. **Frontend:** shows the listed and its local errors. **Schema
  validator:** n/a.
- **Tests:** TM-16, TM-17, TM-42, TM-43, TM-80.

### C-6 Text policy per member

- **Existing:** `fieldKey` has a pattern; the other text members are plain strings with code-point length limits;
  API §2 asks for trim/normalization and rejects whitespace-only mandatory strings. The C01 owner decision A was scoped
  to `externalRef` and is **not** applied here; this decision applies only to `FieldInput` members.
- **Proposal — validation order for every text member (MA-1 option A):**
  1. decode the JSON string from the raw UTF-8; input that is not well-formed JSON (invalid UTF-8, a malformed escape,
     a syntax error, excessive depth) cannot be decoded member by member and yields exactly one 400 `INVALID_FORMAT`
     at the caller's path prefix for the whole input;
  2. reject NUL (`INVALID`) and unpaired surrogate escapes (`INVALID_FORMAT`);
  3. **received length**: count the decoded string's Unicode code points (not UTF-8 bytes, escape lengths, UTF-16
     units or grapheme clusters) and check the OpenAPI limit (length 0 where at least 1 is required → `REQUIRED`;
     above the maximum → `TOO_LONG`);
  4. apply only the member's permitted normalization (table);
  5. canonical checks, in the owner's order, first failure reported: **canonical length** above the maximum (for example
     after NFC expansion) → `TOO_LONG`; then, **for members with a minimum length of 1 only**, empty or whitespace-only →
     `REQUIRED` (a whitespace-only `helpText` canonicalizes to `""` and is kept, not made absent); then the member rules:
     option value edge whitespace → `INVALID_FORMAT` (C-7); prohibited control or line-separator characters → `INVALID`;
     `fieldKey` must match `^[a-z][a-z0-9_]*$` as a **full-string** match (no trailing-LF tolerance, unlike .NET `$`) →
     `INVALID_FORMAT` (control characters in a `fieldKey` therefore report `INVALID_FORMAT`);
  6. relations (C-8, C-1, C-3, min ≤ max) → 422;
  7. canonical output only after every check passes.

  One error per member (the first failing step).

  | Member | Received limit | Normalization (step 4) | Prohibited (step 5) | Canonical limit |
  |---|---|---|---|---|
  | `fieldKey` | 1–80 | none | anything outside `^[a-z][a-z0-9_]*$` | 1–80 (unchanged) |
  | field `label` | 1–160 | trim W, NFC | C0/C1 controls (U+0000–U+001F, U+007F–U+009F) and U+2028/U+2029 inside the text | 1–160 |
  | `helpText` | 0–2000 | CR LF/CR → LF (C-4), trim W, NFC | C0/C1 controls except LF and TAB | 0–2000 |
  | option `label` | 1–160 | trim W, NFC | as field `label` | 1–160 |
  | option `value` | 1–80 | **none** (C-7) | C0/C1 controls; edge W (C-7) | 1–80 (unchanged) |
  | `allowedMime[i]` | enum | none | anything but the six contract values (`INVALID`) | — |

  **W** is the explicit set of Unicode White_Space code points: U+0009–U+000D, U+0020, U+0085, U+00A0, U+1680,
  U+2000–U+200A, U+2028, U+2029, U+202F, U+205F, U+3000. Server and UI use this list (no platform `Trim`: .NET's
  includes U+0085 and excludes U+FEFF; JavaScript's the reverse). Because trimming runs before the control check, a
  label of only U+0085 is `REQUIRED`, while `"a\u0085b"` is `INVALID`. A label of only U+FEFF or U+200B is accepted
  (format characters are not in W and are not banned). No other Unicode category is banned; non-ASCII
  text, format characters and emoji are allowed.
- **Rationale:** the received limit is the contract (MA-1); NUL and unpaired surrogates are storage safety; control and
  line-separator characters carry no meaning in single-line display text; NFC gives one length and one equality for
  canonically equivalent text; NFC expansion beyond the limit is rejected rather than truncated (an explicit
  tightening: a received string within the limit can still be rejected, e.g. 160 × U+0958 → 320 code points).
  Bidirectional-control spoofing is handled by rendering with isolated text direction (A03, R03, K03 and the editor),
  not by a character ban.
- **Compatibility:** rejects schema-valid strings with control characters and strings whose NFC form exceeds the
  limit; normalizes canonically equivalent text and surrounding whitespace.
- **Alternative:** the broader C01-style category ban; no normalization.
- **Fallback (declined):** keep the received-length check (contract), trimming and the whitespace-only rule (API §2),
  and reject NUL and unpaired surrogates (storage safety: these cannot fall back); store other text as sent (no NFC, no
  control-character rule); the canonical length then equals the trimmed received length; C-8 compares labels after
  trimming only; the canonical writer escapes stored controls as `\u00XX`, which can make a maximal valid body about
  15.2 MiB (inside the recommended 16 MiB C-9 budget, outside 12 MiB).
- **Backend:** Domain text rules. **Frontend:** the same W set, NFC (`normalize("NFC")`), code-point counting on both
  received and normalized text; the UI does not test unassigned code points (the server decides). **Schema
  validator:** enforces the received limits; normalization, canonical-length and character rules are backend rules
  (fixtures "400 by C-6").
- **Tests:** TM-06, TM-11, TM-12, TM-13, TM-48, TM-49, TM-50, TM-72, TM-73, TM-74.

### C-7 Option values are stable identifiers

- **Existing:** `value`: 1–80 code points; UX: "stabil option ID".
- **Proposal:** values are never trimmed or normalized; leading or trailing W → 400 `INVALID_FORMAT`; whitespace-only →
  400 `REQUIRED` (checked first); case is significant (`"A"` ≠ `"a"`).
- **Rationale:** a stored answer refers to the value; changing it silently breaks that reference.
- **Compatibility:** rejects schema-valid values with edge whitespace.
- **Alternative:** trim values like labels — silently changes identifiers.
- **Fallback (declined):** values stored exactly as sent including edge whitespace; whitespace-only still rejected
  (API §2); controls still rejected under C-6 (or only NUL if C-6 is declined).
- **Backend:** Domain rule. **Frontend:** generated values never have edge whitespace. **Schema validator:** cannot see
  the rule (fixtures "400 by C-7").
- **Tests:** TM-11, TM-15, TM-74.

### C-8 Uniqueness of MIME types, option values and option labels

- **Existing:** `allowedMime` and `options` have no `uniqueItems`; UX BUS-12 forbids duplicate options.
- **Proposal (422 `DOMAIN_VALIDATION_FAILED`, `INVALID`, at the second occurrence):** `allowedMime` — no value twice
  (ordinal comparison of the six contract strings); option `value` — unique by exact ordinal comparison of the received
  value; option `label` — unique by ordinal comparison of the canonical label (after trimming and NFC, C-6); no case
  folding (`"Evet"` ≠ `"evet"`, `"kıl"` ≠ `"kil"`). Option and MIME order are kept; nothing is sorted or rewritten.
- **Rationale:** a duplicate MIME type is meaningless; identical labels are indistinguishable to a recipient;
  case-insensitive comparison is not reproducible between .NET and JavaScript.
- **Compatibility:** rejects schema-valid lists with duplicates.
- **Alternative:** case-insensitive label uniqueness — not reproducible.
- **Fallback (declined):** only option values stay unique; duplicate labels and MIME types are kept in order.
- **Backend:** Domain relation rules. **Frontend:** the same comparison. **Schema validator:** cannot see uniqueness
  (fixtures "422 by C-8").
- **Tests:** TM-15.

### C-9 Request-body budget for requests carrying `FieldInput` lists

- **Existing:** no host body limit is configured, so ASP.NET Core's default (30 000 000 bytes) applies; a framework 413
  maps to `PAYLOAD_TOO_LARGE` (`ProblemCatalog.ForFrameworkStatus`); the three operations document no 413; Contacts uses
  a 16 KiB limit with 400 `TOO_LONG` (unchanged by this ADR).
- **Proposal:**
  - **Budget: 16 MiB (exactly 16 777 216 bytes), a transport limit,** for request bodies that carry
    `FieldInput` lists. Measured on the largest valid `createTemplate` body (100 fields, each `single_choice` with 100
    options, every text member at its received maximum): **10.24 MiB** with 4-byte UTF-8 text and mandatory escapes;
    **15.23 MiB** as written by `System.Text.Json` defaults and **15.27 MiB** by Python `json.dumps` defaults, which
    escape every non-ASCII character (BMP text, e.g. Turkish).
  - **Not every default-serializer output fits.** A supplementary character (outside the BMP) escapes as two surrogate
    escapes, twelve bytes per scalar: the same maximal body in supplementary-plane text is **10.24 MiB** as compact
    UTF-8 but **30.21 MiB** as compact ASCII-escaped JSON and 30.25 MiB with Python's default separators (reproduced
    2026-12-11; an independent owner-side experiment found 10.11 and 29.78 MiB).
  - **Recommended encoding: compact UTF-8 JSON.** A logically valid configuration may exceed the transport budget
    because of JSON escaping (including supplementary-character escaping) or formatting; this is an intentional
    transport restriction, and such requests receive **413**. Bodies with every character escaped, ASCII letters
    included (30.77 MiB), likewise.
  - Enforced on the **bytes actually read**, while reading (no `Content-Length`, chunked bodies included); a
    `Content-Length` above the budget is refused before reading; nothing beyond the budget is buffered.
  - Over the budget → **413 `PAYLOAD_TOO_LARGE`** (body-level Problem, no `errors[]`); documented as above.
  - Depth: at most 6 nesting levels (envelope → `fields` → field → config → `options` → option); deeper → 400 at
    `body`.
  - The transport budget is separate from the business limits (100 fields, 100 options, lengths), which remain 400/422
    field errors.
  - **Memory is not the wire limit.** Per request: the body buffer (≤ the budget; up to twice that transiently while a
    body without `Content-Length` grows); every `ParseList` call is counted — two (validator and handler), three if T02
    fingerprints `createTemplate` canonically (O-T02-5); each allocates decoded and canonical strings (UTF-16), worst for
    ASCII text, whose UTF-16 form is twice its UTF-8 size; the validator's outcome is unreachable before the handler's
    call. The implementation declares both a ratio and an **absolute** bound at the budget, measured on an ASCII-maximal
    and a 4-byte-maximal body, and sets the bound at the measured value plus a stated margin (TM-81). T02/K01 take a
    concurrency permit for these routes **before or while buffering**, independently of authorization (a non-member must
    not be able to force unbounded concurrent buffering), in addition to the existing per-session rate limits.
- **Rationale:** a derived, bounded budget prevents unbounded buffering while accepting every valid body in normal
  encoding.
- **Compatibility:** rejects bodies over 16 MiB that the host default (30 000 000 bytes) would read; adds a documented
  413.
- **Alternative:** the 30 MB host default only (larger buffers and memory for no valid use); 33 MiB to admit fully
  escaped bodies (≈ 3× the memory for an encoding no client needs).
- **Fallback (declined):** the host default (30 000 000 bytes, framework 413) stays the only limit, still enforced on
  bytes read; memory estimates scale accordingly (about 1.8× of 16 MiB); the concurrency limit remains required.
- **Backend:** consumer endpoint reader (T02, K01, the T01 probe). **Frontend:** none (an editor never approaches the
  budget). **Schema validator:** n/a.
- **Tests:** TM-70, TM-71 (including the escaped supplementary maximal body → 413), TM-81, TM-92.

## Fallback interactions

| Declined | Effect on other clarifications | Changed tests |
|---|---|---|
| C-1 | relation 3's magnitude rule dropped; scale rule and C-2 unchanged | TM-19, TM-20, TM-21 |
| C-2 | none | TM-07, TM-10, TM-67 |
| C-3 | none (the value stays rejected as unrepresentable) | TM-22 |
| C-4 | C-6 `helpText` allows CR; canonical help text keeps CR | TM-51, TM-72 |
| C-5 | T02/K01 cap obligation becomes 100 | TM-17, TM-43 |
| C-6 | no NFC and no control rule (NUL and unpaired surrogates stay rejected); canonical length = trimmed received length; C-8 labels compared after trimming only; stored controls written as `\u00XX` (a maximal body up to about 15.2 MiB: within 16 MiB, not within 12 MiB) | TM-12, TM-13, TM-48–TM-50, TM-73, TM-74 |
| C-7 | values with edge whitespace accepted; C-8 value equality unchanged | TM-11, TM-74 |
| C-8 | only option values unique | TM-15 |
| C-9 | host default only | TM-70, TM-71, TM-81, TM-92 |

**Never subject to fallback:** the received-length limits (contract), duplicate-member rejection (RFC 8259), NUL and
unpaired-surrogate rejection (storage safety), whitespace-only mandatory strings (API §2), min ≤ max and unique option
values (API §2, UX), a value the port types cannot represent exactly → 400 `INVALID_FORMAT` (never rounded), and the
canonical writer escaping every control character it writes (PostgreSQL rejects raw controls in JSON text). A combination of declined clarifications that would contradict one of these is not implemented.

## Consequences

- The T01 codec implements the accepted clarifications (or their fallbacks) exactly; the UI rule copy and the shared
  fixtures encode them; fixtures that are schema-valid but rejected name the clarification.
- Version 1's meaning never changes. A later change of any rule above is either a write-policy change recorded in a
  new ADR (stored version 1 data stays readable by the frozen version 1 reader) or a new `schemaVersion` with its own
  ADR and reader.
