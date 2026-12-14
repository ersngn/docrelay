# ADR-021: Deferred canonical idempotency fingerprint for field-carrying creates

- **Status:** **Accepted** (owner, 2026-12-14): the corrected revision-6 text and option B′ (OD-T02-5), on the reviewed
  T02 design `f8b0c35b6337bb3fcde249c8ec57d89d39cab42e` and the verified `main` baseline
  `b0368ffa551465ed3f0f7cd124aaed2a9ca7d390` (automatic push CI run 49106803505). Recorded in the local T02 design
  branch (`task/T02-template-library-design-r7`) together with an editorial alignment of two summary statements with
  decision 5 (no behaviour change). **Implemented only as part of the authorized T02 implementation (T02-T01), never
  independently;** until then nothing is implemented. History: Proposed in T02 design revisions 4–6.
- **Story:** T02 (O-T02-5, `createTemplate`). Any later use (for example K01) needs its own owner decision.
- **Amends (on acceptance):** ADR-014 decision 4, the fingerprint input of the idempotency primitive only. The behavior
  order, the store (F04-T04), the scope, the outcomes, replay semantics and the `IIdempotentHandler` contract are
  unchanged.

## Context

- ADR-014 decision 4 and `API_Specification.md` §2 (:40) fingerprint "the canonical request body and route fingerprint
  plus original precondition", scope the key by audience, actor, workspace, operation and key, and require
  "authorize before replay; identical retry may succeed after original ETag advances; same key different payload
  returns 409; atomic DB reservation, side effect + receipt/outbox".
- Today `IdempotencyKeys.Create` (Endpoints) builds `IdempotencyRequest` at the endpoint from
  `JsonSerializer.SerializeToUtf8Bytes(payload)`; `IdempotencyRequest`'s constructor requires the 32-byte digest.
- For `createTemplate`, the canonical form of `fields` exists only after `IRequirementFieldCodec.ParseList`
  (ADR-020). Re-serializing the bound `fields` slice is a base64 copy of the raw bytes (up to about 22 MB for a maximal
  body) and is **not** canonical: `1.50` and `1.5`, or reordered members, give different digests.
- The validator already calls `ParseList` (T01 §5.3 step 3) after authorization and before the tenant unit of work
  opens; its outcome must be unreachable before the handler parses (O-T02-8).

## Decision (proposed)

1. **Deferred digest slot.** `IdempotencyRequest` gains a second construction path: the operation, the key and a
   request-scoped `FingerprintSlot`. The eager path (operation, key and a 32-byte digest) is unchanged and remains the
   path of every existing command. In slot mode the existing public `Fingerprint` property is not available (it
   throws `InvalidOperationException`), and the record's generated `PrintMembers`/`ToString` are overridden so that
   neither prints or reads the digest; no member of `IdempotencyRequest` returns memory over the slot's buffer (rev. 6).
2. **Who fills it.** A command that uses the slot implements a marker interface exposing its `FingerprintSlot`. Its
   registered FluentValidation validator fills the slot. A registration test proves that every such command has exactly
   one filling validator. **The opt-in is limited to `createTemplate`**; `createTemplateDraft` (no body) keeps the eager
   path with an empty payload, and any other use needs its own owner decision.
3. **The slot is write-once and owns its bytes (rev. 6).**
   - It holds a private 32-byte array allocated by the slot itself. `TryFill(ReadOnlySpan<byte> digest)` copies exactly
     32 bytes into it; the caller's array is never stored, so a later change to the caller's buffer cannot change the
     digest.
   - The state changes once: a fill claims the slot with an atomic compare-and-exchange Empty → Writing, copies the 32
     bytes, then publishes Filled with a release write; a reader accepts only Filled. A concurrent second fill therefore
     cannot interleave with the first, and no reader sees a partial digest. A second
     `TryFill`, or a fill of a length other than 32, returns `false`; the validator treats that as a defect: it throws
     (`InvalidOperationException`), which the existing exception handling maps to 500 `INTERNAL_ERROR` (it is not a
     FluentValidation failure, so it can never become a 400).
   - Reading never exposes the buffer: `TryCopyTo(Span<byte> destination)` copies the digest out; no member returns an
     array, `Memory<byte>` or `ReadOnlyMemory<byte>` backed by the slot's buffer (so `MemoryMarshal.TryGetArray` cannot
     reach it). `IdempotencyBehavior` copies the digest once and passes that copy to the store.
   - Reading an unfilled slot returns `false` and `IdempotencyBehavior` fails closed (500, no reservation, no handler).
