# ADR-020: Requirement field configuration — version 1 contract clarifications

- **Status:** Proposed (2026-12-11). Final text for the owner's decision, prepared with T01 design revision 4
  (`docs/evidence/T01.md`). The owner decides each clarification C-1 to C-9 individually. Nothing here is
  implementation authority until this ADR is Accepted; a declined clarification takes its stated fallback.
- **Story:** T01 "Universal requirement config" (FR-014). Binding for every consumer of the requirement-field
  configuration: T02, T03, K01, K03, K05, A03, D02, R01, R02, R03 (T01 evidence §12).
- **Identifier:** ADR-019 is reserved for the OD-6 module-cycle decision (`dependency_amendments.csv` `GATE-OD6`);
  ADR-020 was verified unused in `docs/`, `scripts/`, `.claude/` and `CLAUDE.md`.
- **Amends:** no OpenAPI schema keyword. On acceptance, `API_Specification.md` §2 and the `description` texts of the
  affected `openapi.yaml` schemas record the accepted clarifications, and C-9 adds a documented `413` response to the
  operations that accept `FieldInput` lists (an added response, which `oasdiff breaking` does not treat as breaking).

## Context

`openapi.yaml` defines `FieldInput` (a `oneOf` of six field schemas discriminated by `type`) and six config schemas
with `schemaVersion: const 1`. `API_Specification.md` §2 requires strict and semantic validation; API-24 requires JSON
precision with a typed client. Some schema-valid inputs cannot be stored or round-tripped safely, and the schema is
silent on equality, whitespace and size. The T01 experiments (evidence §2.1, §2.2) established:

- `.NET` `JsonElement.TryGetDecimal("0.1000000000000000000000000000001")` returns `true` with `0.1`: digits beyond
  `decimal` precision are lost silently;
- every test value round-trips exactly through `.NET decimal` and PostgreSQL `jsonb`, including
  `9007199254740993`; the TypeScript client (`JSON.parse`/`JSON.stringify`, IEEE-754 double) returns
  `9007199254740993` as `9007199254740992`, while every tested value of at most 15 significant digits returns unchanged;
- PostgreSQL rejects `\u0000` in `jsonb` ("\u0000 cannot be converted to text");
- `JsonDocument` accepts duplicate members, keeping the last, unless duplicates are disallowed;
- JavaScript `"kıl".toUpperCase() === "kil".toUpperCase()` is `true`, while `.NET` disagrees: case folding is not
  reproducible between server and UI; `.NET` invariant ignore-case comparison treats `"a"` and `"a​"` as equal.

**Already required, not clarifications** (listed to mark the boundary): min ≤ max and "ordered fields unique"
(API §2: "validate date ranges/min<=max, ordered fields unique"); unknown members and `null` rejected (API §2);
whitespace-only mandatory strings rejected (API §2); unique option values (UX BUS-12 "Boş/tekrarlı seçenek engeli",
"stabil option ID"); duplicate JSON members rejected (RFC 8259 §4: names SHOULD be unique and behaviour otherwise is
unpredictable; accepting them would lose information before validation). Everything below goes beyond what a schema
validator or those sentences decide, so each is an explicit owner decision.

**Lexeme limits of the independent schema check:** `ajv` sees parsed JSON values only. It cannot observe duplicate
members, the original number text (`1.0` versus `1`, `1.50` versus `1.5`, more than 17 significant digits), escape
sequences or line-ending forms. Fixtures that depend on lexemes are marked ".NET only"; no parity is claimed for them.

## Decision

Each clarification lists: existing behaviour; proposal; rationale; compatibility; alternative; **fallback** if the
owner declines; backend; frontend; schema-validator coverage; tests (T01 evidence §14).

### C-1 Number bounds: 15-digit decimal envelope

