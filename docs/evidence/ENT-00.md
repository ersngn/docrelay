# ENT-00 — Fail-closed entitlement port (NoEntitlementQuery default): design note

- **Item:** ENT-00, an ADR-015 amendment `new_item` (`docs/backlog/dependency_amendments.csv`), not a `stories.csv` story.
  Definition: ADR-015 §7 ("Billing separation and fail-closed entitlements"), §10.37, §11 and Amendment A9.5 (D-11).
- **Authorization:** owner directive "C01 Closure and ENT-00 Architecture & Design" (2026-12-11): architecture and
  design only. No application code before the owner approves this design.
- **Risk level:** HIGH (§3).
- **Branch / baseline:** `task/ENT-00-entitlement-port`, from `main` `9df9dac` (the merge of PR #52).
- **Status:** design revision 1, before the architect review. Not approved, not implemented, not complete.

## 1. Closure gate and eligibility (verified 2026-12-11)

| Check | Result |
|---|---|
| PR #52 (C01 completion record) | merged by the owner as `9df9dac`; tree equal to the approved head `a6e5645` |
| Post-merge `main` CI | push run 48651892262 on `9df9dac`: `CI gate` green (documentation tier; the classifier selected no code job) |
| C01 recorded | `progress.json` `completed.C01` (merge `15a66b6`, evidence `docs/evidence/C01.md` §20) |
| Amendments | C01, K01, W04 and H04 scope amendments unchanged; D01-T04 and G01-T04 open |
| ENT-00 prerequisites | `depends_on` = F03, complete in `progress.json`. GATE-ADR015 is approved in `amendment_progress.json`, and ADR-015 is Accepted |
| Selector | `backlog.py show ENT-00` → "unknown story" and `backlog.py next` → D01, the known defect (amendment items are invisible to it). `check_dependency_plan.py` reports the order `… W01 → C01 → ENT-00 → T01 …` |

## 2. Governance disposition

- **The `Proposed` status is not a gate.** ENT-00's `status` column says `Proposed`. Every ADR-015 amendment row was
  written as `Proposed`. W00, F04-T04 and I01-T04 were implemented under the accepted ADR-015 and the approved
  GATE-ADR015 while their rows still said `Proposed`. Each row moved directly to `Completed` in its completion record
  (commits `176646c`, `2da076d`, `aad9e58`).
- **Validator:** `check_dependency_plan.py` reads `status` only for the F03 scope amendment.
- **Conclusion:**
  - The accepted ADR-015 plus the owner's directive is the authorization.
  - No separate approval or status transition is required before implementation, and none is made here.
  - At completion:
    - the item is recorded in `amendment_progress.json` `completed` (ADR-015 §11), not in `progress.json`;
    - the row becomes `Completed`;
    - this evidence must contain the phrase `§10.37 PLAN_RESTRICTED`, which the validator enforces (`REQUIRED_EVIDENCE_PHRASES`).
  - (Owner decision OD-5 confirms this.)
- **Tracking:**
  - **Structure:** one amendment item and one PR.
  - **Internal work packages:** WP1 design (this note), WP2 contracts and default provider, WP3 verification and evidence.
    These are planning labels, not canonical task IDs.
  - Amendment items have no rows in `technical_tasks.csv`, and no schema change is proposed.

## 3. Risk: HIGH

Under `DEVELOPMENT_WORKFLOW.md` §2, ENT-00 adds a cross-module contract that seven later stories rely on (an
authorization-like policy port), and it concerns billing. Both are HIGH criteria. It adds no migration, grant, route
or public error code.

## 4. Existing architecture (inventory at `9df9dac`; no change made)

| Area | Exact reference | Relevance |
|---|---|---|
| Billing.Contracts | `src/Modules/Billing/DocRelay.Billing.Contracts/` (`AssemblyReference` only; empty csproj) | No entitlement type exists. ADR-012 dependency rule: Contracts → nothing (`DependencyRules.IsAllowed`, `Layer.Contracts => false`) |
| Billing.Application / Domain | `AssemblyReference` only | Unused by ENT-00 |
| Billing.Infrastructure | `BillingModule : IModule` (`AddDocRelayPersistence`, `AddTenantDbContext<BillingDbContext>`); `BillingDbContext`; migration `20261128213525_InitialSchema` creates only the `billing` schema (`010_module_schema.up.sql`), pinned in `MigrationHistoryTests` | The default provider is registered here. No table is needed |
| Billing.Endpoints | `BillingEndpoints : IEndpointModule`, no routes | Unchanged |
| Composition | API: `src/Hosts/DocRelay.Api/ApiModuleCatalog.cs` (`Modules`, `Endpoints`). Worker: `src/Hosts/DocRelay.Worker/WorkerHost.cs` (`Modules`). Both include `BillingModule` | The port resolves in both hosts |
| Dispatcher and pipeline | `BuildingBlocks/Application/Cqrs/Dispatcher.cs`; order fixed in `CqrsServiceCollectionExtensions.PipelineOrder`: `AuthorizationBehavior` → `ValidationBehavior` → `TransactionBehavior` → `IdempotencyBehavior` → handler | ADR-015 places the port in Billing.Contracts; BuildingBlocks may not reference a module, so a pipeline behavior cannot call it (§6.3) |
| Authorization | `BuildingBlocks/Application/Security/Authorization.cs`: `AuthorizationBehavior`, `IRequestAuthorizer<T>`, `AuthorizationDecision.AllowWorkspace` (the only `WorkspaceScope.Enter` caller) | Runs before any transaction; 401, 404, 403 |
| Tenant scope | `IWorkspaceScope` / `WorkspaceScope` (`BuildingBlocks/Application/Tenancy`) | The authorized workspace, entered only after authorization |
| Transaction | `ITenantUnitOfWork` (`TenantUnitOfWork.cs`: `IsAvailable`, `IsActive`, `ExecuteAsync`); `TransactionBehavior` commits a success `Result` and rolls back a failure `Result` or an exception; module DbContexts join it through `TenantScopeInterceptor` (`AddTenantDbContext`) | The check runs inside this transaction. A future B01 provider reading `BillingDbContext` joins the same transaction, under RLS |
| In-transaction membership re-check | `Workspaces.Contracts.IWorkspaceMembershipGuard.RevalidateWriteAsync` (RS-37 share lock); used by `Contacts.Application.Contacts.ContactWriter.GuardAsync` | Precedent: a cross-module Contracts port, called explicitly first in each handler, failing closed without an active unit of work |
| Idempotency | `BuildingBlocks/Application/Idempotency/Idempotency.cs` `IdempotencyBehavior` (Reserve → Replay / Conflict / InProgress / Reserved; success → `CompleteAsync`; failure → `AbandonAsync`); `PostgresIdempotencyStore` (reservation in the same tenant transaction) | A failure `Result` (including `PLAN_RESTRICTED`) leaves no reservation and no receipt; a replay runs `ReplayAsync` only |
| Errors | `ErrorCodes.PlanRestricted = "PLAN_RESTRICTED"`; `ProblemCatalog.Statuses[PlanRestricted] = 409`; `docs/api/error_catalog.json` (tr "Paket bu işlemi desteklemiyor.", en "Plan does not permit this operation."); `ProblemMessages.resx` / `.tr.resx`; OpenAPI 409 responses of the nine gated operations | **No contract change is needed** |
| Audit and outbox | `BuildingBlocks/Application/Messaging/Messaging.cs` `IOutbox`; `AuditRequested` intents (Contacts precedent) | The probe's observable effect |
| Test hosts | `tests/DocRelay.IntegrationTests/Api/TestApiHost.cs` (maps `ApiModuleCatalog.Endpoints` plus the test-only `PipelineProbeEndpoints`; options `realAuthentication`, `realTenantPersistence`, `afterComposition`); `Identity/SessionTestKit.cs` (real sessions, real PostgreSQL, durable idempotency) | The probe is mapped here only |
| Architecture tests | `DependencyRules.cs` / `DependencyRulesTests.cs` (already expects `Collections.Application → Billing.Contracts`); `IlCalls.cs` (IL call sites, used by `ContactsArchitectureTests.ARCH_02`); `WorkspaceBootstrapGuardrailTests` (§10.36: Workspaces references no Billing assembly) | Reused for ENT-00 guardrails |
| W01 §10.37 W01 part | `WorkspaceBootstrapTests.S10_37_W01_part_no_plan_gated_operation_becomes_reachable_after_creating_a_workspace` (the nine operations derived from `openapi.yaml`; all 404) | Must stay green: ENT-00 routes no gated operation |
| Validator | `scripts/check_dependency_plan.py` `plan_gated_stories()` (derived from `API_Specification.md`), ENT-00 ordering, `REQUIRED_EVIDENCE_PHRASES["ENT-00"]` | Unchanged |
| Existing entitlement code | none (`grep` for `Entitlement` in `src/`: no type) | — |

**Canonical data model (not used by ENT-00):**
- `Database_Design.md` `billing.entitlements` (limits and a feature snapshot) and `billing.usage_accounts`;
- SAD §11 (reserve, commit and release quotas).

Both belong to B01. ENT-00 adds no table.

## 5. Requirement traceability

| # | Requirement (ADR-015 §7, §10.37, A9.5) | Design element | Verification |
|---|---|---|---|
| R1 | `IEntitlementQuery` in Billing.Contracts | §6.1 | ARCH-E1, unit tests |
| R2 | `EntitlementDecision` in Billing.Contracts | §6.1 | U-02 |
| R3 | Dependency-free Contracts types (plain interfaces count, ADR-012 §2 as clarified by ADR-015 §7) | §6.1; no reference added to the Contracts csproj | existing `DependencyRulesTests`; ARCH-E1 |
| R4 | Billing.Infrastructure registers the default `NoEntitlementQuery` | §6.2 | C-01..C-03 |
| R5 | `None` for every workspace and dimension until B01 | §6.2 | U-01, P-01 |
| R6 | Every plan-gated command checks the port inside its transaction | §6.3–§6.4; ARCH-E3 (call sites only in command `HandleAsync`); future-story obligation §11 | ARCH-E3, P-06; each gated story |
| R7 | `None` → 409 `PLAN_RESTRICTED` | §6.6 | P-01 |
| R8 | No side effect on denial | §6.4 (rollback, abandon) | P-01, P-03 |
| R9 | A test-only gated probe proves it | §8 | P-01..P-10 |
| R10 | The evidence cites `§10.37 PLAN_RESTRICTED` | completion evidence | `check_dependency_plan.py` |
| R11 | Not gated: workspace creation, settings, contacts, templates, the owner membership | §7; ARCH-E5 | ARCH-E5, existing W01 and C01 suites |
| R12 | W01 never depends on B01; W01 creates no trial | unchanged; no Workspaces reference added | `WorkspaceBootstrapGuardrailTests` §10.36, `S10_36`, the validator |

## 6. Design

### 6.1 Contracts (`DocRelay.Billing.Contracts`, one file `Entitlements.cs`; design material)

```csharp
namespace DocRelay.Billing.Contracts;

/// <summary>
/// The plan entitlement of the current workspace for one plan-gated operation (ADR-015 §7). The default value is None,
/// so an uninitialized or unknown decision never permits anything: callers proceed only on Granted.
/// </summary>
public enum EntitlementDecision
{
    /// <summary>Not entitled. The plan-gated command answers 409 PLAN_RESTRICTED and changes nothing.</summary>
    None = 0,

    /// <summary>Entitled. Only B01's provider (or a test double) ever returns it.</summary>
    Granted = 1,
}

/// <summary>
/// One plan-gated operation (ADR-015 §7: the API Specification lists QUOTA_EXCEEDED or PLAN_RESTRICTED for it). The set is
/// closed: no other value can be created, so there is no unknown dimension. It is drift-tested against the API Specification
/// and openapi.yaml (ARCH-E4), not maintained as a second inventory.
/// </summary>
public sealed class EntitlementDimension
{
    private EntitlementDimension(string operationId) => OperationId = operationId;

    /// <summary>The operationId of the gated operation in the API contract.</summary>
    public string OperationId { get; }

    public static EntitlementDimension InviteMember { get; } = new("InviteMember");
    public static EntitlementDimension AcceptInvitation { get; } = new("AcceptInvitation");
    public static EntitlementDimension CreateCollectionDraft { get; } = new("CreateCollectionDraft");
    public static EntitlementDimension SendCollection { get; } = new("SendCollection");
    public static EntitlementDimension ReopenCollection { get; } = new("ReopenCollection");
    public static EntitlementDimension CreateBatch { get; } = new("CreateBatch");
    public static EntitlementDimension RetryBatchItems { get; } = new("RetryBatchItems");
    public static EntitlementDimension InitializeUpload { get; } = new("InitializeUpload");
    public static EntitlementDimension CreateCheckout { get; } = new("CreateCheckout");

    public static IReadOnlyList<EntitlementDimension> All { get; } =
    [
        InviteMember, AcceptInvitation, CreateCollectionDraft, SendCollection, ReopenCollection,
        CreateBatch, RetryBatchItems, InitializeUpload, CreateCheckout,
    ];

    public override string ToString() => OperationId;
}

/// <summary>
/// Plan entitlement of the <b>current authorized workspace</b> (the entered workspace scope; the workspace is never a
/// parameter, so no other workspace can be asked about), evaluated <b>inside the operation's tenant unit of work</b>.
/// <list type="bullet">
/// <item>Returns <see cref="EntitlementDecision.Granted"/> only when the workspace is entitled to the operation; otherwise
/// <see cref="EntitlementDecision.None"/>, including for a dimension the provider does not configure.</item>
/// <item>An infrastructure failure throws. It is never reported as None or Granted.</item>
/// <item>Called only from a plan-gated command handler's <c>HandleAsync</c>, after the membership re-check and before any
/// effect; never from an authorizer, a query, an endpoint or an idempotent replay (ARCH-E3).</item>
/// </list>
/// Without an active tenant unit of work or an entered workspace, implementations throw (fail closed, never Granted).
/// </summary>
public interface IEntitlementQuery
{
    Task<EntitlementDecision> CheckAsync(EntitlementDimension dimension, CancellationToken cancellationToken);
}
```

**Decisions in the contract:**
- **Minimal state.**
  - `None` is the canonical state.
  - `Granted` is required so that any provider can ever permit: without it the gate could not be written once and kept,
    and B01 would have to change the contract.
  - No quota, quantity, reason or limit value. `QUOTA_EXCEEDED` needs counters and reservations (SAD §11), which belong
    to B01 and the gated stories under a separate approved contract (§11).
- **Dimension identity** (owner decision OD-1). Each dimension is a closed, operation-keyed value. This is the only
  identity the accepted specifications define. Capability keys such as seats, active collections or storage would
  anticipate B01's pricing model; B01 maps plans to these operations.
- **Workspace scope** (OD-4). The workspace is taken from `IWorkspaceScope`, so a caller cannot evaluate another
  workspace. The B01 provider reads under RLS for the same scope.
- **Nullability.**
  - A null `dimension` throws `ArgumentNullException` (a programming error, so 500 and rollback).
  - The decision is a non-nullable enum whose default is `None`.
- **Unknown values.** Callers proceed only on `is EntitlementDecision.Granted`, so an undefined enum value (for
  example `(EntitlementDecision)2`) is a denial. P-10 tests this.
- **Cancellation.** The token is honoured: `OperationCanceledException` propagates and the transaction rolls back.

### 6.2 Default provider and registration (`DocRelay.Billing.Infrastructure`)

```csharp
namespace DocRelay.Billing.Infrastructure.Entitlements;

/// <summary>
/// The fail-closed default until B01 (ADR-015 §7): None for every workspace and dimension. It reads no data. It refuses to
/// answer outside an active tenant unit of work or without an entered workspace, so a caller that bypasses the transaction
/// boundary fails (500) instead of being told None or Granted.
/// </summary>
public sealed class NoEntitlementQuery(ITenantUnitOfWork unitOfWork, IWorkspaceScope scope) : IEntitlementQuery
{
    public Task<EntitlementDecision> CheckAsync(EntitlementDimension dimension, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dimension);
        cancellationToken.ThrowIfCancellationRequested();
        if (!unitOfWork.IsActive || scope.WorkspaceId is null)
        {
            throw new InvalidOperationException("Entitlements are evaluated only inside the operation's tenant unit of work.");
        }

        return Task.FromResult(EntitlementDecision.None);
    }
}

// BillingModule.AddServices (addition):
if (services.Any(static d => d.ServiceType == typeof(IEntitlementQuery)))
{
    throw new InvalidOperationException("IEntitlementQuery is registered by the Billing module only.");
}

services.AddScoped<IEntitlementQuery, NoEntitlementQuery>();
```

**Registration:**
- **Lifetime:** scoped, because it depends on the scoped unit of work and scope.
- **Owner:** the Billing module is the only registrant.
  - The guard rejects an earlier registration.
  - ARCH-E2 (exactly one production implementation) and C-01/C-02 (exactly one descriptor, `NoEntitlementQuery`, in
    the API and the Worker) reject a later one. Microsoft DI resolves the last registration, so a later allow-all
    would otherwise win.
- **Missing registration:** a host without the Billing module cannot construct a gated handler. The request fails with
  500 and nothing is committed; it is never granted (C-03).
- **B01 replacement:** B01 changes this registration inside the Billing module to its provider, and updates ARCH-E2
  and C-01/C-02 through its own approved change. No other module can replace it. Tests replace it only through
  `TestApiHost`'s `afterComposition`.

### 6.3 Enforcement mechanism: an explicit check in each gated command handler

| Option | Assessment |
|---|---|
| **Explicit call in the gated handler's `HandleAsync`** (chosen) | It matches the existing in-transaction port precedent (`IWorkspaceMembershipGuard` in `ContactWriter.GuardAsync`). It needs no new framework, and the module's Application layer may reference Billing.Contracts (ADR-012). The call site is enforced by ARCH-E3 now, and per handler by each gated story (§11) |
| A reusable guard class | It would wrap one line (`is not Granted → PLAN_RESTRICTED`). A guard in BuildingBlocks cannot see the port, which lives in a module's Contracts, and a guard in each module duplicates the line. Not worth a type |
| A marker interface plus a pipeline behavior | BuildingBlocks may not reference Billing.Contracts (`DependencyRules`), and ADR-015 fixes the port's location. It would also run before the membership re-check, changing error precedence. Rejected |

**Handler idiom (illustrated by the probe; written by each gated story):**

```csharp
if (await guard.RevalidateWriteAsync(ct) is not MembershipGuardResult.Allowed) { return /* 404 or 403 */; }
if (await entitlements.CheckAsync(EntitlementDimension.InviteMember, ct) is not EntitlementDecision.Granted)
{
    return new Error(ErrorCodes.PlanRestricted);
}
// … only now: domain decisions and effects
```

### 6.4 Execution order (a gated, idempotent command)

| # | Stage | Outcome on refusal | Inside the tenant transaction |
|---|---|---|---|
| 1 | Endpoint: authentication and CSRF middleware, `RequireIdempotencyKey`, body binding | 401 / 403 `CSRF_INVALID` / 400 / 428 | no |
| 2 | `AuthorizationBehavior` → the story's authorizer → `WorkspaceScope.Enter` | 401 `AUTH_REQUIRED`, 404 `NOT_FOUND`, 403 `FORBIDDEN` | no |
| 3 | `ValidationBehavior` | 400 `VALIDATION_FAILED` | no |
| 4 | `TransactionBehavior` opens the tenant unit of work | 503 if unavailable | begins |
| 5 | `IdempotencyBehavior.ReserveAsync` | `Replay` → `ReplayAsync` (§6.5); 409 `IDEMPOTENCY_CONFLICT`; 409 `OPERATION_IN_PROGRESS` | yes |
| 6 | Handler: membership re-check (`IWorkspaceMembershipGuard`, RS-37) | 404 / 403 | yes |
| 7 | Handler: **`IEntitlementQuery.CheckAsync`** | **409 `PLAN_RESTRICTED`** | yes |
| 8 | Handler: domain or state checks, then the business mutation | 422 / 409 / 412 | yes |
| 9 | Handler: `AuditRequested` and outbox events | — | yes |
| 10 | `IdempotencyBehavior`: success → `CompleteAsync` (receipt); failure → `AbandonAsync` | — | yes |
| 11 | `TransactionBehavior`: success → commit; failure `Result` or exception → rollback | — | ends |

**Precedence:**
- Order: 401 > 404 > 403 > 400 > idempotency conflict or in-progress > `PLAN_RESTRICTED` > domain and state errors.
- Placing the entitlement check after the membership re-check means a revoked or foreign caller gets 404, and a
  Viewer gets 403. None of them learns the workspace's plan.

### 6.5 Authorization and idempotency semantics (ADR-014 unchanged)

| Case | Behavior | Basis |
|---|---|---|
| Denied first execution | The handler returns `PLAN_RESTRICTED`, so `AbandonAsync` runs and the transaction rolls back. No reservation, receipt, business row or outbox row remains. A retry with the same key re-runs in full: it is refused again under `None`, and runs once the workspace is entitled | ADR-014: "a failure Result means nothing was committed … so a corrected retry is possible" |
| Same key with a different payload after a denial | Evaluated as a new request (no reservation exists), so `PLAN_RESTRICTED`, not `IDEMPOTENCY_CONFLICT` | follows from the above; P-03 |
| Replay of an earlier success | Re-authorized (stages 2 and 6). `ReplayAsync` returns the current state of the receipt's resource. **No entitlement check**, because a replay creates no effect | ADR-014 ("Replays are re-authorized … no second business effect"); **OD-2** |
| A caller who lost authorization | 404 (revoked) or 403 (downgraded), before any entitlement evaluation, both for new requests and replays; no receipt disclosed | ADR-014 U7; C01 IDEM-05/06 and IDEM-12 precedent |
| Entitlement changed after an earlier success | A new key gives `PLAN_RESTRICTED`. A replay of the old key returns the original resource (OD-2) | OD-2 |
| Concurrent entitlement change and gated command | Under `None` there is nothing to race. B01's provider must serialize against plan changes inside the same transaction, as RS-37 does for memberships | B01 obligation (§11) |

**Non-idempotent gated commands:** stages 5 and 10 do not apply; the rest is identical.

### 6.6 Error mapping

| Situation | Response | Notes |
|---|---|---|
| `None`, or any value other than `Granted` | 409 `PLAN_RESTRICTED`; problem+json with the TR or EN title from `ProblemMessages` | existing contract; no change |
| Provider infrastructure failure (exception) | the existing unhandled-exception path (`ApiPipeline`): 500 `INTERNAL_ERROR` without detail; the transaction rolls back | never `PLAN_RESTRICTED`, never Granted (OD-3) |
| Called outside the transaction or without a scope | `InvalidOperationException`, so 500; rollback | a programming error, made visible |
| Authorization failure | 401 / 404 / 403, by stages 2 and 6 | never mapped to `PLAN_RESTRICTED` |
| Quota | `QUOTA_EXCEEDED` is **not** produced by this port | B01 and the gated stories (§11) |

**No new error code, no OpenAPI change, no production route.**

### 6.7 Failure modes

| Failure | Outcome | Prevented or detected by |
|---|---|---|
| A default provider that allows | the gated probe returns 201 | P-01, NC-E01 |
| No provider registered | the handler cannot be constructed: 500, rollback | C-03 |
| A second, allow-all registration | rejected at startup (earlier) or by the composition and architecture tests (later) | §6.2 guard, C-01/C-02, ARCH-E2, NC-E10 |
| A null or default decision | `default` = `None`, so a denial | U-02, P-10 |
| An unknown or undefined decision value | `is not Granted`, so a denial | P-10, NC-E04 |
| An unknown dimension | impossible (closed set, private constructor). Spec drift is detected | ARCH-E4, NC-E11 |
| Cross-workspace evaluation | impossible through the port (no parameter); the provider reads under RLS for the entered scope | P-09, OD-4 |
| Provider failure | exception, so 500, rollback, no receipt | P-05 |
| Cancellation | `OperationCanceledException`, rollback | U-03 |
| Evaluation outside the transaction | `NoEntitlementQuery` throws; IL guard on call sites | U-03, ARCH-E3, P-06, NC-E03 |
| A check after a non-transactional effect (email, object storage) | not preventable by rollback | **programming contract** (§6.8): check before any effect; each gated story's review |
| A gate on an ungated operation | detected | ARCH-E5 and the existing W01/C01 suites, NC-E09 |
| The probe reaching production | impossible: test assembly only; not in `ApiModuleCatalog` | ARCH-E6 |

### 6.8 Programming contract

| Enforced (by test) | Convention (by review) |
|---|---|
| One production implementation; one registration (ARCH-E2, C-01/C-02) | The check comes after the membership re-check and before any effect, including non-transactional ones |
| The call site is only a command handler's `HandleAsync`; never `ReplayAsync`, an authorizer, a query, an endpoint, Infrastructure or BuildingBlocks (ARCH-E3) | The gate idiom is `is not EntitlementDecision.Granted` |
| Evaluation requires an active unit of work and scope (U-03) | Each gated story proves its own gate (§11) |
| The dimension set equals the gated operations of the API contract (ARCH-E4) | |
| Ungated modules reference no Billing assembly (ARCH-E5) | |

## 7. Plan-gated operations and their owners

The set is derived with the validator's own rule (`plan_gated_stories()`: operations whose API Specification errors
list `QUOTA_EXCEEDED` or `PLAN_RESTRICTED`). It equals ADR-015 §7's list exactly; no mismatch.