4. **What is hashed: exact inputs (rev. 6).** Both paths use the existing `IdempotencyFingerprint` encoding: SHA-256 over
   a sequence of fields, each written as its byte length (4 bytes, big-endian, signed 32-bit, as `AppendField`)
   followed by its bytes. Text is UTF-8 without a byte-order mark; the route resource is the authorized workspace id in
   the `D` format, lower case (the format `IdempotencyKeys.Create` callers use today).

   | # | `canonical-v1` (the codec outcome has no problem) | `raw-v1` (the codec outcome has relation (422) problems only) |
   |---|---|---|
   | 1 | the ASCII tag `canonical-v1` | the ASCII tag `raw-v1` |
   | 2 | the operation `CreateTemplate` | the same |
   | 3 | the route resource | the same |
   | 4 | the original `If-Match` exactly as the eager path normalizes it: `Preconditions.Read(request)?.IfMatch ?? ""` (multiple header values joined with `", "`, trimmed, a wildcard `*` read as empty). `createTemplate` has no `If-Match` filter, so a stray header is bound in this normalized form (a different stray value is a different request, 409) | the same |
   | 5 | the canonical `name` (after the OD-T02-14 policy) | the same (envelope members are valid on this path: any envelope problem fails validation, decision 5) |
   | 6 | the canonical `description`; absent and `""` are both the empty field, because both store an omitted description | the same |
   | 7 | the number of fields `n`: `AppendField` over its 4-byte big-endian encoding, that is the length prefix `00 00 00 04` followed by n in 4 bytes | the exact received bytes of the `fields` member value, from its `[` through its `]`, read from the request buffer without re-encoding |
   | 8 … 7 + n | the canonical field string of `fields[i]` for i = 0 … n − 1, **in array order** | – |

   - **Binding:** the operation, the route resource, the envelope and the original precondition are bound on **both**
     paths; the fields are bound by their canonical strings (canonical-v1) or by their exact bytes (raw-v1).
   - **Equivalence:** a permuted array with identical positions is a different request (409, not a replay); equivalent
     numeric lexemes (`1.50`/`1.5`) and reordered members inside a field are the same request (canonical-v1).
   - **Unambiguous encoding:** every field is length-prefixed and the field count is explicit, so no two different
     inputs of the same path have the same encoding (for example `["ab","c"]` and `["a","bc"]`, or a description that
     ends where a field begins).
   - **Domain separation:** field 1 differs between the paths, so a canonical-v1 input and a raw-v1 input are never the
     same byte sequence. Their digests can therefore be equal only through a SHA-256 collision; the tags make such an
     equality computationally infeasible, **not mathematically impossible**. The same holds against the eager encoding
     (its first field is an operation name, never a tag; in any case the store compares digests only within one scope,
     and the scope includes the operation).
   - **No retained payload, no extra parse:** the validator's own `ParseList` outcome is hashed incrementally while the
     outcome is still alive; each canonical string is encoded to UTF-8 through a pooled buffer in bounded chunks after
     `GetByteCount` gives its length prefix, so hashing allocates nothing proportional to the payload and no copy of the
     canonical payload exists. The raw-v1 field 7 is hashed directly from the request buffer.
