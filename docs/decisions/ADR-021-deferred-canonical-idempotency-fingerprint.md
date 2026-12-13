# ADR-021: Deferred canonical idempotency fingerprint for field-carrying creates

- **Status:** Proposed (T02 design revision 4, final commit, 2026-12-12). The owner prefers this direction over a raw-body
  fingerprint (OD-T02-5 direction, 2026-12-12) but has **not** accepted it; nothing is implemented until the complete
  text and its implementation consequences are accepted explicitly.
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

1. **Deferred digest slot.** `IdempotencyRequest` gains a second construction path: the key plus a request-scoped,
   write-once `FingerprintSlot` that holds exactly 32 bytes once filled. The eager path (key plus digest) is unchanged
   and remains the default for every existing command.
2. **Who fills it.** A command that uses the slot implements a marker interface exposing its `FingerprintSlot`. Its
   registered FluentValidation validator fills the slot. A registration test proves that every such command has exactly
   one filling validator.
3. **What is hashed (length-prefixed fields, as `IdempotencyFingerprint.Compute`):** the domain-separation tag
   `canonical-v1`; the operation; the route resource; the canonical envelope members (`name`, `description` after the
   template text policy; an absent `description` and `""` both store an omitted description and are encoded identically,
   so they are the same request); the canonical field strings of the successful outcome **in array order**; the original
   `If-Match` (empty for `createTemplate`). A permuted array with identical positions is a different request (409, not a
   replay); equivalent numeric lexemes (`1.50`/`1.5`) and reordered members inside a field are the same request.
4. **When the codec finds a relation (422) problem** there is no canonical form: the validator writes a digest over the
   raw `fields` bytes under the tag `raw-v1`, which can never equal a `canonical-v1` digest. A 400 never reaches the
   slot (validation fails first).
5. **Lifetime.** Only the 32-byte digest survives the validator; the outcome is dropped when the validator returns,
   exactly as today. No canonical payload is retained for fingerprinting.
6. **Reading.** `IdempotencyBehavior` reads the digest when it reserves. An unfilled slot fails closed: 500
   `INTERNAL_ERROR`, no reservation, no handler. A second write to a filled slot is a defect and fails closed (500).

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
| Stable fingerprint scope and request binding | the scope is unchanged (audience, actor digest, authorized workspace, operation, key); the digest binds the operation, route resource, canonical body and original `If-Match` |
| Validation and error precedence | unchanged: 400 before any reservation; 422 (raw-v1 digest) reserves, then the handler fails and the reservation rolls back |
| Stale preconditions and replay | the original `If-Match` is in the digest; an identical retry after the ETag advanced replays the receipt's resource in its current state; a different `If-Match` is a different fingerprint (409) |
| Atomic reservation, effect, receipt, outbox | unchanged (F04-T04): reservation, business rows, receipt and outbox rows share the tenant transaction |
| Validator outcome non-retention | unchanged; MEM-1 weak-reference test, with a control that retains the outcome |
| No canonical payload retained for fingerprinting | only 32 bytes survive |
| No database connection held during hashing | the validator runs before `TransactionBehavior` opens the unit of work; the hash is incremental over strings already produced by the parse |
| F04-T04 and ADR-014 compatibility | `PostgresIdempotencyStore`, `messaging.idempotency_requests`, outcomes and the replay window are untouched; only the digest's origin changes for opted-in commands |
| Existing consumers unchanged | every existing idempotent command keeps the eager path; a contract test asserts their digests are byte-identical before and after |

## Consequences

- Semantic replays for `createTemplate`; two `ParseList` calls per fresh request (validator, handler), one per replay.
- A small change to a shared building block (`IdempotencyRequest`, `IdempotencyBehavior`, a marker interface), owned by
  this ADR and reviewed as HIGH.
- **Tests** (T02-T01): `1.50`/`1.5` and reordered members replay; changed body, changed `If-Match` or permuted array →
  409; `raw-v1` never equals `canonical-v1`; unfilled slot → 500 with no reservation; second write → 500; existing
  commands' digests unchanged; negative control: a raw-byte digest fails the equivalence tests.

## Alternatives

- **Canonical at the endpoint:** a third parse before workspace authorization (rejected, SR-m2).
- **Canonical in a separate stage inside the pipeline:** a third parse while the tenant unit of work holds a pooled
  connection (rejected).
- **Raw-body digest, documented:** no primitive change, but a documented exception to API §2 :40 and a client-visible
  difference (a re-encoded retry gets 409). The fallback if this ADR is not accepted.
- **Handler-output digest:** incompatible; the reservation precedes the handler.
