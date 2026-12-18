# ADR-022: Publish-only template metadata precondition

- **Status:** **Accepted** (owner, 2026-12-18) with the T03 design revision 5
  (`998ef896f6090554ab3a1e667f9e9ff29fbf97c9`, baseline `main` `8b54b59`): the header, the atomic validation of both
  ETags, the idempotency binding of both original preconditions, CR-T03-01 and the removal of CR-W01-01. Implemented only
  as part of T03-T01. History: Proposed in T03 design revision 5.
- **Story:** T03 (OD-T03-1, owner decision of 2026-12-18: "Do not waive metadata concurrency protection … propose any
  necessary narrow API or ADR amendment explicitly").
- **Amends (on acceptance):**
  - the `publishTemplate` contract (`openapi.yaml`, `API_Specification.md`, `endpoint_catalog.csv`): one added required
    request header;
  - ADR-014 decision 4 and `API_Specification.md` §2 (:40), **for `publishTemplate` only**: "plus original precondition"
    reads "plus every original precondition of the operation". The fingerprint primitive, the store, the scope, the
    outcomes and replay semantics are unchanged; ADR-021 is unaffected (publish stays on the eager path).

## Context

- T02 §6.7 binds T03: publish must "also check the template version (or otherwise bind the description it
  snapshots)". The draft tag (`If-Match`, the contract's only precondition for `publishTemplate`) covers the fields only;
  name and description changes bump the **template** version, not the draft's (T02 save semantics).
- Rejected alternatives: two tags in one `If-Match` mean "any matches" (RFC 9110), not "all"; a composite draft tag that
  includes the template version would stale the portal's next field save after every rename; a request body would add
  body reading, a media type and admission to a body-less operation.
- `publishTemplate` has never been implemented and has no client (the portal gateway does not forward it).

## Decision

1. **Header.** `publishTemplate` requires `X-Template-If-Match`: the strong template tag (`EntityTag` kind `template`, as
   returned by `getTemplate`, `createTemplate`, `updateTemplateMetadata`, `archiveTemplate`). String 1–200; missing,
   empty or containing `*` → 428 `PRECONDITION_REQUIRED` at the endpoint filters (as `If-Match`); any value other than
   the current template tag → 412 `VERSION_MISMATCH`.
2. **Atomic check.** Both preconditions are compared in the handler after the template row (`FOR NO KEY UPDATE`, RS-40)
   and the draft row (`FOR UPDATE`, RS-41) are locked, in the order 404 → 412 (template) → 412 (draft) → 409 → 422; the
   template and version updates are conditional on the checked versions (0 rows → 412).
3. **Idempotency.** The fingerprint binds every original precondition: `If-Match` through ADR-014's existing input, and
   `X-Template-If-Match` as the operation's eager payload `{ "templateIfMatch": <value> }` (the request has no body). Same
   key with either precondition changed → 409 `IDEMPOTENCY_CONFLICT`; same key and both originals → replay before the
   current-state checks.
4. **Compatibility exception CR-T03-01.** Exactly one allowed oasdiff error (the new required header on
   `POST /workspaces/{workspaceId}/templates/{templateId}/draft/publish`, the exact message captured from a real
   `check_openapi_breaking.sh` run), exact base and candidate SHA-256, applicable only to the T03-T01 pull request; any
   change to `openapi.yaml` on `main` before that merge requires re-pinning and owner re-approval. Following CR-W01-01's
   lifecycle ("remove this file in the next change to the API contract"), the T03-T01 pull request removes CR-W01-01 and
   its `LIMIT_EXEMPTIONS` entry and updates the pinned repository tests accordingly.

## Consequences

- The published version's name and description are exactly what the publisher saw; a concurrent metadata change makes
  publish 412 and the client re-reads.
- T02 save semantics and every T02 ETag are unchanged.
- The portal gateway (T03-T02) forwards a single strong `X-Template-If-Match` for `templates.publish` only (never through
  the shared request-header list).
- Clients must resend identical header values on a retry after a lost response; after a 412 the reservation is dropped,
  so a retry with the same key and refreshed tags runs as a new operation.