5. **Status semantics (rev. 6).**
   - **A validator failure never reserves.** Any problem the validator reports (envelope problems, codec
     `InvalidRequest` problems, and any 422 the OD-T02-14 metadata policy may report for `name` or `description`)
     fails validation; the pipeline stops before `TransactionBehavior`, so no unit of work, no reservation and no slot
     read exist. The validator does not fill the slot on this path. In particular, a 400 never reserves.
   - **Only handler-classified 422s reserve, then roll back.** Codec relation problems (raw-v1; the validator passes
     them on so that 404 → 412 → 409 keep precedence) and list-rule problems (canonical-v1; found by the handler) reserve under the request's digest inside the tenant unit of
     work; the handler then returns the 422 failure after the 404 → 412 → 409 checks; `IdempotencyBehavior` abandons the
     reservation and `TransactionBehavior` rolls the unit of work back. No receipt is ever stored for a 422, so a
     corrected retry with the same key executes (IDM-4). Because a 422 never commits, a raw-v1 digest is never visible
     to another transaction; it can only meet a committed canonical-v1 digest (409 `IDEMPOTENCY_CONFLICT`) or wait on an
     uncommitted reservation of the same key (409 `OPERATION_IN_PROGRESS` on the 5 s lock timeout), exactly as today.
6. **Lifetime.** Only the 32-byte digest survives the validator; the outcome is dropped when the validator returns,
   exactly as today. No canonical payload is retained for fingerprinting.
7. **Reading.** `IdempotencyBehavior` copies the digest out of the slot when it reserves. An unfilled slot fails closed:
   500 `INTERNAL_ERROR`, no reservation, no handler. A second write to a filled slot is a defect and fails closed (500).
8. **Existing consumers (rev. 6).** The eager constructor, `IdempotencyFingerprint.Compute`, `IdempotencyKeys.Create`,
   the store, its schema (`messaging.idempotency_requests`, the 32-byte `request_hash`) and every existing caller are
   unchanged; the bytes every existing command passes to the store stay byte-identical (golden-digest test).
9. **No connection, no extra parse (rev. 6).** The slot is filled during validation, which runs after authorization and
   before `TransactionBehavior` opens the tenant unit of work; hashing opens no connection and invokes no `ParseList`
   beyond the validator's own call. A fresh request still parses twice (validator, handler) and a replay once.

## Pipeline order before and after (unchanged order; only the digest source moves)

| Step | Before (today) | After (this ADR, `createTemplate` only) |
|---|---|---|
| Endpoint | body read; `IdempotencyRequest` with the digest of the re-serialized payload | body read (C-9); `IdempotencyRequest` with the key and an empty slot |
| 1. Authorization | authorizer; `WorkspaceScope.Enter` | unchanged |
| 2. Validation | validator `ParseList`, outcome dropped | validator `ParseList`; **digest written to the slot**; outcome dropped |
| 3. Transaction | tenant unit of work opens (a pooled connection is taken) | unchanged |
| 4. Idempotency | reserve with the digest: `Reserved` / `Replay` / `Conflict` / `InProgress` | reserve with the slot's digest; unfilled → 500 |
| 5. Handler | `ParseList`, rules, persistence, audit outbox row | unchanged |
| 6. Idempotency (after the handler) | `CompleteAsync` writes the receipt | unchanged |

## Required properties and how each is met