| Operation | Route | Owning story (module) | Depends on ENT-00 |
|---|---|---|---|
| InviteMember | `POST /workspaces/{workspaceId}/invitations` | W03 (Workspaces) | yes (added_dependency W03) |
| AcceptInvitation | `POST /invitations/accept` | W03 (Workspaces) | yes |
| CreateCollectionDraft | `POST /workspaces/{workspaceId}/collections` | K01 (Collections) | yes (added_dependency K01) |
| SendCollection | `POST /workspaces/{workspaceId}/collections/{collectionId}/send` | K02 (Collections) | yes (transitively, via K01) |
| ReopenCollection | `POST …/collections/{collectionId}/reopen` | K04 (Collections) | yes (transitively) |
| CreateBatch | `POST /workspaces/{workspaceId}/batches` | K05 (Collections) | yes (transitively) |
| RetryBatchItems | `POST …/batches/{batchId}/retry` | K05 (Collections) | yes (transitively) |
| InitializeUpload | `POST /recipient/requirements/{requirementId}/submissions/{submissionId}/uploads` | D02 (Documents) | yes (transitively) |
| CreateCheckout | `POST /workspaces/{workspaceId}/billing/checkout` | B03 (Billing) | yes (transitively) |

**Not gated:**
- `CreateWorkspace` and workspace settings (W01/W02);
- the six Contacts operations (C01);
- templates (T01–T03);
- the owner membership.