- **Existing:** `NumberConfig.min`/`max` are `type: number` with no bounds; `scale` is an integer 0–6.
- **Proposal:**
  1. A bound is decided on its **token text**, before any numeric conversion. The token is split into sign,
     coefficient digits and exponent; the exponent is applied symbolically (the coefficient is never expanded beyond
     the envelope); leading integer zeros and trailing fraction zeros are removed; `-0` and any zero become `0`.
  2. **Envelope (400 `VALIDATION_FAILED`, code `INVALID_FORMAT`):** after normalization, at most **6 fraction
     digits** and at most **15 significant digits** counted from the first non-zero digit to the last kept digit,
     and an integer part of at most 15 digits (|value| < 10^15). Values that underflow (more than 6 fraction digits,
     e.g. `1e-7`) or overflow (16 or more integer digits, e.g. `1e15`, `1e400`) are rejected, never rounded.
  3. **Relations (422 `DOMAIN_VALIDATION_FAILED`, code `OUT_OF_RANGE`):** a bound's fraction digits must not exceed
     the field's `scale`; and the integer digits of the larger bound magnitude plus `scale` must not exceed 15, so every
     answer value allowed by the configuration (R02) is itself inside the envelope.
  4. **Canonical form:** plain decimal notation, no exponent, no `+`, no leading or trailing zeros, `-` only for
     negative values (`1.5`, `0.000001`, `100`, `-12.25`, `0`). Decimal semantic equivalence decides equality
     (`1.50` ≡ `1.5` ≡ `15e-1`).
- **Rationale:** the claim is not that such values are exact in binary floating point (0.1 is not); it is that every
  decimal with at most 15 significant digits converts to the nearest IEEE-754 double and back to the same shortest
  decimal string, which is what `JSON.stringify` prints, so the TypeScript client never changes a bound (API-24).
  `.NET decimal` (28–29 digits) and PostgreSQL `numeric`/`jsonb` (arbitrary precision) hold every such value exactly
  (experiment §2.2).
