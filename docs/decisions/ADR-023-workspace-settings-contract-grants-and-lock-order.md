# ADR-023: Workspace settings — retention nullability, narrowed grants, lock order and the workspace tag

- **Status:** **Accepted** (owner, 2026-12-19) with the W02 design revision 3
  (`ef4cfb803b4c36c31a3b81c28f103224a18db3de`, baseline `main` `320458a`) and its clarifications (`W02.md` §12);
  decision 8 added by owner decision the same day (W02-T01 security review H-1). Implemented by W02-T01.
- **Story:** W02 "Workspace ayarları" (OD-W02-1 to OD-W02-7).
- **Amends:** `openapi.yaml` `SettingsView.retentionDays` (compatibility exception CR-W02-01); ADR-015 §3's W02 grant row
  and Amendment A9's D-23 ("W02 must keep this composition"); `API_Specification.md` and `endpoint_catalog.csv` texts of
  `createWorkspace`, `updateWorkspace`, `getWorkspaceSettings`, `updateWorkspaceSettings`. CR-T03-01 is retired (its
  lifecycle: removed by the next contract change). Decision 8 supersedes in part the W04 and H04 scope amendments
  (`dependency_amendments.csv`) and C01 §5.3/§10.4.

## Decisions

1. **Retention (OD-W02-1).** `SettingsView.retentionDays` stays required but becomes `integer (1–3650) or null`; null means
   "not configured" (PRD/SAD D-03 open; ADR-015 A9.2 D-3). It is read-only in W02 (`SettingsUpdate` has no such member).
   D-03 remains unresolved. CR-W02-01 allows exactly the three resulting oasdiff findings
   (`response-property-became-nullable`), one per operation returning the shared `SettingsView`: `getWorkspaceSettings`,
   `updateWorkspaceSettings` and P01's `updateRetention` (never implemented, no client).
2. **Default reminder policy (OD-W02-2).** `workspace.settings.default_reminder_policy_id uuid NULL`, no foreign key,
   CHECK nil-free UUIDv7. Until N02 provides validation only null is accepted; an id is 422 `DOMAIN_VALIDATION_FAILED`
   `{defaultReminderPolicyId: INVALID}`, the same answer for every id. **N02 obligation:** validation through a narrow port
   declared in `Workspaces.Contracts` and implemented by Automation (dependency inversion; Workspaces never references
   Automation); an unknown id and another workspace's id get the same answer; N02/K01 resolve a removed default at use.
   No reminder infrastructure is added by W02.
   **Pointer (owner, 2026-12-24, ADR019-T01 OD-4):** ADR-019 §2.5.1 prevails over the words "declared in
   `Workspaces.Contracts` and implemented by Automation": only the module that declares a port implements it. N02's HIGH
   design chooses a form that complies. The rest of this decision stays binding until that design is approved.
3. **Settings locale (OD-W02-3).** `updateWorkspace.locale` changes `workspace.workspaces.locale` only;
   `workspace.settings.locale` is untouched and no story reads it before a contract exposes it with a defined meaning.
4. **Grants (OD-W02-7).** Runtime role `docrelay_app`, column level: `workspace.workspaces` UPDATE `(name, locale,
   time_zone, version, updated_at)`; `workspace.settings` UPDATE `(default_access_policy, default_reminder_policy_id,
   version, updated_at)`. Billing country, its verification and the currency stay with the billing flow (narrower than
   ADR-015 §3's W02 row, which this supersedes). No DELETE; RLS unchanged (`tenant_scope`). Every other column fails closed
   on a tracked EF update.
5. **Lock order (binding on W03, W04, P01 and any later writer).** registry → membership → settings. An operation skips
   locks it does not need but never takes them out of order. The registry is locked `FOR NO KEY UPDATE` (never
   `FOR UPDATE`: child inserts take `KEY SHARE`); the caller's membership `FOR SHARE` on the membership row only (never a
   joined `FOR SHARE` that would also lock the registry); the settings row `FOR NO KEY UPDATE`. An ownership transfer
   (W03/W04) takes the registry first, as the Database Design rule ("transfer workspace row lock altında") already says.
6. **Workspace tag (OD-W02-6).** The workspace `ETag` binds the registry version and the caller's membership **id and
   version** (shared `EntityTag` helper: resource type `workspace`, business audience, variant = membership id and
   version). Every producing path (create, get, update) and the `If-Match` comparison use it. Tags issued before W02 are
   stale and get the existing 412 semantics. Supersedes D-23's "W02 must keep this composition".
7. **Criterion 2 (OD-W02-5).** W02 proves that each settings or workspace write changes only its own row plus one audit
   intent, and that no module can read workspace settings, time zone or locale after a request is created (no Contracts
   port exposes them; foreign DbContext access is forbidden by the architecture tests). **Binding on K01:** a collection
   materializes the applicable defaults when it is created (`collections.time_zone`, `access_policy`,
   `recipient_locale`, the reminder default and retention per the reference schema); once activated, no collection, link,
   reminder, delivery or retention path reads workspace settings, time zone or locale; any future Workspaces port exposing
   settings is creation-time only. The collection-level invariant is **not** verified by W02; K01 must prove it.

8. **Supersession of the 2026-12-10 registry rule (owner decision, 2026-12-19, W02-T01 security review H-1).** The W04 and
   H04 scope amendments (`dependency_amendments.csv`) and C01 §5.3/§10.4 said "never grant `docrelay_app` UPDATE or
   row-lock privileges on `workspace.workspaces`", and let H04's status change run "in any order relative to membership
   rows". Superseded as follows; everything else in those obligations stays binding:
   - `docrelay_app` may UPDATE exactly the five columns of decision 4 and **never `status`** (nor billing, slug or region).
     No runtime role can change a workspace's status under a running mutation, which is what the C01 accepted limitation
     relied on; the DB-CAT-02 tripwire now pins exactly that and the five columns.
   - A registry row lock is taken only `FOR NO KEY UPDATE` (compatible with every tenant foreign-key `KEY SHARE`), never
     `FOR UPDATE`, `DELETE` or a key-changing update. Every row lock is raw SQL, so a new one is caught by the reviewed
     raw-SQL inventory test (`Runtime_raw_sql_matches_the_reviewed_inventory_exactly`).
   - **W04 and H04 follow decision 5**: the registry first, then memberships (H04's status change and any transfer lock or
     update the registry row before touching a membership row); "in any order" no longer holds. H04 adds the deadlock test
     against `updateWorkspace` (LK-1 is the transfer-shaped precedent).

## Consequences

- W01's workspace tags become stale once (development only; no production clients).
- The runtime role can now lock registry rows (it holds a column UPDATE grant); the tests that pinned "the runtime role
  cannot lock the registry" change on purpose.
- Four raw-SQL inventory rows (RS-47 to RS-50).
