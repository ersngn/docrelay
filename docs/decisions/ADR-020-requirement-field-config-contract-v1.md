# ADR-020: Requirement field configuration — version 1 contract clarifications

- **Status:** Proposed (2026-12-11). Prepared with the T01 design (revision 3, `docs/evidence/T01.md`). The owner
  decides each of the five clarifications individually; nothing here is in force until this ADR is Accepted.
- **Story:** T01 "Universal requirement config" (FR-014). Binding for every consumer of `FieldInput`: T02, T03, K01,
  R02 and the recipient and collection views that emit it.
- **Identifier:** ADR-019 is reserved for the OD-6 module-cycle decision (`dependency_amendments.csv` `GATE-OD6`);
  ADR-020 was verified unused in `docs/`, `scripts/` and the agent instructions.
- **Amends:** nothing in the OpenAPI schema. It records how the server interprets schema-valid input where the
  schema is silent or where the runtime cannot represent a schema-valid value. The OpenAPI schema keywords are not
  changed (so `oasdiff breaking` is not affected); the clarifications are added to `API_Specification.md` §2 and to
  the `description` texts of the affected `openapi.yaml` schemas when this ADR is accepted.

## Context

`docs/api/openapi.yaml` defines `FieldInput` (a `oneOf` of six field schemas discriminated by `type`) and six config
schemas with `schemaVersion: const 1`. `API_Specification.md` §2 requires strict, semantic validation ("validate date
ranges/min<=max", "reject whitespace-only mandatory strings", "unknown JSON properties rejected") and API-24 requires
JSON precision with a typed client. Runtime experiments for T01 (evidence §2.1) showed:
- `.NET` `JsonElement.TryGetDecimal("0.1000000000000000000000000000001")` returns `true` with `0.1`: digits beyond
  `decimal` precision are silently lost;
- PostgreSQL rejects `\u0000` in `jsonb` ("cannot be converted to text"): an unvalidated NUL becomes a 500;
- `JsonDocument` accepts duplicate members and keeps the last unless `AllowDuplicateProperties = false`;
- JavaScript `"kıl".toUpperCase() === "kil".toUpperCase()` is `true`, while .NET disagrees: case folding is not
  reproducible across server and UI.

The following are **not** clarifications because the canonical contract already requires them, and they are listed
only to show the boundary: duplicate JSON members are rejected before any value is read (JSON object members must be
unique for the "unknown/required" rules to be decidable; information would otherwise be lost); NUL and other
characters PostgreSQL or the recipient portal cannot safely hold are rejected before persistence (W01/Contacts text
policy, owner decision A of 2026-12-10, "reject, never remove"); min ≤ max and unique options (§2, UX BUS-12).

## Decision (five clarifications, each decided by the owner)

### C-1 Number bounds: at most 15 digits

| Aspect | Content |
|---|---|
| Existing contract | `NumberConfig.min`/`max`: `type: number`, no bounds; `scale` 0–6 |
| Proposed behaviour | A bound is decided on its **token text** (never via `double` or a lossy `decimal` conversion). After normalization to plain notation (exponent applied, leading integer zeros and trailing fraction zeros removed, `-0` → `0`), its integer digits plus fraction digits must not exceed **15**, and its fraction digits must not exceed 6. Otherwise 400 `VALIDATION_FAILED`, code `INVALID_FORMAT`, at the bound's path. Fraction digits greater than the field's `scale` → 422 (a relation between two values). |
| Rationale | Every decimal with at most 15 significant digits survives decimal → IEEE-754 double → shortest decimal, which is what `JSON.parse`/`JSON.stringify` do; so the TypeScript client (API-24) can never alter a stored bound. The limit also keeps every bound below 2^53 and inside `decimal` and PostgreSQL `numeric`. At scale *s*, the magnitude is below 10^(15−s) (scale 6: below 10^9). |
| Compatibility | Tightens schema-valid input; no client exists yet (T01 is the first implementation), so no stored data is affected. R02 answers use the same envelope (a separate R02 decision). |
| Alternative | Accept any decimal and let the UI round very long bounds: rejected (silent change of a stored value). Reject exponent notation: rejected (JavaScript prints ≥ 1e21 with an exponent; the envelope already excludes such magnitudes). |
| Consistency | The UI rule copy applies the same count on the typed string; the independent JSON Schema validator accepts these fixtures (schema-valid), and the fixture marks them "400 by ADR-020 C-1". |
| Tests | TM-18 (accepted values and canonical forms), TM-19 (16 digits, 31-digit token, `1e29`, `1e400`, the rounding token → 400, never rounded), TM-20 (scale relation 422), TM-21 (TypeScript round trip). |

### C-2 Integer-valued properties written as `1.0` or `1e0`

| Aspect | Content |
|---|---|
| Existing contract | `type: integer` (JSON Schema 2020-12: a number with a zero fractional part; `1.0` is an integer) |
| Options | (a) **accept** any token whose mathematical value is an integer within the bound (`1.0`, `1e0`, `100e-2`), canonicalized to `1`; (b) reject non-integer lexical forms (400 `INVALID_FORMAT`). |
| Recommendation | **(a) accept**: it follows the canonical schema exactly and is no tightening; the parser works on token text anyway, so the value is exact; the independent validator (`ajv`) agrees. Exponents are bounded by the same digit count before any value is materialized (no `1e1000000` expansion). |
| Compatibility | None (contract-faithful). Note: endpoints that bind integers through `ApiJson` (`NumberHandling.Strict`) reject `1.0`; this ADR applies only to `FieldInput`, which is parsed by its own parser. |
| Alternative | (b) consistency with `ApiJson`-bound DTOs at the cost of a tightening that a standards-conformant client could trip over. |
| Tests | TM-10 (`1.0`, `1e0`, `100e-2` → accepted as 1; `1.5` → 400 `INVALID`), TM-07 (`schemaVersion` `1.0` accepted as 1; `2`, `"1"`, missing → 400). |

### C-3 Year 0000 in date bounds

| Aspect | Content |
|---|---|
| Existing contract | `DateConfig.min`/`max`: `type: string, format: date` (RFC 3339 `full-date`; year `0000` is lexically valid) |
| Proposed behaviour | Strict `YYYY-MM-DD`, years **0001–9999**, real calendar dates (leap days checked), no sign, time or offset; year `0000` → 400 `INVALID_FORMAT`. |
| Rationale | `DateOnly` (and the proleptic calendar used by the platform) has no year 0; PostgreSQL would read `0000-01-01` as 1 BC (ambiguous). No requirement needs it. |
| Compatibility | Tightens one lexically valid value; no data exists. |
| Alternative | Represent year 0 with a custom type: complexity without a use case. |
| Consistency | UI date input uses the same pattern and year range; the independent validator accepts `0000-01-01`, so the fixture marks it "400 by ADR-020 C-3". |
| Tests | TM-22. |

### C-4 Carriage returns in `helpText`

| Aspect | Content |
|---|---|
| Existing contract | `helpText`: `type: string`, 0–2000 |
| Options | (a) reject CR (400); (b) **normalize** CR LF and lone CR to LF before the other checks, then count and store LF only. |
| Recommendation | **(b) normalize**: ordinary pasted multiline text is accepted; browsers already submit textarea values with LF; the stored and emitted form is deterministic. This is line-ending normalization, not character removal, so it is consistent with "reject, never remove" (every other control character is still rejected). |
| Compatibility | Accepts more than (a); the canonical form contains LF only. |
| Consistency | The UI applies the same normalization before counting; a fixture with CR LF expects its LF form. |
| Tests | TM-51 (CR, CR LF, LF all accepted and stored as LF; other C0/C1 controls 400). |

### C-5 Maximum number of reported validation errors

| Aspect | Content |
|---|---|
| Existing contract | `Problem.errors`: `maxItems: 100`; `FieldError.field` ≤ 200 characters |
| Proposed behaviour | A body that cannot be read (wrong content type, too large, invalid UTF-8, malformed JSON) reports **exactly one** error at `body` (the Contacts precedent). Otherwise at most **10** errors per response, in **canonical member order** (not input order), so the same invalid input always yields the same `errors[]`; when more exist, the first 10 are reported. The 422 stage runs only when the 400 stage found nothing. Unknown member names are never echoed: such errors are reported at the parent path. |
| Rationale | Bounded response size (no amplification), deterministic output for clients and tests, enough detail for an editor that also validates client-side. |
| Compatibility | Within `maxItems: 100`. Deviates from Contacts' one-error rule for field-level validation (Contacts has few fields; a 100-field template does not). |
| Alternative | One error per response (Contacts): simplest, but an editor round trip per mistake; 100 errors: larger responses for no user benefit. |
| Consistency | The consumer's request validator stops at 10 across all fields (obligation O-T02-3, O-K01-3). |
| Tests | TM-17, TM-43. |

## Consequences

- The server's requirement-field parser and rules implement exactly these clarifications; the UI rule copy and the
  shared fixtures encode them; fixtures that are schema-valid but rejected name the clarification they rely on.
- Equality for duplicates: option `value` by ordinal comparison after NFC; option `label` by ordinal comparison after
  NFC and trimming. No culture-sensitive case conversion is used anywhere (reproducible in the UI).
- Each later version of the field configuration (`schemaVersion` 2) needs its own ADR; version 1's meaning never
  changes, and stored version 1 data is never reinterpreted.