| Property | How |
|---|---|
| Authorization before replay | unchanged: `IdempotencyBehavior` runs after `AuthorizationBehavior`; a replay also runs the in-transaction membership guard (C01 §5.5) |
| Canonical numeric and property-order equivalence | the digest covers the codec's canonical strings (ADR-020 C-1, C-2 canonical numbers; canonical member order) |
| Stable fingerprint scope and request binding | the scope is unchanged (audience, actor digest, authorized workspace, operation, key); on both paths the digest binds the operation, route resource, envelope and original `If-Match`, and the fields canonically (canonical-v1) or byte-exactly (raw-v1); exact inputs in decision 4 |
| Validation and error precedence | unchanged (decision 5): any validator failure, a 400 or a validator-classified 422, never reserves and leaves the slot unread; only handler-classified 422s (codec relation problems with the raw-v1 digest, list-rule problems with the canonical-v1 digest) reserve, then the reservation is abandoned and the unit of work rolls back; no receipt |
| Stale preconditions and replay | the original `If-Match` is in the digest; an identical retry after the ETag advanced replays the receipt's resource in its current state; a different `If-Match` is a different fingerprint (409) |
| Atomic reservation, effect, receipt, outbox | unchanged (F04-T04): reservation, business rows, receipt and outbox rows share the tenant transaction |
| Validator outcome non-retention | unchanged; MEM-1 weak-reference test, with a control that retains the outcome |
| No canonical payload retained for fingerprinting | only 32 bytes survive, in a slot that owns and never exposes its buffer (decision 3) |
| No database connection held during hashing; no extra parse | the validator runs before `TransactionBehavior` opens the unit of work; the hash is incremental over strings already produced by the validator's own parse, through a bounded pooled buffer (decision 4) |
| F04-T04 and ADR-014 compatibility | `PostgresIdempotencyStore`, `messaging.idempotency_requests`, outcomes and the replay window are untouched; only the digest's origin changes for opted-in commands |
| Existing consumers unchanged | every existing idempotent command keeps the eager path; a golden-digest test asserts their digests are byte-identical before and after (decision 8) |

## Consequences

- Semantic replays for `createTemplate`; two `ParseList` calls per fresh request (validator, handler), one per replay.
- A small change to a shared building block (`IdempotencyRequest`, `IdempotencyBehavior`, a marker interface), owned by
  this ADR and reviewed as HIGH.
- **Tests** (T02-T01; T02.md §12.2 IDM-1 to IDM-6 and §21.7 IDM-7 to IDM-9):
  - `1.50`/`1.5` and reordered members replay; changed body, changed `If-Match` or permuted array → 409;
  - encoding: each bound input (operation, resource, `If-Match`, `name`, `description`, each field, the field count,
    the raw `fields` bytes) changed alone gives a different digest on its path; `["ab","c"]` versus `["a","bc"]` differ;
    absent and `""` description give the same digest; for a corpus, the canonical-v1 and raw-v1 encodings differ in
    field 1 and the digests differ (the test asserts inequality for the corpus; it does not claim a proof);
  - slot: unfilled → 500 with no reservation; second fill → 500; a fill of the wrong length refused; the caller's array
    changed after the fill leaves the digest unchanged; a copy taken by a reader changed afterwards leaves the slot
    unchanged; no public member of the slot or of `IdempotencyRequest` (including `ToString`/`PrintMembers` and the
    slot-mode `Fingerprint`, which throws) exposes the buffer (API surface test, and `MemoryMarshal.TryGetArray` on
    every exposed memory value fails); two concurrent fills: exactly one succeeds;
  - `If-Match`: absent, a stray value, multiple values and `*` on `createTemplate` follow the decision 4 normalization;
  - status: any validator failure (a 400 or a validator-classified 422) leaves the reservation table untouched and the
    slot unread; a handler-classified 422 (raw-v1 and canonical-v1) leaves no
    reservation and no receipt after rollback; a corrected retry with the same key gives 201;
  - existing commands' digests unchanged (golden digests computed on `b0368ff` for fixed inputs);
  - `ParseList` called twice per fresh request and once per replay; no tenant unit of work active and no data-source
    connection opened between the start and the end of the fill;
  - negative controls: a raw-byte digest fails the equivalence tests; a slot that stores the caller's array fails the
    mutation test; a slot exposing `ReadOnlyMemory<byte>` over its buffer fails the surface test; an encoding without
    the length prefix or the field count fails the ambiguity test; a raw-v1 encoding without the envelope or `If-Match`
    fails the binding test.

## Alternatives

- **Canonical at the endpoint:** a third parse before workspace authorization (rejected, SR-m2).
- **Canonical in a separate stage inside the pipeline:** a third parse while the tenant unit of work holds a pooled
  connection (rejected).
- **Raw-body digest, documented:** no primitive change, but a documented exception to API §2 :40 and a client-visible
  difference (a re-encoded retry gets 409). The fallback if this ADR is not accepted.
- **Handler-output digest:** incompatible; the reservation precedes the handler.