No ungated operation's handler may call the port (ARCH-E5).

## 8. Test-only gated probe (§10.37 PLAN_RESTRICTED)

- **Where:** `tests/DocRelay.IntegrationTests/Billing/EntitlementProbe.cs`.
  - It contains a test-only `IEndpointModule` (`EntitlementProbeEndpoints`), the command
    `GatedProbeCommand(WorkspaceId, DimensionOperationId, Idempotency) : ICommand<GatedProbeResult>, IIdempotentCommand`,
    its authorizer and its handler.
  - It is registered and mapped only by `TestApiHost`, next to `PipelineProbeEndpoints`. It is never in
    `ApiModuleCatalog`, the Worker, or `openapi.yaml`.
  - Route: `POST /api/v1/probe/workspaces/{workspaceId}/gated/{operationId}`. The test resolves `operationId` to an
    `EntitlementDimension` through `EntitlementDimension.All`; there is no production parser.
- **Real production abstractions exercised:**
  - the production `ApiHost` pipeline: authentication (real business sessions), CSRF, `RequireIdempotencyKey`;
  - `AuthorizationBehavior` with an authorizer based on `IWorkspaceAccessQuery` (active member of an active workspace,
    else 404);
  - `ValidationBehavior`;
  - `TransactionBehavior` with the real `ITenantUnitOfWork` on PostgreSQL 17.8 with the runtime role and RLS;
  - `IdempotencyBehavior` with the durable `PostgresIdempotencyStore`;
  - `IWorkspaceMembershipGuard`;
  - the **production `BillingModule` registration of `NoEntitlementQuery`**;
  - the real `IOutbox`;
  - the production problem mapping.