- **Compatibility:** tightens schema-valid input; no client or stored data exists yet. R02 answers use the same
  envelope (R02's own decision, consistent by the relation rule).
- **Alternative:** accept any decimal and let the UI round long bounds: rejected (a stored bound would change silently).
- **Fallback (declined):** bounds are still decided on the token text and stored exactly; values beyond 15 significant
  digits are accepted and the TypeScript client may display and re-send a rounded value. This leaves API-24's
  precision requirement unresolved for such values and needs a later decision (for example a string-typed bound in
  `schemaVersion` 2). Lossless storage is kept; silent server-side rounding is never introduced.
- **Backend:** the codec's token parser and the Domain relation rules.
- **Frontend:** the editor validates the typed text with the same algorithm (digit counting on the string, never on
  a `Number`), accepts the locale decimal separator (`1,5` in TR), sends the canonical decimal.
- **Schema validator:** sees only parsed values: it accepts every envelope fixture (schema-valid); fixtures are marked
  "400 by C-1"; lexeme-only fixtures (`1.50`, 16+ digits that a double cannot carry) are ".NET only".
- **Tests:** TM-18, TM-19, TM-20, TM-21, TM-24.

### C-2 Integer-valued properties written as `1.0` or `1e0`

- **Existing:** `type: integer` (JSON Schema 2020-12: a number whose fractional part is zero; `1.0` is an integer).
- **Proposal:** accept any number token whose exact value, computed on the token text, is an integer within the
  property's bound (`1.0`, `1e0`, `100e-2`, `0.5e1`, `2.5e7` for `maxBytes` = 25 000 000); canonicalize to the
  plain integer (`1`). A non-zero fractional part (`1.5`, `1.0000000000000000000001`) → 400 `INVALID` (not an
  integer), decided on the text, so a value that a lossy conversion would round to an integer is still rejected. An
  integral value outside the bound (`maxFiles: 1e20`, `-1e400`) → 400 `OUT_OF_RANGE`; the comparison uses the digit
  count first, so no large exponent is ever expanded.
- **Rationale:** follows the canonical schema exactly (no tightening); `ajv` agrees.
- **Compatibility:** none. Note: DTOs bound through `ApiJson` elsewhere reject `1.0`; this clarification applies only
  to `FieldInput`, which has its own parser.
- **Alternative:** reject non-integer lexemes (consistency with `ApiJson` DTOs) — a tightening a conformant client could
  trip over.
- **Fallback (declined):** reject `1.0`, `1e0` and other non-plain integer lexemes with 400 `INVALID_FORMAT` (a stated
  tightening).
- **Backend:** codec token parser. **Frontend:** the editor sends plain integers. **Schema validator:** sees the value
  only: accepts `1.0` as `1` (consistent with the proposal); lexeme fixtures are ".NET only".
- **Tests:** TM-07, TM-10, TM-67.

### C-3 Date bounds: no year 0000

- **Existing:** `DateConfig.min`/`max` are `format: date` (RFC 3339 `full-date`; `0000-01-01` is lexically valid).
- **Proposal:** strict `YYYY-MM-DD`; years 0001–9999; real calendar dates (leap years by the Gregorian rule); no sign,
  time, offset or extended year; year 0000 → 400 `INVALID_FORMAT`; min > max → 422 `OUT_OF_RANGE` at `config.max`.
  Date-only values are never converted to or from a time zone.
- **Rationale:** `DateOnly` and the platform calendar have no year 0; PostgreSQL reads `0000-01-01` as 1 BC.
- **Compatibility:** tightens one lexically valid value; no data exists.
- **Alternative:** a custom date type that represents year 0 — complexity without a use case.
- **Fallback (declined):** year 0000 cannot be represented by `DateOnly`; accepting it would need a custom type. Until
  then the value is still rejected as unrepresentable — the fallback therefore leaves a genuine incompatibility for a
  further owner decision rather than accepting it.
- **Backend:** Domain date rule. **Frontend:** the date input uses `YYYY-MM-DD` strings only (no `Date` object), the
  same year range. **Schema validator:** accepts `0000-01-01` (fixture marked "400 by C-3"); rejects `2023-02-29`.
- **Tests:** TM-22, TM-23 (fixtures: 0001-01-01, 9999-12-31, 2024-02-29, 2023-02-29, 2026-13-01, 2026-1-1,
  timestamps, `+002026-01-01`, 0000-01-01).

### C-4 `helpText` line endings

- **Existing:** `helpText` is `type: string`, 0–2000.
- **Proposal:** before any other check, CR LF and a lone CR are replaced by LF; LF and TAB are the only control
  characters allowed in `helpText`; the length limit applies to the normalized text (after NFC, C-6, and trimming);
  the stored and emitted form contains LF only.
- **Rationale:** ordinary pasted multiline text is accepted; browsers submit textarea values with LF; the result is
  deterministic. It changes only line-ending representation, which every client renders identically.
- **Compatibility:** accepts more than a rejection rule would.
- **Alternative:** reject CR (400) — rejects ordinary Windows-pasted text.
- **Fallback (declined):** CR is preserved as sent (stored and emitted unchanged, counted as a character); no
  rejection. Storage safety is unaffected (CR is valid in `jsonb`).
- **Backend:** Domain text rule. **Frontend:** the same normalization before counting and sending. **Schema
  validator:** cannot see the difference after parsing as a value (CR is a valid string character); fixtures with CR
  expect their LF form (server and UI).
- **Tests:** TM-51.

### C-5 Number and order of reported errors

- **Existing:** `Problem.errors` has `maxItems: 100`; `FieldError.field` is 1–200 characters; the F03 pipeline
  concatenates every validator's errors into one 400 (`ValidationBehavior`), and a handler's domain error yields 422.
- **Proposal:**
  - A body that cannot be read (wrong content type, invalid UTF-8, malformed JSON, depth over the limit, unknown or
    duplicate envelope member) → exactly **one** error at `body` (400); an oversized body → 413 (C-9).
  - Otherwise at most **10** errors per response, in **canonical order** (field index, then the contract's member
    order, then array index), independent of input member order; the codec reports `Truncated` when more exist.
  - The structural and value stage (400) runs first; the relation stage (422) runs only when the first found nothing.
    A request with any error never succeeds: the cap limits only what is listed.
  - Unknown member names are never echoed (errors at the parent path).
- **Rationale:** bounded responses, deterministic output, enough detail for an editor that also validates locally;
  within the contract's `maxItems: 100`.
- **Compatibility:** none (within the contract). Differs from Contacts' one-error rule for field-level errors
  (Contacts has a handful of fields; a template has up to 100).
- **Alternative:** one error per response (simplest; an editor round trip per mistake); up to 100 (larger responses,
  no user benefit).
- **Fallback (declined):** report every error up to the contract's 100, in canonical order, still with one error for
  an unreadable body.
- **Backend:** codec (cap and order) and the consumer's validator (cap across all fields). **Frontend:** shows all
  listed errors and its own local ones. **Schema validator:** n/a.
- **Tests:** TM-16, TM-17, TM-43, TM-60.

### C-6 Text policy per member

- **Existing:** `fieldKey` has a pattern; the other text members are plain strings with code-point length limits
  (JSON Schema counts code points); API §2 asks for "trim/normalization" and rejects whitespace-only mandatory
  strings. The C01 owner decision A (prohibited characters rejected, never removed) was scoped to `externalRef` and is
  **not** applied here.
- **Proposal (all violations 400):**

  | Member | Trim | NFC | Rejected | Length (code points, after normalization) | Equality |
  |---|---|---|---|---|---|
  | `fieldKey` | no | no | anything outside `^[a-z][a-z0-9_]*$` (`INVALID_FORMAT`) | 1–80 | ordinal |
  | field `label` | yes (W, below) | yes | NUL; C0 and C1 controls (U+0000–U+001F, U+007F–U+009F) (`INVALID`); unpaired surrogate escapes (`INVALID_FORMAT`); empty after trimming (`REQUIRED`) | 1–160 | — |
  | `helpText` | yes (W) | yes | NUL; C0/C1 controls except LF and TAB (`INVALID`); unpaired surrogates | 0–2000 | — |
  | option `label` | yes (W) | yes | as field `label` | 1–160 | C-8 |
  | option `value` | **no** (C-7) | **no** | NUL; C0/C1 controls; unpaired surrogates; leading or trailing W (C-7); whitespace-only (`REQUIRED`) | 1–80 | ordinal, exact (C-8) |
  | `allowedMime[i]` | no | no | anything but the six contract values (`INVALID`) | — | ordinal (C-8) |

  **W** is the explicit set of Unicode White_Space code points: U+0009–U+000D, U+0020, U+0085, U+00A0, U+1680,
  U+2000–U+200A, U+2028, U+2029, U+202F, U+205F, U+3000. Both server and UI use this explicit list (neither relies on
  a platform `Trim`: .NET's includes U+0085 and excludes U+FEFF, JavaScript's the reverse). No other Unicode category
  is banned; non-ASCII text, format characters and emoji are allowed.
- **Rationale:** NUL is rejected because PostgreSQL cannot store it (storage safety, mandatory); unpaired surrogates
  cannot be represented as valid UTF-8 text (mandatory); other control characters break single-line display text and
  carry no meaning in it; NFC gives one length and one equality for canonically equivalent text; trimming follows API
  §2. Bidirectional-control spoofing in recipient views is addressed by rendering (isolated text direction), recorded
  as an A03/R03 obligation, not by a character ban.
- **Compatibility:** rejects schema-valid strings containing control characters; normalizes canonically equivalent
  text and surrounding whitespace.
- **Alternative:** the broader C01-style category ban (format, private-use, unassigned) — rejected as unsupported for
  these members; no normalization — rejected (ambiguous equality and lengths).
- **Fallback (declined):** reject only what storage requires (NUL and unpaired surrogates), keep trimming and the
  whitespace-only rule (API §2), and store other text as sent (no NFC). NUL and unpaired surrogates cannot fall back:
  accepting them conflicts with storage safety (a predictable 500), so they stay rejected under every decision.
- **Backend:** Domain text rules. **Frontend:** the same explicit W set, NFC (`String.prototype.normalize("NFC")`),
  code-point counting; the UI does not test unassigned code points (Unicode versions differ; the server decides).
  **Schema validator:** sees lengths in code points before normalization and no character classes; fixtures that
  depend on normalization or control characters are marked "400 by C-6".
- **Tests:** TM-11, TM-12, TM-13, TM-48, TM-49, TM-50.

### C-7 Option values are stable identifiers

- **Existing:** `value` is a string of 1–80 code points; UX: "stabil option ID".
- **Proposal:** values are never trimmed or normalized; leading or trailing W → 400 `INVALID_FORMAT`; whitespace-only
  → 400 `REQUIRED`; case is significant (`"A"` and `"a"` are different values).
- **Rationale:** a stored answer refers to the value; changing it silently would break that reference.
- **Compatibility:** rejects schema-valid values with edge whitespace.
- **Alternative:** trim values like labels — silently changes identifiers.
- **Fallback (declined):** values are stored exactly as sent, edge whitespace included (no trim, no rejection);
  whitespace-only values are still rejected (API §2).
- **Backend:** Domain rule. **Frontend:** generated values never have edge whitespace; edited values show the error.
  **Schema validator:** cannot see the rule; fixtures marked "400 by C-7".
- **Tests:** TM-11, TM-15.

### C-8 Uniqueness of MIME types, option values and option labels

- **Existing:** `allowedMime` and `options` have no `uniqueItems`; UX BUS-12 forbids duplicate options.
- **Proposal (422 `DOMAIN_VALIDATION_FAILED`, code `INVALID`, at the second occurrence):**
  - `allowedMime`: no value twice (ordinal comparison of the six contract strings);
  - option `value`: unique by exact ordinal comparison (already required by "stabil option ID");
  - option `label`: unique by ordinal comparison after trimming (W) and NFC (C-6); no case folding (`"Evet"` and
    `"evet"` are distinct; `"kıl"` and `"kil"` are distinct).
  Option order and MIME order are kept as sent; nothing is sorted or rewritten.
- **Rationale:** a duplicate MIME type is meaningless; two identical labels are indistinguishable to a recipient;
  case-insensitive comparison is not reproducible between .NET and JavaScript (experiment R-3).
- **Compatibility:** rejects schema-valid lists with duplicates.
- **Alternative:** case-insensitive label uniqueness — not reproducible; keeping duplicate MIME types — harmless but
  noisy.
- **Fallback (declined):** only option values stay unique (already required); duplicate labels and MIME types are
  accepted and kept in order.
- **Backend:** Domain relation rules. **Frontend:** the same comparison. **Schema validator:** cannot see uniqueness;
  fixtures marked "422 by C-8".
- **Tests:** TM-15.

### C-9 Request-body budget for requests carrying `FieldInput` lists

- **Existing:** the hosts configure no request-body limit, so ASP.NET Core's default (30 000 000 bytes) applies; a
  framework 413 maps to `PAYLOAD_TOO_LARGE` (`ProblemCatalog.ForFrameworkStatus`), which the error catalog lists with
  status 413. `createTemplate`, `replaceTemplateFields` and `replaceDraftRequirements` document no 413 (only uploads
  and webhooks do). Contacts uses its own 16 KiB limit with 400 `TOO_LONG`.
- **Proposal:**
  - **Budget: 12 MiB (12 582 912 bytes)** for any request body that carries a `FieldInput` list. Derivation from the
    contract, with UTF-8 (at most 4 bytes per code point) and only the escapes JSON requires (`\"`, `\\`, `\n`, at most
    2 bytes each): one option ≤ 984 bytes (value 320 + label 640 + 24 punctuation); 100 options ≤ 98 400; one field ≤
    107 330 bytes (options 98 400, `helpText` 8 000, `label` 640, `fieldKey` 80, members and config ≈ 210); 100 fields
    ≤ 10 733 000 bytes; plus the envelope (`name` 640, `description` 8 000). The budget leaves about 17 % for
    insignificant whitespace. A schema-valid body exceeds it only through unnecessary `\uXXXX` escapes of ordinary
    characters or excessive whitespace.
  - The limit is enforced on the **bytes actually read**, while reading (requests without `Content-Length` and chunked
    requests included); a `Content-Length` above the budget is rejected before reading. Nothing beyond the budget is
    buffered.
  - Over the budget → **413 `PAYLOAD_TOO_LARGE`** (a body-level Problem without `errors[]`), matching the catalog and
    the framework mapping; the three operations gain a documented `413` response on acceptance.
  - Depth: an envelope may nest `FieldInput` lists at most 6 levels deep (envelope → `fields` → field → config →
    `options` → option); deeper → 400 at `body` (C-5).
  - Transport limits stay separate from the business limits (100 fields, 100 options, lengths), which remain 400/422
    field errors.
- **Rationale:** a bounded, derived budget prevents unbounded buffering while accepting every schema-valid body in
  normal encoding.
- **Compatibility:** rejects bodies above 12 MiB that the default 30 MB host limit would read; adds a documented 413.
- **Alternative:** the 30 MB host default — larger buffers for no valid use; a smaller round number — would reject
  schema-valid maximal templates.
- **Fallback (declined):** the host default (30 000 000 bytes, framework 413) stays the only limit, still enforced on
  bytes read by the framework; the budget-derived figure is recorded for capacity planning.
- **Backend:** the consumer endpoint's reader (T02, K01, the probe route in T01). **Frontend:** no change (an editor
  never approaches the budget). **Schema validator:** n/a.
- **Tests:** TM-70, TM-71 (probe route: `Content-Length` over budget; chunked body exceeding the budget while reading;
  a maximal schema-valid body under it).

## Consequences

- The T01 codec implements the accepted clarifications (or their fallbacks) exactly; the UI rule copy and the shared
  fixtures encode them; fixtures that are schema-valid but rejected name the clarification.
- Version 1's meaning never changes. A later change of any rule above is either a write-policy change recorded in a
  new ADR (stored version 1 data stays readable by the frozen version 1 reader) or a new `schemaVersion` with its own
  ADR and reader.