- **Handler, in order:**
  1. `RevalidateWriteAsync` (404 / 403);
  2. `CheckAsync(dimension)`, then `PLAN_RESTRICTED` unless `Granted`;
  3. `IOutbox.EnqueueAsync(AuditRequested("probe.gated", …))`, the effect;
  4. return `GatedProbeResult(id)`.
- **Replay:** `ReplayAsync` runs the guard, then returns the receipt's id; it has no entitlement check (OD-2).
- **Observation:**
  - the HTTP status and the problem `code`, plus the TR/EN title;
  - effects counted through the admin connection for the workspace: `messaging.outbox` rows, `messaging.idempotency_requests`
    rows, and any table in schema `billing`.
- **Positive control:** a second host on the same isolated database, with `afterComposition` replacing the port with
  a test-only `GrantingEntitlementQuery`. The same request then gives 201, exactly one outbox row and exactly one
  receipt; a replay gives the same id and no second row. This shows the assertions can tell an allowed operation from
  a denied one.
- **Production exclusion:**
  - the types exist only in the test assembly;
  - ARCH-E6 asserts that no production assembly contains them and that `ApiModuleCatalog.Endpoints` has no probe module;
  - the existing `OpenApiRouteContractTests` compares the production route set with `openapi.yaml`; probe routes exist only on `TestApiHost` (its checker test shows `/probe/me` as undocumented there).

## 9. Verification matrix (implementation-independent; the architect review may extend it)

**Currently executable (in ENT-00):**

| ID | Scenario | Expected | Level |
|---|---|---|---|
| U-01 | `NoEntitlementQuery` for every dimension, in two different entered workspaces | `None` each time | unit |
| U-02 | `default(EntitlementDecision)`; enum members | `None`; exactly {None = 0, Granted = 1} | unit |
| U-03 | null dimension; a cancelled token; no active unit of work; no entered workspace | `ArgumentNullException`; `OperationCanceledException`; `InvalidOperationException` ×2 | unit |
| U-04 | `NoEntitlementQuery`'s dependencies | only `ITenantUnitOfWork` and `IWorkspaceScope` (no DbContext, no data access); the `billing` schema still has no table | unit, existing `MigrationHistoryTests` |
| U-05 | `BillingModule.AddServices` after an `IEntitlementQuery` is already registered | throws | unit |
| C-01 / C-02 | API and Worker production compositions | exactly one `IEntitlementQuery` descriptor, scoped, `NoEntitlementQuery` | composition |
| C-03 | a composition without the Billing module; the probe request | 500, no effect, never 201 | integration |
| ARCH-E1 | Billing.Contracts references nothing; the entitlement types are an enum, a sealed class and an interface | pass | architecture |
| ARCH-E2 | production implementations of `IEntitlementQuery` | exactly `NoEntitlementQuery` (Billing.Infrastructure) | architecture |
| ARCH-E3 | IL call sites of `IEntitlementQuery.CheckAsync` in production assemblies | only `HandleAsync` of an `ICommandHandler<,>` in a module Application assembly (none today) | architecture |
| ARCH-E4 | `EntitlementDimension.All` vs the gated operations of `API_Specification.md` (the validator's rule) and `openapi.yaml` (the S10_37 rule) | equal sets | architecture |
| ARCH-E5 | Identity, Workspaces, Contacts and Templates assemblies | reference no Billing assembly (Workspaces: the existing §10.36 guardrail) | architecture |
| ARCH-E6 | probe isolation | no probe type in a production assembly; not in `ApiModuleCatalog.Endpoints` | architecture |
| P-01 | **§10.37 PLAN_RESTRICTED:** the probe for each of the nine dimensions, as an active member | 409 `PLAN_RESTRICTED`; TR and EN titles; 0 outbox, 0 receipt, 0 `billing` rows | integration (real PostgreSQL) |
| P-02 | positive control: granting provider | 201; exactly 1 outbox row and 1 receipt; a replay gives the same id and no second row | integration |
| P-03 | after a denial: same key, different payload; then the same key on the granting host | 409 `PLAN_RESTRICTED` (no reservation was left), then 201 | integration |
| P-04 | anonymous with valid CSRF; signed-in outsider; removed member; Viewer | 401; 404; 404; 403. Never 409; no effect | integration |
| P-05 | a throwing provider | 500 `INTERNAL_ERROR` without internal detail; no effect or receipt | integration |
| P-06 | a recording provider | sees an active unit of work, and the entered workspace equal to the route's workspace | integration |
| P-07 | a success on the granting host, then the `None` host (same database): replay of that key; a new key | replay → the original resource (OD-2); new key → 409 | integration |
| P-08 | a success, then the caller is removed; replay | 404, no receipt disclosed | integration |
| P-09 | a member of A probing B's route | 404; the recording provider never sees B | integration |
| P-10 | a provider returning an undefined value (`(EntitlementDecision)2`) | 409 `PLAN_RESTRICTED` | integration |

**Regression (existing, run unchanged):**
- the full backend suite, including W01 `S10_36`, `S10_37_W01_part` (the nine gated routes stay 404), the C01 suites
  (Contacts ungated), `WorkspaceBootstrapGuardrailTests`, `DependencyRulesTests`, `MigrationHistoryTests` and
  `OpenApiRouteContractTests`;
- `check_dependency_plan.py` and its script tests;
- oasdiff: no change.

**Future-story obligations (not executable in ENT-00):** §11.

## 10. Negative controls (planned; run in WP3 under the repository's mutation policy)

| ID | Mutation | Must be killed by |
|---|---|---|
| NC-E01 | `NoEntitlementQuery` returns `Granted` | P-01 |
| NC-E02 | the probe handler skips `CheckAsync` | P-01 |
| NC-E03 | the check is moved into the probe's authorizer (outside the transaction) | ARCH-E3; P-06 / U-03 (throws, so 500 and not 409) |
| NC-E04 | the gate is written `== None` instead of `is not Granted` | P-10 |
| NC-E05 | `TransactionBehavior` commits a failure `Result` | P-01 (outbox count) |
| NC-E06 | `IdempotencyBehavior` completes the receipt on failure | P-01 / P-03 (receipt count, same-key retry) |
| NC-E07 | `ProblemCatalog` maps `PLAN_RESTRICTED` to 403 | P-01 |
| NC-E08 | K01's `added_dependency` on ENT-00 removed | `check_dependency_plan.py` (its script test) |
| NC-E09 | Contacts' create handler calls the port | ARCH-E5 and the C01 integration suite |
| NC-E10 | a second `IEntitlementQuery` registered after Billing | C-01 / ARCH-E2 |
| NC-E11 | a dimension removed from `All` | ARCH-E4 |
| NC-E12 | `ReplayAsync` calls `CheckAsync` | ARCH-E3; P-07 |

Equivalent, masked or compile-only outcomes are not counted as killed.

## 11. Obligations carried forward (not ENT-00; not marked complete)

**B01 (replaces the default):**
- **Provider:** register its provider inside the Billing module in place of `NoEntitlementQuery`, updating ARCH-E2
  and C-01/C-02 through its approved change.
- **What the provider must do:**
  - read entitlements through `BillingDbContext` in the caller's tenant transaction, under RLS for the entered scope;
  - return `None` for any dimension its plan model does not configure;
  - throw on infrastructure failure and never return `Granted` on error;
  - serialize against concurrent plan changes inside the transaction, as RS-37 does for memberships.
- **Provisioning:** own trial provisioning (`WorkspaceCreated` through the inbox) and the reconciliation of
  workspaces created before B01, counting the owner as seat 1.
- **Quotas:** define `QUOTA_EXCEEDED` (counters, reservations) as a separate approved contract. Not part of this port.
- **CreateCheckout:** with B03, define what checkout is gated on, so that a workspace without a plan can still buy one.
  Under `None`, checkout is refused, which is consistent while B03 depends on B01.

**Every gated story (W03, K01, K02, K04, K05, D02, B03):**
- call the port in each gated handler's `HandleAsync`, after the membership re-check and before any effect, with its
  dimension;
- add a real-PostgreSQL test proving 409 `PLAN_RESTRICTED` with no effect for its own operation, plus an IL check
  that its handler calls `CheckAsync` and its dimension;
- never call the port on replay.

**Story-specific:**
- **W03:**
  - `InviteMember` and `AcceptInvitation` live in Workspaces. W01's §10.36 guardrail ("Workspaces references no Billing
    assembly") must then be narrowed by an approved change: Workspaces may reference Billing.Contracts only, and the
    bootstrap and creation path still never calls the port.
  - `AcceptInvitation`'s authorizer must enter the invitation's workspace, so that the scope-derived check evaluates
    the right workspace.
- **D02:** `InitializeUpload` is recipient-scoped. The recipient authorizer must enter the collection's workspace before
  the check.

**W03 and K01** keep their existing `added_dependency` on ENT-00.

**Unrelated open obligations stay open:**
- K01's behavioural snapshot test;
- W04 and H04 serialization;
- AT-01;
- D01-T04;
- G01-T04 and its source-integrity proposal;
- the Ops-surface design obligation;
- `?search=` redaction;
- the production-readiness and legal gates.

## 12. Work packages, effort and file-level scope

**Work packages:**
- **WP1 (this note):** the design, the architect review, and the owner's approval.
- **WP2 (about half a day):** the contracts, `NoEntitlementQuery`, and the `BillingModule` registration. Test-first,
  from §9.
- **WP3 (about 1 to 1.5 days):**
  - the unit, composition, architecture and probe tests;
  - the negative controls;
  - the evidence;
  - the code and security reviews;
  - CI.

**Total:** about two working days, plus review rounds.

**Risk.** Low implementation risk, because the change is small and uses existing mechanisms. The main risks are
contract choices that are expensive to change later (OD-1, OD-2, OD-4), and a probe that does not exercise the real
path. §8 and P-02 address the probe.

**Proposed files (implementation PR):**

| File | Change |
|---|---|
| `src/Modules/Billing/DocRelay.Billing.Contracts/Entitlements.cs` | new: `EntitlementDecision`, `EntitlementDimension`, `IEntitlementQuery` |
| `src/Modules/Billing/DocRelay.Billing.Infrastructure/Entitlements/NoEntitlementQuery.cs` | new |
| `src/Modules/Billing/DocRelay.Billing.Infrastructure/BillingModule.cs` | registration with the single-registration guard |
| `tests/DocRelay.UnitTests/Billing/EntitlementTests.cs` | new: U-01..U-05 |
| `tests/DocRelay.ArchitectureTests/EntitlementArchitectureTests.cs` | new: ARCH-E1..E6 |
| `tests/DocRelay.IntegrationTests/Billing/EntitlementProbe.cs`, `EntitlementGateTests.cs` | new: the probe, C-01..C-03, P-01..P-10 |
| `tests/DocRelay.IntegrationTests/Api/TestApiHost.cs` | registers and maps the probe module (test-only) |
| `docs/evidence/ENT-00.md` | implementation evidence |

**At completion only:** `amendment_progress.json` and the `dependency_amendments.csv` status.

**Not changed:**
- no migration, SQL, grant or RLS;
- no OpenAPI contract, error catalog or localized text;
- no production route;
- no package or lock file (the Contracts csproj stays empty);
- no change to Workspaces, Contacts, Identity or Templates;
- no backlog selector change.

## 13. Owner decisions

| ID | Decision | Recommendation |
|---|---|---|
| OD-1 | Dimension identity | a closed set keyed by the nine gated `operationId`s, drift-tested against the contract. The alternative, capability keys (seats, collections, storage, features), is deferred to B01 |
| OD-2 | An idempotent replay of an earlier success is re-authorized but not re-entitled | yes: no new effect, consistent with ADR-014 |
| OD-3 | A provider infrastructure failure is 500 `INTERNAL_ERROR` through the existing exception path, never `PLAN_RESTRICTED` | yes |
| OD-4 | The port takes no workspace parameter; it evaluates the entered, authorized scope | yes. B01 jobs that need entitlements enter a scope like any tenant job |
| OD-5 | Governance: one amendment item with internal work packages; no status transition before completion; completion in `amendment_progress.json` | yes (W00, F04-T04 and I01-T04 precedent) |

## 14. Non-goals

The following are not in ENT-00:
- B01, B03, W03, K01, K02, K04, K05, D02, T01–T03, D01, D01-T04 and G01-T04;
- pricing tiers, quotas, usage counters, reservations, trials, subscriptions or payment integration;
- any gated product operation;
- a billing table or migration;
- a permission framework;
- a global middleware or pipeline behavior;
- a selector change.
