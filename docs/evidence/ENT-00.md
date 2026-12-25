# ENT-00 — Fail-closed entitlement port (NoEntitlementQuery default): design note

- **Item:** ENT-00, an ADR-015 amendment `new_item` (`docs/backlog/dependency_amendments.csv`), not a `stories.csv` story.
  Definition: ADR-015 §7 ("Billing separation and fail-closed entitlements"), §10.37, §11 and Amendment A9.5 (D-11).
- **Authorization:** owner directive "C01 Closure and ENT-00 Architecture & Design" (2026-12-11): architecture and
  design only. No application code before the owner approves this design.
- **Risk level:** HIGH (§3).
- **Branch / baseline:** `task/ENT-00-entitlement-port`, from `main` `9df9dac` (the merge of PR #52).
- **Status:** design **revision 3** (`dcca7e5`), **approved by the owner on 2026-12-11** (§16). It applies architect rounds 1
  and 2 (§15); revision 1 was `471ebe0`, revision 2 `5525eec`. **Implemented** (§17) and reviewed. **Merged** by the owner
  as `f49aacc` (PR #53) with green `main` CI. **Completed** in `amendment_progress.json` (§23).

## 1. Closure gate and eligibility (verified 2026-12-11)

| Check | Result |
|---|---|
| PR #52 (C01 completion record) | merged by the owner as `9df9dac`; tree equal to the approved head `a6e5645` |
| Post-merge `main` CI | push run 48651892262 on `9df9dac`: `CI gate` green (documentation tier) |
| C01 recorded | `progress.json` `completed.C01` (merge `15a66b6`, evidence `docs/evidence/C01.md` §20) |
| Amendments | C01, K01, W04 and H04 scope amendments unchanged; D01-T04 and G01-T04 open |
| ENT-00 prerequisites | `depends_on` = F03, complete in `progress.json`. GATE-ADR015 is approved in `amendment_progress.json`, and ADR-015 is Accepted |
| Selector | `backlog.py show ENT-00` → "unknown story" and `backlog.py next` → D01, the known defect (amendment items are invisible to it). `check_dependency_plan.py` exits 0 and reports the order `… W01 → C01 → ENT-00 → T01 …` |

## 2. Governance disposition

- **The `Proposed` status is not a gate.** Every ADR-015 amendment row was written as `Proposed`. W00, F04-T04 and
  I01-T04 were implemented under the accepted ADR-015 and the approved GATE-ADR015 while their rows still said
  `Proposed`. In their completion records the status alone changed to `Completed`:
  - `176646c` W00 (in that commit the F04 and W01 rows changed only their notes);
  - `2da076d` F04-T04;
  - `aad9e58` I01-T04.
- **Validator:** `check_dependency_plan.py` reads `status` only for the F03 scope amendment (lines 310–314).
- **Conclusion:** the accepted ADR-015 plus the owner's directive is the authorization. No status transition is made
  before implementation (OD-5).
- **Tracking:**
  - **Structure:** one amendment item and one implementation PR.
  - **Internal work packages:** WP1 design, WP2 contracts and default provider, WP3 verification and evidence. These
    are planning labels, not canonical task IDs. No backlog schema change.
- **Completion** (later; not here):
  - **Where:** a **separate post-merge documentation PR**, as for W01 (#46) and C01 (#52). It records
    `amendment_progress.json` `completed.ENT-00` (`evidence`, a `mergedCommit` reachable from `origin/main`, `pr`) and
    changes the row's status to `Completed`.
  - **Evidence:** the validator's phrase check (`REQUIRED_EVIDENCE_PHRASES["ENT-00"] = "§10.37 PLAN_RESTRICTED"`)
    already passes on this note's heading in §8. The completion evidence must therefore tie the phrase to the named
    passing tests (P-01, T-03) and a CI run; the phrase alone is not evidence.

## 3. Risk: HIGH

Under `DEVELOPMENT_WORKFLOW.md` §2, ENT-00 adds a cross-module contract that seven later stories rely on (a policy port
checked inside their transactions), and it concerns billing. It adds no migration, grant, route or public error code.

## 4. Existing architecture (inventory at `9df9dac`; no change made)

| Area | Exact reference | Relevance |
|---|---|---|
| Billing.Contracts | `src/Modules/Billing/DocRelay.Billing.Contracts/` (`AssemblyReference` only; empty csproj) | No entitlement type exists. ADR-012: Contracts → nothing (`DependencyRules.IsAllowed`, `Layer.Contracts => false`) |
| Billing.Application / Domain | `AssemblyReference` only | Unused by ENT-00 |
| Billing.Infrastructure | `BillingModule : IModule` (`AddDocRelayPersistence`, `AddTenantDbContext<BillingDbContext>`); migration `20261128213525_InitialSchema` creates only the `billing` schema, pinned in `MigrationHistoryTests` | The default provider is registered here. No table is needed |
| Billing.Endpoints | `BillingEndpoints`, no routes | Unchanged |
| Composition | API `src/Hosts/DocRelay.Api/ApiModuleCatalog.cs` (`Modules`, `Endpoints`); Worker `src/Hosts/DocRelay.Worker/WorkerHost.cs` (`Modules`). Both include `BillingModule` | The port resolves in both hosts |
| Dispatcher and pipeline | `Dispatcher.cs` resolves the handler **before** any behavior (line 66); order fixed in `CqrsServiceCollectionExtensions.PipelineOrder` (lines 20–26): `AuthorizationBehavior` → `ValidationBehavior` → `TransactionBehavior` → `IdempotencyBehavior` → handler | BuildingBlocks may not reference a module's Contracts, so a pipeline behavior cannot call the port (§6.3) |
| Authorization | `Authorization.cs`: `AuthorizationBehavior` is the only caller of `WorkspaceScope.Enter` (line 117); `AuthorizationDecision.AllowWorkspace` carries the verified id | Runs before any transaction |
| Tenant scope | `IWorkspaceScope` / `WorkspaceScope` | The authorized, entered workspace |
| Transaction | `ITenantUnitOfWork` (`IsAvailable`, `IsActive`, `ExecuteAsync`); `TransactionBehavior` commits a success `Result` and rolls back a failure `Result` or an exception (`TenantUnitOfWork.cs:81-85`). Module DbContexts join the active unit of work through `ExecuteInTenantTransactionAsync` → `JoinAsync` (`TenantTransactionExtensions.cs:26-28`); `TenantScopeInterceptor` only applies the scope. **`TenantTransactionExtensions.ExecuteInTenantTransactionAsync` (lines 26–36) joins the active unit of work if there is one, and otherwise opens a standalone transaction that commits on its own** | The check must run in the command's transaction. A provider that reads without requiring an active unit of work would silently run outside it (§6.2, T-01, T-02) |
| In-transaction re-check precedent | `Workspaces.Contracts.IWorkspaceMembershipGuard.RevalidateWriteAsync` (RS-37), called through `ContactWriter.GuardAsync` (`ContactHandlers.cs:29`) | A cross-module Contracts port, called by each handler through a shared writer, failing closed without a unit of work |
| Idempotency | `IdempotencyBehavior` (Reserve → Replay / Conflict / InProgress / Reserved; success → `CompleteAsync`; failure → `AbandonAsync`); `PostgresIdempotencyStore` (reservation in the same tenant transaction; `AbandonAsync` is a no-op because rollback removes it, line 120; precondition pattern at lines 28–31) | A failure `Result` leaves no reservation or receipt; a replay runs `ReplayAsync` only |
| Errors | `ErrorCodes.PlanRestricted`; `ProblemCatalog.cs:31` → 409; `error_catalog.json` and `ProblemMessages(.tr).resx` (tr "Paket bu işlemi desteklemiyor.", en "Plan does not permit this operation."); OpenAPI 409 responses of the nine gated operations; unhandled exceptions → 500 `INTERNAL_ERROR` without detail (`ApiPipeline.cs` ~114–120) | **No contract change** |
| Audit and outbox | `IOutbox` (`Messaging.cs`); typed consumers `IIntegrationEventHandler<TEvent>` (line 32) | The probe's effect. Typed consumption matters for M1 (§13 OD-6) |
| Test hosts | `TestApiHost` (maps `ApiModuleCatalog.Endpoints` plus test-only `PipelineProbeEndpoints`; defaults `withIdempotencyDouble: true`, `realTenantPersistence: false`); `SessionTestKit.StartWorkspacesAsync(..., durableIdempotency)` (real sessions, real PostgreSQL, durable store) | The probe runs only through the latter (§8) |
| Contract-suite precedent | `IdempotencyStoreContractTests` (ADR-014 §4); `EmailSenderContractTests` (ADR-015 §8) | The model for `EntitlementQueryContractTests` (T-02) |
| Architecture tests | `DependencyRules.cs` (`FindModuleCycles`: the module graph must be acyclic, ADR-012; `DependencyRulesTests.Module_cycle_through_contracts_is_reported`); `IlCalls.cs` (`DocRelayAssemblies()` **excludes `*Tests*` assemblies**, lines 27–31); `ContactsArchitectureTests.ARCH_02` (non-empty guard: `handlers.Count >= 4`); `WorkspaceBootstrapGuardrailTests` (§10.36: Workspaces references no Billing assembly) | Reused; their limits shape ARCH-E3 (§9) and OD-6 |
| W01 §10.37 W01 part | `WorkspaceBootstrapTests.S10_37_W01_part_…` (the nine operations derived from `openapi.yaml` by camelCase `operationId`; all 404) | Must stay green: ENT-00 routes no gated operation |
| Validator | `check_dependency_plan.py`: `plan_gated_stories()` (returns the **stories** owning an operation whose API Specification errors list `QUOTA_EXCEEDED` or `PLAN_RESTRICTED`), ENT-00 ordering, `REQUIRED_EVIDENCE_PHRASES` | Unchanged |
| Existing entitlement code | none | — |

**Canonical data model (not used by ENT-00):** `Database_Design.md` `billing.entitlements` and `billing.usage_accounts`,
and SAD §11 (quota reservations). Both belong to B01.

## 5. Requirement traceability

| # | Requirement (ADR-015 §7, §10.37, A9.5) | Design | Verification |
|---|---|---|---|
| R1 | `IEntitlementQuery` in Billing.Contracts | §6.1 | ARCH-E1, T-02 |
| R2 | `EntitlementDecision` in Billing.Contracts | §6.1 | U-02 |
| R3 | Dependency-free Contracts types | §6.1; Contracts csproj stays empty | `DependencyRulesTests`, ARCH-E1 |
| R4 | Billing.Infrastructure registers `NoEntitlementQuery` | §6.2 | T-07, U-05 |
| R5 | `None` for every workspace and dimension until B01 | §6.2 | U-01, T-02, P-01 |
| R6 | Every plan-gated command checks the port inside its transaction | §6.3–§6.4, I-3; ARCH-E3 as a guard for future stories; obligations §11 | T-02, P-06, T-01; each gated story |
| R7 | `None` → 409 `PLAN_RESTRICTED` | §6.6 | P-01 |
| R8 | No side effect on denial | §6.4 (rollback); I-4 | P-01, **T-03**, P-03, T-04 |
| R9 | A test-only gated probe proves it | §8 | P-01..P-10, T-01..T-09, T-13 |
| R10 | The evidence cites `§10.37 PLAN_RESTRICTED` | completion evidence (§2) | the validator, plus named tests |
| R11 | Not gated: workspace creation, settings, contacts, templates, the owner membership | §7; I-7 | ARCH-E5; the existing W01 and C01 suites |
| R12 | W01 never depends on B01; W01 creates no trial | unchanged | `WorkspaceBootstrapGuardrailTests` §10.36, `S10_36`, the validator |

## 6. Design

### 6.1 Contracts (`DocRelay.Billing.Contracts`, one file `Entitlements.cs`; design material; location subject to OD-6)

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
/// closed: no other value can be created, so there is no unknown dimension. <see cref="OperationName"/> is the operation's
/// name as headed in API_Specification.md (PascalCase); its openapi.yaml operationId is the same name in camelCase. Both
/// are drift-tested (ARCH-E4); this is not a second inventory.
/// </summary>
public sealed class EntitlementDimension
{
    private EntitlementDimension(string operationName) => OperationName = operationName;

    public string OperationName { get; }

    // The instances are declared before All: static initializers run in textual order (ARCH-E4 would catch a null).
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

    public override string ToString() => OperationName;
}

/// <summary>
/// Plan entitlement of the <b>current authorized workspace</b> (the entered workspace scope; the workspace is never a
/// parameter), evaluated <b>inside the plan-gated command's tenant unit of work</b>. Implementation contract (every
/// implementation passes <c>EntitlementQueryContractTests</c>):
/// <list type="bullet">
/// <item>Without an active tenant unit of work or an entered workspace it throws <b>before any data access</b>; it never opens
/// a transaction of its own.</item>
/// <item>It returns Granted only when the workspace is entitled to the operation, and None otherwise, including for a
/// dimension it does not configure.</item>
/// <item>An infrastructure failure throws; it is never reported as None or Granted.</item>
/// <item>The cancellation token is honoured.</item>
/// <item>No result is cached across requests.</item>
/// </list>
/// Callers: plan-gated command handling only, after every in-transaction authorization re-check and before any effect; never
/// an authorizer, a query, an endpoint or an idempotent replay.
/// </summary>
public interface IEntitlementQuery
{
    Task<EntitlementDecision> CheckAsync(EntitlementDimension dimension, CancellationToken cancellationToken);
}
```

**Decisions in the contract:**
- **Minimal state.**
  - `None` is the canonical state.
  - `Granted` is needed so that a provider can ever permit, and so the gate is written once.
  - No quota, quantity, reason or limit: `QUOTA_EXCEEDED` needs counters and reservations, which belong to B01 under a
    separate approved contract (§11).
- **Dimension identity** (OD-1). A closed, operation-keyed set: the only identity the accepted specifications define.
  - **Cost:** a new gated operation changes the API Specification, `openapi.yaml`, this class and the owning story's
    dependency together (ARCH-E4 and the validator enforce it).
- **Workspace scope** (OD-4). The workspace comes from `IWorkspaceScope`; it is never a parameter.
- **Nullability.**
  - A null dimension throws `ArgumentNullException`.
  - The decision is a non-nullable enum; its default is `None`.
- **Unknown values.** Callers proceed only on `is EntitlementDecision.Granted`, so an undefined value is a denial (P-10).
- **Cancellation.** It propagates `OperationCanceledException`, and the transaction rolls back.

### 6.2 Default provider and registration (`DocRelay.Billing.Infrastructure`)

```csharp
namespace DocRelay.Billing.Infrastructure.Entitlements;

/// <summary>
/// The fail-closed default until B01 (ADR-015 §7): None for every workspace and dimension; reads no data. Outside an active
/// tenant unit of work, or without an entered workspace, it throws (a bypass of the transaction boundary is a 500, never an
/// answer).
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
- **Lifetime:** scoped. A singleton would capture the root scope, whose unit of work is never active, so every check
  would throw. NC-E15 shows this fails closed (500) and is caught by T-07.
- **Single registrant:**
  - the guard rejects an earlier registration;
  - T-07 (resolution in the real hosts) and ARCH-E2 (one production implementation) reject a later one, which DI
    would otherwise resolve last.
- **Missing registration:** the dispatcher resolves the handler before any behavior (`Dispatcher.cs:66`). A gated
  handler that cannot be constructed fails with 500 for every **authenticated** caller that passed CSRF and binding,
  ahead of 404 and 403, and commits nothing. An anonymous caller still gets 401 from the middleware first (T-08).
- **B01 replacement:**
  - B01 changes this registration inside the Billing module only, and updates ARCH-E2 and T-07 in its approved change.
  - Its provider must pass `EntitlementQueryContractTests` (T-02) and the transaction-join proof (T-01).
  - The hazard it must avoid: `ExecuteInTenantTransactionAsync` would otherwise open a standalone transaction when no
    unit of work is active (§4).
- **Tests** replace the port only through `afterComposition`.

### 6.3 Enforcement mechanism: an explicit check in each gated command's handling

| Option | Assessment |
|---|---|
| **Explicit call in the gated command's handling** (chosen) | Follows the in-transaction port precedent (`IWorkspaceMembershipGuard` via `ContactWriter.GuardAsync`): no new framework, and ADR-012 allows Application → another module's Contracts. The call may be in `HandleAsync` or in a module Application helper, as C01's writer is, **only if every caller chain reaching it starts at a command `HandleAsync`** (ARCH-E3, §6.8). Inside a registered module cycle the call stands in the handler class itself (ADR-019 Amendment A2.4 (a), ADR019-T01 T8) |
| A reusable guard type | It wraps one line. A guard in BuildingBlocks cannot see a module's Contracts, and one per module duplicates the line |
| A marker interface plus a pipeline behavior | BuildingBlocks may not reference Billing.Contracts; ADR-015 fixes the port's location; and it would run before the in-transaction authorization re-check, changing precedence. Rejected |

**Handler idiom** (illustrated by the probe; written by each gated story):

```csharp
// 1. Every in-transaction authorization re-check the operation needs (membership and role, an invitation, a recipient grant).
// 2. Then:
if (await entitlements.CheckAsync(EntitlementDimension.InviteMember, ct) is not EntitlementDecision.Granted)
{
    return new Error(ErrorCodes.PlanRestricted);
}
// 3. Only now: domain decisions and effects.
```

`IWorkspaceMembershipGuard` admits Owner, Admin and Member. Operations restricted to fewer roles (InviteMember: Owner
or Admin; CreateCheckout: Owner) re-check the role first, in their authorizer or in the transaction, so a Member gets
403 and never 409 (T-05).

### 6.4 Execution order (a gated, idempotent command) and precedence

| # | Stage | Outcome on refusal | In the tenant transaction |
|---|---|---|---|
| 0 | Middleware (`ApiPipeline.cs:144-147`; the `/api/v1` group requires authorization, line 160): rate limiter → authentication → CSRF → authorization | 429; 401; 403 `CSRF_INVALID` | no |
| 1 | Endpoint: binding, `RequireIdempotencyKey` | 400; 428 | no |
| 1a | Dispatcher resolves the handler (`Dispatcher.cs:66`) | 500 if it cannot be constructed (for example, no port registered) | no |
| 2 | `AuthorizationBehavior` → authorizer (membership, role) → `WorkspaceScope.Enter` | 404, 403 | no |
| 3 | `ValidationBehavior` | 400 `VALIDATION_FAILED` | no |
| 4 | `TransactionBehavior` opens the unit of work | 503 if unavailable | begins |
| 5 | `IdempotencyBehavior.ReserveAsync` | `Replay` → `ReplayAsync` (§6.5); 409 `IDEMPOTENCY_CONFLICT`; 409 `OPERATION_IN_PROGRESS` | yes |
| 6 | Handler: in-transaction authorization re-check (membership share lock RS-37; role; invitation or recipient grant) | 404 / 403 | yes |
| 7 | Handler: **`IEntitlementQuery.CheckAsync`** | **409 `PLAN_RESTRICTED`** | yes |
| 8 | Handler: domain or state checks; the business mutation | 404 / 412 / 422 / 409 | yes |
| 9 | Handler: `AuditRequested` and outbox events | — | yes |
| 10 | `IdempotencyBehavior`: success → `CompleteAsync`; failure → `AbandonAsync` (no-op) | — | yes |
| 11 | `TransactionBehavior`: success → commit; failure or exception → rollback | — | ends |

**Precedence (I-6, OD-7):**
- **Order:** 429 > 401 > 403 `CSRF_INVALID` > 400 binding / 428 > (500 if the handler cannot be constructed) > 404 >
  403 > 400 validation > idempotency conflict or in-progress > `PLAN_RESTRICTED` > domain and state errors (including a
  resource 404, 412, 422 and 409).
- **Rationale: the lock order of the entitlement evaluation (I-6),** scoped to that evaluation only:
  idempotency reservation (step 5) → authorization re-check (step 6, the membership share lock) → entitlement read
  (step 7, B01) → domain (step 8). It does **not** fix the order of future quota reservations (§11).
- **Consequence:** a workspace without the plan gets `PLAN_RESTRICTED` even for a request that would later fail a
  domain check.
- **Information exposure:**
  - For member-scoped operations, a revoked or foreign caller gets 404 and a Viewer gets 403, so none of them learns
    the plan.
  - Invitees (`AcceptInvitation`) and recipients (`InitializeUpload`) can receive `PLAN_RESTRICTED`, as the API
    Specification lists. That is a decision for W03 and D02, not ENT-00.

### 6.5 Authorization and idempotency semantics (ADR-014 unchanged)

| Case | Behavior | Basis |
|---|---|---|
| Denied first execution | `PLAN_RESTRICTED` → `AbandonAsync` → rollback. No reservation, receipt, business row or outbox row remains, including effects written earlier in the transaction (T-03). A same-key retry re-runs in full | ADR-014: "a failure Result means nothing was committed … a corrected retry is possible" |
| Same key, different payload after a denial | a new request (no reservation exists) → `PLAN_RESTRICTED`, not `IDEMPOTENCY_CONFLICT` | P-03 |
| Concurrent same-key requests while denied | the second waits on the first's uncommitted reservation; after rollback it reserves and is denied too | ADR-014 A3; T-04 |
| Same-key retry after a provider exception | the exception rolls back, removing the reservation; the retry reserves again (never stuck in progress) | ADR-014 A3/U8; T-09 |
| Replay of an earlier success | re-authorized (stages 2 and 6); `ReplayAsync` returns the receipt's resource; **no entitlement check**, because a replay creates no effect | ADR-014 A3 (read-only replay); OD-2 |
| A caller who lost authorization | 404 (revoked) or 403 (downgraded), before entitlement evaluation, for new requests and replays; no receipt disclosed | ADR-014 U7; C01 IDEM-12 |
| Entitlement changed after an earlier success | a new key → `PLAN_RESTRICTED`; a replay of the old key → the original resource (OD-2) | P-07 |
| A plan change racing a gated command | nothing to race under `None`; B01's provider serializes in the same transaction (I-6 lock order) | B01 obligation (§11) |

**Non-idempotent gated commands:** none today. All nine operations list `IDEMPOTENCY_CONFLICT`.

### 6.6 Error mapping

| Situation | Response |
|---|---|
| `None`, or any value other than `Granted` | 409 `PLAN_RESTRICTED`: problem+json with only `type`, `title` (TR/EN), `status`, `code` and `traceId`. No dimension, operation or plan text, and no exception is logged (T-06) |
| Provider infrastructure failure (exception) | 500 `INTERNAL_ERROR` through the unhandled-exception path, without detail; rollback. Never `PLAN_RESTRICTED`, never Granted (OD-3) |
| Called outside the transaction or without a scope | `InvalidOperationException` → 500; rollback (a programming error, made visible) |
| No provider registered | 500 at handler resolution (stage 1a), for authenticated callers past CSRF and binding; anonymous callers get 401 first |
| Authorization failure | 401 / 404 / 403 (stages 2 and 6); never `PLAN_RESTRICTED` |
| Quota | not produced by this port (§11) |

**No new error code, no OpenAPI change, no production route.**

### 6.7 Invariants and failure modes

| ID | Invariant |
|---|---|
| I-1 | The default provider answers `None` for every workspace and dimension and reads no data |
| I-2 | Exactly one production provider is resolvable in each host, scoped, registered by the Billing module |
| I-3 | Evaluation happens only inside the command's active tenant unit of work, for the entered workspace; otherwise the provider throws before any data access |
| I-4 | A denial leaves no business row, outbox row, reservation or receipt |
| I-5 | Only `Granted` permits; default, unknown and undefined values deny |
| I-6 | Precedence of §6.4, and the lock order of the entitlement evaluation: reservation → authorization re-check → entitlement read → domain |
| I-7 | Ungated operations never evaluate the port; no plan-gated operation is routed by ENT-00 |
| I-8 | The dimension set equals the API contract's gated operations |
| I-9 | The probe exists only in the test assembly and test host |

| Failure | Outcome | Detected or prevented by |
|---|---|---|
| A default provider that allows | the probe returns 201 | P-01 (NC-E01) |
| No provider registered | 500 for every caller; nothing committed | T-08 |
| A second, allow-all registration | rejected at startup (earlier) or by the tests (later) | U-05, T-07, ARCH-E2 (NC-E10, NC-E14) |
| A singleton registration | every check throws (500); fails closed | T-07 lifetime (NC-E15) |
| Default, unknown or undefined decision | denial | U-02, P-10 (NC-E04) |
| Unknown dimension | impossible (private constructor); drift detected | ARCH-E4, T-11 (NC-E11) |
| Cross-workspace evaluation | impossible through the port; the provider reads under RLS for the entered scope | P-09, T-01 |
| A provider that evaluates outside the command transaction (standalone transaction) | must throw instead | T-02, T-01 (NC-E13) |
| Provider failure | 500, rollback, no reservation left behind | P-05, T-09 |
| Cancellation | `OperationCanceledException`, rollback | U-03, T-02 |
| An effect written before the check, then a denial | rolled back | T-03 (NC-E05) |
| Concurrent same-key requests while denied | both denied, nothing left | T-04 |
| Leakage in the denial body or logs | none | T-06 |
| An effect outside the transaction (email, object storage) before the check | not undone by rollback | **convention** (§6.8); each gated story's review |
| A gate on an ungated operation | detected | ARCH-E5, the W01 and C01 suites (NC-E09) |
| The probe reaching production | impossible | the existing `OpenApiRouteContractTests.Every_runtime_api_operation_is_in_the_contract` (production host), and ARCH-E6 (no probe type in production assemblies) |

### 6.8 Programming contract

| Enforced by a test | Convention, enforced by review |
|---|---|
| I-1..I-5, I-8, I-9 (§9); I-6 and I-7 on the probe and on Identity, Workspaces, Contacts and Templates | The check comes after every in-transaction authorization re-check and before any effect, including non-transactional ones. **I-6** in each gated story (proven there, §11). **I-7** for ungated operations inside modules that also have gated ones (Collections, Documents, Billing, and Workspaces after W03): each gated story's IL check also asserts that no ungated handler of its module reaches `CheckAsync` |
| ARCH-E3: a call site of `CheckAsync` is allowed only in a module Application type, and only if **every** caller chain reaching it inside that assembly starts at a command `HandleAsync`. Rejected: any chain from `ReplayAsync`, `IRequestAuthorizer.AuthorizeAsync`, a query handler or an integration-event handler; any Endpoints, Infrastructure, BuildingBlocks or host assembly; and any interface or delegate dispatch the analysis cannot resolve (`IlCalls.Unresolved` stays empty). It guards future stories; there are no production callers today. Inside a registered module cycle ADR-019 Amendment A2.4 is stricter: the call stands in the handler class, and a listed re-check comes first | The gate idiom is `is not EntitlementDecision.Granted` |
| The provider implementation contract (T-02), the transaction join (T-01) | Each gated story proves its own gate (§11) |

## 7. Plan-gated operations and their owners

Derived with the validator's rule: operations whose API Specification errors list `QUOTA_EXCEEDED` or
`PLAN_RESTRICTED` (API_Specification.md lines 372, 408, 837, 882, 927, 999, 1026, 1210, 1412; `plan_gated_stories()`
returns their stories). The set equals ADR-015 §7's list and the nine OpenAPI 409 blocks (`S10_37` uses camelCase
`operationId`s). No mismatch.

| Operation | Route | Owner (module) | Depends on ENT-00 |
|---|---|---|---|
| InviteMember | `POST /workspaces/{workspaceId}/invitations` | W03 (Workspaces) | yes (direct) |
| AcceptInvitation | `POST /invitations/accept` | W03 (Workspaces) | yes (direct) |
| CreateCollectionDraft | `POST /workspaces/{workspaceId}/collections` | K01 (Collections) | yes (direct) |
| SendCollection | `POST …/collections/{collectionId}/send` | K02 (Collections) | yes (transitive) |
| ReopenCollection | `POST …/collections/{collectionId}/reopen` | K04 (Collections) | yes (transitive) |
| CreateBatch | `POST /workspaces/{workspaceId}/batches` | K05 (Collections) | yes (transitive) |
| RetryBatchItems | `POST …/batches/{batchId}/retry` | K05 (Collections) | yes (transitive) |
| InitializeUpload | `POST /recipient/requirements/{requirementId}/submissions/{submissionId}/uploads` | D02 (Documents) | yes (transitive) |
| CreateCheckout | `POST /workspaces/{workspaceId}/billing/checkout` | B03 (Billing) | yes (transitive) |

**Not gated:** CreateWorkspace and settings (W01/W02), the six Contacts operations (C01), templates (T01–T03), the
owner membership.

## 8. Test-only gated probe (§10.37 PLAN_RESTRICTED)

- **Where:**
  - `tests/DocRelay.IntegrationTests/Billing/EntitlementProbe.cs`: the test-only `EntitlementProbeEndpoints`
    (`IEndpointModule`); `GatedProbeCommand(WorkspaceId, OperationName, Variant, Idempotency)` (`ICommand`,
    `IIdempotentCommand`); its authorizer, validator and handler.
  - Registered and mapped only by `TestApiHost`, next to `PipelineProbeEndpoints`. Never in `ApiModuleCatalog`, the
    Worker or `openapi.yaml`.
  - Route: `POST /api/v1/probe/workspaces/{workspaceId}/gated/{operationName}`. The test resolves the name through
    `EntitlementDimension.All`; there is no production parser.
- **Host:** always `SessionTestKit.StartWorkspacesAsync(durableIdempotency: true)`: real business sessions, real
  tenant persistence on an isolated PostgreSQL 17.8 database with the runtime role and RLS, and the durable
  `PostgresIdempotencyStore`. Each P-test starts with a composition self-check (T-13).
- **Production abstractions exercised:**
  - the `ApiHost` pipeline: authentication, CSRF, `RequireIdempotencyKey`;
  - `AuthorizationBehavior` with an authorizer on `IWorkspaceAccessQuery` (active member of an active workspace,
    else 404). For `Variant = adminOnly` it returns 403 for a Member;
  - `ValidationBehavior`, `TransactionBehavior`, `IdempotencyBehavior`;
  - `IWorkspaceMembershipGuard`;
  - the production `BillingModule` registration of `NoEntitlementQuery`;
  - `IOutbox`, and the production problem mapping.
- **Handler:**
  1. `RevalidateWriteAsync` (404 / 403).
  2. For `Variant = effectFirst`: enqueue the probe event now (T-03); it is the variant's only enqueue.
  3. `CheckAsync(dimension)`; anything but `Granted` → `PLAN_RESTRICTED`.
  4. Unless `effectFirst`: enqueue `AuditRequested("probe.gated", …)`. Return the id.
  5. `ReplayAsync`: the guard, then the receipt's id. No entitlement check.
- **Observation:**
  - The status, the problem body (T-06) and the TR/EN title.
  - Effects are counted by **one shared function** for P-01, P-02, T-03 and T-04. It counts, for the workspace,
    probe-action `messaging.outbox` rows, `messaging.idempotency_requests` rows for the probe operation, and rows in any
    `billing` table. It is used as a before/after delta, because W01 bootstrap already wrote `WorkspaceCreated` and
    `AuditRequested` rows.
- **Positive control (P-02):** the same database, a host whose `afterComposition` replaces the port with a test-only
  `GrantingEntitlementQuery`. Result: 201, a delta of exactly one outbox row and one receipt; a replay gives the same id
  and no second row.
- **Production exclusion:** the types exist only in the test assembly. `OpenApiRouteContractTests` checks the
  production route set; ARCH-E6 checks that no production assembly contains a probe type.

## 9. Verification matrix (implementation-independent)

**Executable in ENT-00:**

| ID | Scenario (setup) | Expected | Level | Invariant |
|---|---|---|---|---|
| U-01 | `NoEntitlementQuery` for every dimension in two entered workspaces | `None` | unit | I-1 |
| U-02 | `default(EntitlementDecision)`; enum members | `None`; exactly {None = 0, Granted = 1} | unit | I-5 |
| U-03 | null dimension; cancelled token; no active unit of work; no entered workspace | `ArgumentNullException`; `OperationCanceledException`; `InvalidOperationException` ×2 | unit | I-3 |
| U-04 | `NoEntitlementQuery`'s constructor dependencies; `billing` schema tables | only `ITenantUnitOfWork` and `IWorkspaceScope`; no table (existing `MigrationHistoryTests` pin) | unit | I-1 |
| U-05 | `BillingModule.AddServices` after an `IEntitlementQuery` is registered | throws | unit | I-2 |
| T-02 | abstract `EntitlementQueryContractTests` on real PostgreSQL, with fixture hooks: build the provider on the real `TenantUnitOfWork`; configure a grant for workspace A only; inject a fault. Cases: (a) scope entered, no unit of work; (b) no scope; (c) cancelled token; (d) every dimension with nothing configured; (e) the grant for A, evaluated in B; (f) an unconfigured dimension in A; (g) an injected fault. **Observation for (a)/(b):** the scope's executor never becomes active and no runtime connection is opened (a counting wrapper on the runtime data source), and no new session appears in `pg_stat_activity` for the isolated database. Run on `NoEntitlementQuery` now; (e)–(g) are N/A for it (it reads no data) and mandatory for B01 | (a)/(b) throw, nothing opened; (c) `OperationCanceledException`; (d), (e), (f) `None`; (g) throws, never Granted | contract | I-1, I-3 |
| T-07 | production API host (`WebApplicationFactory<ApiEntryPoint>`, Development, so scope validation is on) and built Worker host (`WorkerHost.CreateBuilder(...).Build()`): resolve `IEnumerable<IEntitlementQuery>` in a scope; resolve twice in one scope and once in each of two scopes | exactly one `NoEntitlementQuery`; the same instance within a scope and different instances across scopes (scoped) | composition | I-2 |
| T-08 | `afterComposition: RemoveAll<IEntitlementQuery>`; the probe as member, outsider and anonymous caller | member 500; outsider 500 (resolution precedes authorization); anonymous 401 (middleware first); no delta | integration | I-2 |
| ARCH-E1 | Billing.Contracts references nothing; the types are an enum, a sealed class with a private constructor, and an interface | pass | architecture | R3 |
| ARCH-E2 | production implementations of `IEntitlementQuery` | exactly `NoEntitlementQuery` | architecture | I-2 |
| ARCH-E3 | the call-site predicate (§6.8) over production assemblies, **plus the fixture self-test T-10** | pass; a guard for future stories (no production callers today) | architecture | I-3 |
| T-10 | ARCH-E3 predicate on fixture types in the architecture-test assembly: `HandleAsync` direct (accept); a helper reached only from `HandleAsync` (accept); a helper shared by `HandleAsync` and `ReplayAsync` (reject); a helper reached through an interface (reject, unresolved); an authorizer, a query handler, `ReplayAsync`, an integration-event handler and an Infrastructure type (reject) | as listed | architecture | I-3 |
| ARCH-E4 / T-11 | `EntitlementDimension.All` names vs the API Specification headings (validator rule) and `openapi.yaml` operationIds (camelCase mapping: first letter lower-cased) | equal sets | architecture | I-8 |
| ARCH-E5 | Identity, Workspaces, Contacts, Templates assemblies | reference no Billing assembly (Workspaces: the existing §10.36 guardrail) | architecture | I-7 |
| ARCH-E6 | production assemblies | contain no probe type | architecture | I-9 |
| P-01 | **§10.37 PLAN_RESTRICTED:** the probe for each of the nine dimensions, as an active member, on the `None` host | 409 `PLAN_RESTRICTED`; TR/EN title; zero delta | integration (real PostgreSQL) | I-1, I-4 |
| P-02 | positive control on the granting host | 201; delta exactly one outbox row and one receipt; a replay gives the same id and no second row | integration | — |
| T-03 | `Variant = effectFirst`, `None` host | 409; zero delta (the earlier outbox row is rolled back) | integration | I-4 |
| T-03b | positive control of T-03: `Variant = effectFirst` on the granting host | 201; delta exactly one outbox row (the counting function sees the variant's write) | integration | I-4 |
| P-03 | after a denial: same key, different payload; then the same key on the granting host | 409 `PLAN_RESTRICTED`; then 201 | integration | I-4 |
| T-04 | concurrent same-key requests while denied. A gate provider holds request 1 after its reservation; request 2 is confirmed waiting in `pg_locks` before the release, under the 5 s `lock_timeout` | both 409; zero delta | integration | I-4 |
| P-04 | anonymous with valid CSRF; signed-in outsider; removed member; Viewer | 401; 404; 404; 403; never 409; zero delta | integration | I-6 |
| T-05 | `Variant = adminOnly` called by a Member | 403, never 409 | integration | I-6 |
| T-06 | the denial body and the host's captured logs (`SessionTestKit.Logs`, the kit's log provider) | only `type`, `title`, `status`, `code`, `traceId`; no dimension or plan text; no Error-level log or exception | integration | §6.6 |
| P-05 / T-09 | a throwing provider; then the same key on the `None` host | 500 `INTERNAL_ERROR`, no detail, zero delta; then 409 (never `OPERATION_IN_PROGRESS`) | integration | I-3, I-4 |
| P-06 | a recording provider | sees an active unit of work and the entered workspace equal to the route's | integration | I-3 |
| T-01 | a test-only provider reads `txid_current()`, `pg_backend_pid()` and `current_setting('app.workspace_id')` through `BillingDbContext.ExecuteInTenantTransactionAsync`; the probe reads the same through `MessagingDbContext` in the same request | equal txid and pid; workspace = the route's | integration | I-3 |
| P-07 | success on the granting host, then the `None` host (same database): replay of that key; a new key | the original resource (OD-2); 409 | integration | OD-2 |
| P-08 | success, then the caller is removed; replay | 404, no receipt disclosed | integration | I-6 |
| P-09 | a member of A on B's route | 404; the recording provider never sees B | integration | I-3 |
| P-10 | a provider returning `(EntitlementDecision)2` | 409 | integration | I-5 |
| T-13 | a self-check at the start of every P-test | `PostgresIdempotencyStore`, the real tenant unit of work, and the intended provider are resolved | integration | — |

**Regression (existing, unchanged):**
- the full backend suite, including W01 `S10_36`, `S10_37_W01_part` (the nine gated routes stay 404), the C01 suites,
  `WorkspaceBootstrapGuardrailTests`, `DependencyRulesTests`, `MigrationHistoryTests` and `OpenApiRouteContractTests`;
- `check_dependency_plan.py` and its script tests;
- oasdiff: no change.

**Future-story obligations:** §11 (not executable in ENT-00).

## 10. Negative controls (planned; run in WP3 under the repository's mutation policy)

| ID | Mutation | Killed by | Invariant |
|---|---|---|---|
| NC-E01 | `NoEntitlementQuery` returns `Granted` | P-01 | I-1 |
| NC-E02 | the probe handler skips `CheckAsync` | P-01 | I-1 |
| NC-E03 | the check is moved into the probe's authorizer (outside the transaction) | P-01 (500, not 409); P-06 | I-3 |
| NC-E04 | the gate is written `== None` instead of `is not Granted` | P-10 | I-5 |
| NC-E05 | `TransactionBehavior` commits a failure `Result` | T-03 (outbox delta), P-01 (reservation delta), P-03 (`IDEMPOTENCY_CONFLICT` instead of 409), T-04 (`OPERATION_IN_PROGRESS`) | I-4 |
| NC-E06 | `IdempotencyBehavior` calls `CompleteAsync` on failure with a constructed receipt (`new IdempotencyReceipt(null, 409)`, not `CreateReceipt(result.Value)`, which would throw) | to be run; expected **equivalent** under the durable store (the rollback removes the receipt). Counted only if a test fails; an equivalence claim is recorded only with the run | — |
| NC-E07 | `ProblemCatalog` maps `PLAN_RESTRICTED` to 403 | P-01 | §6.6 |
| NC-E08 | K01's `added_dependency` on ENT-00 removed | `check_dependency_plan.py` script test | R6 |
| NC-E09 | Contacts' create handler calls the port | ARCH-E5; the C01 integration suite | I-7 |
| NC-E10 | a second `IEntitlementQuery` registered after Billing | T-07; ARCH-E2 | I-2 |
| NC-E11 | a dimension removed from `All` | ARCH-E4 / T-11 | I-8 |
| NC-E12 | `ReplayAsync` calls `CheckAsync` | P-07 | OD-2 |
| NC-E13 | `NoEntitlementQuery`'s unit-of-work precondition removed | U-03, T-02 | I-3 |
| NC-E14 | the `BillingModule` single-registration guard removed | U-05 | I-2 |
| NC-E15 | the provider registered as a singleton | T-07 (lifetime); P-01 (500) | I-2 |
| NC-E16 | the ARCH-E3 predicate weakened (accepts an authorizer, or follows only one level of callers) | T-10 | I-3 |
| NC-E17 | the T-01 test provider resolves `BillingDbContext` from a new `IServiceScope` | T-01 (scope refusal → 500, or a different txid or pid) | I-3 |

Equivalent, masked or compile-only outcomes are not counted as killed.

## 11. Obligations carried forward (not ENT-00; not marked complete)

**B01 (replaces the default):**
- **Provider:** registered inside the Billing module, updating ARCH-E2 and T-07.
- **Tests it must pass:** `EntitlementQueryContractTests` (T-02) and the transaction-join proof (T-01).
- **What the provider must do:**
  - read through `BillingDbContext` in the caller's transaction, under RLS for the entered scope, and never open a
    standalone transaction;
  - return `None` for an unconfigured dimension;
  - throw on failure;
  - keep **no entitlement cache across requests** (SAD: eventual consistency only for the dashboard, never for
    permissions or quotas);
  - follow the I-6 order for the entitlement read.
- **Provisioning:** trials from `WorkspaceCreated` (inbox), and reconciliation of earlier workspaces (the owner counts
  as seat 1). *Superseded in part by ADR-015 A10 (owner, 2026-12-20, B01): B01 provisions from `WorkspaceCreated`
  deliveries only; the reconciliation of earlier workspaces is the pre-deployment gate `RECON-01`.*
- **Quotas (B01 with K02):** `QUOTA_EXCEEDED` (counters, reservations) as a separate approved contract. It defines its
  own lock order, consistent with I-6, and never upgrades a share lock taken by the entitlement read on the same row
  within one command (that upgrade can deadlock two concurrent gated commands).
- **CreateCheckout:** with B03, define what checkout is gated on. Under `None`, checkout is refused, so a workspace
  without a plan cannot buy one until B01/B03 define it; consistent while B03 depends on B01 (owner awareness, §13).
- **Module cycle:** subject to OD-6.

**Every gated story (W03, K01, K02, K04, K05, D02, B03):**
- call the port after every in-transaction authorization re-check and before any effect, with its dimension, from
  command handling (ARCH-E3 applies);
- add a real-PostgreSQL test proving 409 `PLAN_RESTRICTED` with no effect for its operation;
- add an IL check that its handling calls `CheckAsync` and reads its dimension, and that no ungated handler of its
  module reaches `CheckAsync` (I-7);
- never call the port on replay.

**Story-specific:**
- **W03:**
  - Workspaces references Billing.Contracts, so W01's §10.36 guardrail must be narrowed by an approved change: Contracts
    only, and creation never calls the port. This is also subject to OD-6.
  - **Design question for W03:** how `AcceptInvitation` (a non-member invitee) is scoped to the invitation's workspace.
    Any extension of `WorkspaceScope.Enter` needs ADR-013 decision-3 review.
- **D02:** `InitializeUpload` is recipient-scoped; the recipient grant must establish the collection's workspace scope
  before the check (D02 design).
- **K05 and B01:** decide whether entitlement is re-checked when the Worker processes batch or retry items.

**W03 and K01** keep their `added_dependency` on ENT-00.

**Unrelated open obligations stay open:**
- K01's behavioural snapshot test;
- W04 and H04;
- AT-01;
- D01-T04;
- G01-T04 and the source-integrity proposal;
- the Ops-surface design obligation;
- `?search=` redaction;
- the production-readiness and legal gates.

## 12. Work packages, effort and file-level scope

**Work packages:**
- **WP1:** this note, the architect review rounds, and the owner's approval (including OD-6).
- **WP2 (about half a day):** the contracts, `NoEntitlementQuery`, and the registration. Test-first, from §9.
- **WP3 (about 1.5 to 2 days):**
  - the unit, contract, composition, architecture and probe tests (including T-01, T-03, T-04);
  - the negative controls;
  - the evidence;
  - the code and security reviews;
  - CI.

**Total:** about two to three working days, plus review rounds.

**Main risks:**
- contract choices that are expensive to change (OD-1, OD-2, OD-4, OD-6);
- a probe that misses the real path, addressed by T-13 and P-02;
- the concurrency test's synchronization (T-04 uses an explicit lock observation, not sleeps).

**Proposed files (implementation PR):**

| File | Change |
|---|---|
| `src/Modules/Billing/DocRelay.Billing.Contracts/Entitlements.cs` | new (location per OD-6) |
| `src/Modules/Billing/DocRelay.Billing.Infrastructure/Entitlements/NoEntitlementQuery.cs` | new |
| `src/Modules/Billing/DocRelay.Billing.Infrastructure/BillingModule.cs` | registration with the guard |
| `tests/DocRelay.UnitTests/Billing/EntitlementTests.cs` | U-01..U-05 |
| `tests/DocRelay.IntegrationTests/Billing/EntitlementQueryContractTests.cs` | T-02 (abstract), plus the `NoEntitlementQuery` fixture |
| `tests/DocRelay.IntegrationTests/Billing/EntitlementProbe.cs`, `EntitlementGateTests.cs`, `EntitlementCompositionTests.cs` | the probe; P-01..P-10, T-01, T-03..T-09, T-13 |
| `tests/DocRelay.IntegrationTests/Api/TestApiHost.cs` | registers and maps the probe (test-only) |
| `tests/DocRelay.ArchitectureTests/EntitlementArchitectureTests.cs` | ARCH-E1..E6, T-10, T-11 |
| `docs/evidence/ENT-00.md` | implementation evidence |

**Not changed:**
- no migration, SQL, grant or RLS;
- no OpenAPI, error catalog or localized text;
- no production route;
- no package or lock file;
- no Workspaces, Contacts, Identity or Templates code;
- no selector change.

**Completion:** a separate post-merge PR (§2).

## 13. Owner decisions

| ID | Decision | Recommendation |
|---|---|---|
| OD-1 | Dimension identity | the closed set keyed by the nine gated operation names, drift-tested. Cost: a new gated operation changes the contract, the specification and the dependency together. Capability keys are deferred to B01 |
| OD-2 | A replay of an earlier success is re-authorized but not re-entitled | yes: no new effect (ADR-014 A3) |
| OD-3 | A provider failure is 500 `INTERNAL_ERROR`, never `PLAN_RESTRICTED` | yes |
| OD-4 | No workspace parameter; the entered, authorized scope is evaluated | yes (ADR-014 A5: jobs enter a scope through pipeline commands) |
| OD-5 | One amendment item; no status transition before completion; completion in a separate post-merge PR to `amendment_progress.json` | yes (W00, F04-T04, I01-T04 precedent) |
| **OD-6** | **Port location vs module acyclicity.** ADR-012 (line 48) and SAD §03 (line 81: "Module dependencies must not form cycles; use events to remove cycles") require an acyclic module graph, and `FindModuleCycles` reports Contracts-only cycles (`DependencyRulesTests.Module_cycle_through_contracts_is_reported`). A story that references the port (W03: Workspaces; K01: Collections; D02: Documents) plus B01 referencing that module's Contracts (for example, Billing → Workspaces.Contracts for the typed `WorkspaceCreated` and member counts) creates a cycle. **ENT-00 itself creates no cycle** (it adds no consumer). Options: **(a)** amend ADR-012 and SAD §03 to allow a module-level cycle only when every edge in it targets a dependency-free Contracts project (the project graph stays acyclic), and replace `Module_cycle_through_contracts_is_reported` by a stricter test (a cycle is reported unless every edge targets Contracts); loosening an enforced rule is HIGH. **(b)** move the port to a neutral, dependency-free Contracts location (amends ADR-015 §7; moves this design's file and any story already referencing it). **(c)** follow SAD's "use events" without compile-time types: B01 consumes `WorkspaceCreated` without a reference to Workspaces.Contracts, **together with** a member count that needs no compile-time reference | **(a)**: the smallest rule change; the port stays where ADR-015 puts it, and ENT-00 needs no change. Approving ENT-00 now is sound under any option (ENT-00 adds no cross-module edge). **Deadline:** the ADR is decided before the first story that references the port (W03, K01 or D02) or B01, whichever comes first; under (b) that avoids moving consumer code |
| **OD-7** | Precedence (§6.4) and the lock order **of the entitlement evaluation** (I-6): reservation → authorization re-check → entitlement read → domain, as a cross-story rule. Quota reservations are not bound by it (§11) | yes |
| Awareness | `CreateCheckout` is refused under `None` until B01/B03 define its meaning | record only |

## 14. Non-goals

The following are not in ENT-00:
- B01, B03, W03, K01, K02, K04, K05, D02, T01–T03, D01, D01-T04 and G01-T04;
- pricing tiers, quotas, usage counters, reservations, trials, subscriptions or payment integration;
- any gated product operation;
- a billing table or migration;
- a permission framework;
- a global middleware or pipeline behavior;
- a selector change;
- the ADR for OD-6 (owner's choice of timing).

## 15. Architect review record

**Round 1, on revision 1 (`471ebe0`): no Blocker; 4 Major, 9 Minor, 7 Nit. Verdict: approve after corrections.** All
were verified against the sources before being applied in revision 2.

| Finding | Disposition in revision 2 |
|---|---|
| **M1:** the Workspaces ↔ Billing module cycle (W03 + B01) | confirmed (`DependencyRules.FindModuleCycles`, ADR-012 line 48); **OD-6** added with options and a recommendation; §11, §14 |
| **M2:** ARCH-E3 is empty today and cannot see the probe (`IlCalls` excludes `*Tests*`) | confirmed; ARCH-E3 recast as a future-story guard with the fixture self-test T-10; NC-E03 and NC-E12 re-attributed; NC-E16 added |
| **M3:** NC-E05 and NC-E06 masked or equivalent; R8 barely exercised | confirmed; the `effectFirst` variant (T-03); NC-E05 re-attributed; NC-E06 declared equivalent and not counted |
| **M4:** the implementation contract is untested beyond the default; standalone-transaction hazard (`TenantTransactionExtensions.cs:26-36`) | confirmed; `EntitlementQueryContractTests` (T-02) and the join proof (T-01); B01 obligations; §4, §6.2 |
| Minor 1: idiom too narrow (roles, invitees, recipients, Worker) | §6.3, §6.4, §11 rewritten; T-05; W03 and D02 items made design questions |
| Minor 2: the C01 shared-writer precedent | ARCH-E3 allows a helper called from command handling |
| Minor 3: operationId casing | §6.1 doc comment and ARCH-E4/T-11 mapping |
| Minor 4: probe host flags; counting | §8 host via `StartWorkspacesAsync(durableIdempotency: true)`, T-13, one delta function |
| Minor 5: C-01..C-03 | replaced by T-07 (real hosts) and T-08 (`RemoveAll`); stage 0 recorded in §6.4 |
| Minor 6: precedence as a cross-story rule | justified as the I-6 lock order; **OD-7** |
| Minor 7: completion timing and evidence strength | §2 |
| Minor 8: B01 no cache, contract suite; K05/B01 Worker re-check | §11 |
| Minor 9: leakage, concurrent same key, retry after exception | §6.7; T-06, T-04, T-09 |
| Nits (Enter caller, precedence of endpoint 400/428, non-idempotent "none today", `plan_gated_stories` returns stories, `All` order, ARCH-E6 scope, invariant ids) | applied (§4, §6.1, §6.4, §6.5, §6.7, §7, §8) |

**Reproduction requests R1–R3, run:**
- **R1:** in `176646c`, W00's status went `Proposed` → `Completed`, and the F04 and W01 rows changed only their notes.
  `2da076d` and `aad9e58` each change one row.
- **R2:** `plan_gated_stories()` = `['B03', 'D02', 'K01', 'K02', 'K04', 'K05', 'W03']`, and the validator exits 0.
- **R3:** `9df9dac..471ebe0` adds only `docs/evidence/ENT-00.md`.

**Round 2, on revision 2 (`5525eec`): no Blocker or Major; 8 Minor, 3 Nit. Verdict: further corrections (all Minor).**
All findings were verified (`ApiPipeline.cs:144-147,160`; SAD line 81), then applied in revision 3.

| Finding | Disposition in revision 3 |
|---|---|
| Minor 1: handler resolution placed before the middleware; an anonymous caller gets 401 first | §6.2, §6.4 (stages 0, 1, 1a, 2; precedence), §6.6, T-08 corrected |
| Minor 2: T-03 had no positive control; `effectFirst` would enqueue twice | §8 handler steps; T-03b added |
| Minor 3: T-02's "no transaction opened" was not observable; data-reading cases missing | T-02 rewritten: fixture hooks, observation (connection-counting wrapper, `pg_stat_activity`), cases (e)–(g) mandatory for B01 |
| Minor 4: T-01 had no negative control | NC-E17 |
| Minor 5: the ARCH-E3 helper allowance was not a fail-closed predicate | transitive caller-chain predicate (§6.8); unresolved dispatch rejected; T-10 fixtures; NC-E16 widened |
| Minor 6: OD-6 wording; (c) alone insufficient; (a) needs SAD and test changes; deadline | OD-6 rewritten; deadline "before the first story that references the port, or B01" |
| Minor 7: I-6 too broad (quota locks; reservation omitted) | I-6 and OD-7 scoped to the entitlement evaluation, reservation first; quota lock rule added to the B01/K02 obligation |
| Minor 8: I-6 and I-7 missing from §6.8 | classified with scopes; the gated-story IL obligation covers ungated handlers |
| Nit NC-E06 | exact mutation named; equivalence claimed only with a run |
| Nit T-07 | lifetime checked by resolution in one and two scopes; Development scope validation |
| Nit §4 join mechanism | `ExecuteInTenantTransactionAsync` → `JoinAsync`; the interceptor applies the scope |

## 16. Owner approval and decisions (2026-12-11)

**Approval:** the owner approved design revision 3 in the directive "ENT-00 Design Approval and Implementation
Authorization".
- **Approved design commit:** `dcca7e5`.
- **Verified baseline:** `main` `9df9dac7073bfbaac2428b622744a9dc9c648fa4`.
- **Branch:** `task/ENT-00-entitlement-port`.
- **Risk:** HIGH, confirmed by the owner and by the security review.

| ID | Owner decision | Implemented as |
|---|---|---|
| OD-1 | Approved: the nine canonical gated operations as strongly typed dimensions, kept in sync with the API Specification and the validator; unknown, invalid and default values never grant; the revision-3 signatures unchanged | `EntitlementDimension` (closed, private constructor), drift-tested by ARCH-E4/T-11; signatures exactly as §6.1 |
| OD-2 | Approved with a boundary: a successful replay is re-authorized but not re-entitled when it produces no new effect. A denied or rolled-back first execution leaves no receipt, and its retry runs every check. A revoked or downgraded actor gets no protected replay. **Not generalized:** future operations that issue access grants, upload URLs, credentials, capabilities or other effects must prove their own replay semantics | the probe's `ReplayAsync` runs the membership re-check only (P-07, P-08); P-03 and P-05/T-09 prove the full re-run after a denial or failure; recorded as a per-story obligation (§20) |
| OD-3 | Approved: an explicit non-entitled decision is 409 `PLAN_RESTRICTED`; an unexpected provider failure follows the generic 500 policy; cancellation follows the cancellation policy | P-01, P-05/T-09, U-03, T-02 (c) |
| OD-4 | Approved: no workspace identifier on the port; the authorized tenant context is used; the default enforces the transaction requirement; tenant context is not authentication or authorization | `CheckAsync(dimension, ct)`; `NoEntitlementQuery` requires an active unit of work and an entered workspace; authorization runs first (P-04, T-05) |
| OD-5 | Approved: one amendment item with internal work packages; no status transition before implementation; completion in `amendment_progress.json` after the owner's merge and green `main` CI; never in `progress.json` | no backlog file changed in this PR |
| OD-6 | ENT-00 is authorized under the current architecture rules. **Unresolved:** a separate architecture decision is required before the first of W03, K01, D02 or B01. Preferred direction: a narrowly constrained form of option (a), not a blanket Contracts-cycle exception | §19 |
| OD-7 | Approved within ENT-00: the transaction-bound check is proven. No global future billing lock hierarchy is fixed; B01 and the gated stories analyse the actual subscription, quota, membership and usage lock order when those exist | §6.4's order is stated for the entitlement evaluation only; §20 |

## 17. Implementation evidence

### 17.1 Scope implemented

| File | Content |
|---|---|
| `src/Modules/Billing/DocRelay.Billing.Contracts/Entitlements.cs` | `EntitlementDecision` (`None = 0`, `Granted = 1`), `EntitlementDimension` (nine closed values, `All`, `OperationName`), `IEntitlementQuery.CheckAsync(EntitlementDimension, CancellationToken)`, exactly as §6.1. Dependency-free (the csproj is unchanged and empty) |
| `src/Modules/Billing/DocRelay.Billing.Infrastructure/Entitlements/NoEntitlementQuery.cs` | `None` for every dimension; reads no data; throws `ArgumentNullException` (null dimension), `OperationCanceledException` (cancelled) and `InvalidOperationException` (no active unit of work, or no entered workspace) |
| `src/Modules/Billing/DocRelay.Billing.Infrastructure/BillingModule.cs` | `AddScoped<IEntitlementQuery, NoEntitlementQuery>()`, after a guard that refuses an earlier registration |
| `tests/DocRelay.UnitTests/Billing/EntitlementTests.cs` | U-01..U-05 |
| `tests/DocRelay.ArchitectureTests/EntitlementArchitectureTests.cs`, `EntitlementFixtures.cs` | ARCH-E1..E6, T-10 (fixtures, never executed), T-11 |
| `tests/DocRelay.IntegrationTests/Billing/EntitlementProbe.cs` | the test-only gated probe (endpoint module, command, authorizer, handler) and the controlled test provider |
| `tests/DocRelay.IntegrationTests/Billing/EntitlementTestKit.cs`, `EntitlementGateTests.cs`, `EntitlementQueryContractTests.cs`, `EntitlementCompositionTests.cs` | P-01..P-10, T-01, T-03, T-03b, T-04..T-06, T-08, T-09, T-13; T-02 (a)–(h); T-07 |
| `tests/DocRelay.IntegrationTests/Api/TestApiHost.cs` | registers and maps the probe, next to the F03 pipeline probe (test-only) |

**Not changed:**
- no migration, SQL, grant or RLS;
- no `openapi.yaml`, error catalog or `.resx`;
- no production route;
- no package or lock file;
- no production pipeline, middleware or behavior;
- no Workspaces, Contacts, Identity or Templates code;
- no ADR-012, SAD or module-cycle rule (OD-6);
- no backlog file.

### 17.2 Deviations from the revision-3 matrix (recorded; reviewers agreed)

- **T-01 (transaction-sharing proof).**
  - **Revision 3 said:** compare txid and pid.
  - **Implemented:** the test provider reads, through `BillingDbContext.ExecuteInTenantTransactionAsync`, the number of the probe's own idempotency reservations, plus `current_setting('app.workspace_id')`.
  - **Why it proves the same transaction:** the reservation is uncommitted while the provider runs, and under READ COMMITTED an uncommitted row is visible only inside its own transaction. Seeing 1 therefore proves the same transaction and backend; a separate transaction sees 0.
  - **Why it is not vacuous:** NC-E17 (the provider uses a context from a new scope) fails T-01 with a 500.
- **T-02 observation.** It uses `pg_stat_activity` with a unique `Application Name` on the T-02 host's runtime connections, not a connection-counting wrapper. Case (d) shows the observation is live: a unit of work opens a session.
- **The granting test provider** is `ControlledEntitlementQuery`, with modes None, Granted, Throw, Undefined, Hold and TransactionProbe, rather than a separate `GrantingEntitlementQuery`.
- **The effect counter** counts the probe's outbox events and idempotency rows, plus the **rows** of every `billing` table (`query_to_xml`), excluding the EF migration history. The SQL was checked against a direct count on a populated table (2 = 2).
- **T-02 (b)** ("no workspace") runs without an active unit of work, because the executor refuses to open one without a workspace. "An active unit of work, no workspace" is proven at unit level (U-03).
- **Skipped tests.** T-02 (e/f), (g) and (h) are skipped as N/A for the default provider, which reads no data. Their hooks throw unless overridden, so B01's provider must implement them.

### 17.3 Requirement and invariant results

| # | Requirement / invariant | Result | Tests |
|---|---|---|---|
| R1–R3 | contracts in Billing.Contracts, dependency-free | pass | ARCH-E1, U-02, `DependencyRulesTests` |
| R4–R5, I-1 | the default is registered; `None` for every workspace and dimension; reads no data | pass | U-01, U-04, U-05, T-02 (d), T-07, P-01 |
| R6, I-3 | the check runs inside the command's transaction, for the entered workspace | pass | U-03, T-02 (a)/(b), P-06, **T-01**, P-09, ARCH-E3 + T-10 |
| R7 | `None` → 409 `PLAN_RESTRICTED`, TR and EN titles | pass | P-01 |
| R8, I-4 | no effect on denial (business, outbox, reservation, receipt, billing rows) | pass | P-01, **T-03 / T-03b**, P-03, T-04, P-10 |
| R9 | **§10.37 PLAN_RESTRICTED: the test-only gated probe** | pass | P-01..P-10, T-01, T-03..T-09, T-13 |
| I-2 | exactly one scoped production provider in each host | pass | T-07 (API and Worker), ARCH-E2, U-05, T-08 |
| I-5 | only `Granted` permits | pass | U-02, P-10 |
| I-6 | precedence: 401 / 404 / 403 before `PLAN_RESTRICTED` | pass | P-04, T-05, P-08 |
| I-7 | ungated modules reference no Billing assembly | pass | ARCH-E5; the W01 and C01 suites (full run) |
| I-8 | dimensions = the contract's gated operations | pass | ARCH-E4 / T-11 |
| I-9 | the probe never reaches production | pass | ARCH-E6; `OpenApiRouteContractTests` (full run) |
| OD-2 | a replay is re-authorized, not re-entitled | pass | P-07, P-08 |
| OD-3 | a provider failure is 500 without detail, and leaves no reservation | pass | P-05 / T-09 |
| §6.6 | the denial body has only the problem fields; no error log | pass | T-06, with its live-capture positive control in P-05 |

**§10.37 split preserved:**
- **W01's part** stays W01's: `S10_37_W01_part_…` still finds all nine gated routes unrouted (404) in the full run.
- **ENT-00's part** is proven above: **§10.37 PLAN_RESTRICTED**, P-01 and T-03 together with the probe matrix.

### 17.4 Transaction proof and positive controls

**T-01, transaction sharing:**
- a provider reading through `BillingDbContext` saw its command's **own uncommitted** reservation (count 1);
- it saw `app.workspace_id` equal to the route's workspace;
- with the provider's context taken from a new scope (NC-E17), the request fails with 500.

**P-06 and P-09, scope:**
- the provider ran with an active unit of work and only for the entered workspace;
- a cross-workspace request is 404, and the provider never saw the other workspace.

**P-02 and T-03b, positive controls:**
- **Granted:** 201, and the counter rose by exactly one outbox event and one receipt;
- **replay:** the same id, with no further rows;
- **the effect-first variant, granted:** exactly one row.

The counter therefore sees real effects. The corresponding denials (P-01, T-03) leave zero.

### 17.5 Negative controls (final run on `ae84287`; each mutation applied to a clean tree, built, run, reverted)

| ID | Invariant | Mutation | Expected failing | Actual failing | Reason | Status |
|---|---|---|---|---|---|---|
| NC-E01 | I-1 | NoEntitlementQuery returns Granted | P-01, U-01 | P-01, U-01 | 201 instead of 409; U-01 got Granted | killed |
| NC-E02 | I-1 | the probe handler skips the check | P-01 | P-01 | 201 instead of 409 | killed |
| NC-E03 | I-3 | the check moved into the authorizer (outside the transaction) | P-01, P-06 | P-01, P-06 | 500 instead of 409 (the default throws outside the unit of work) | killed |
| NC-E04 | I-5 | the gate written `== None` | P-10 | P-10 | 201 for (EntitlementDecision)2 | killed |
| NC-E05 | I-4 | `TransactionBehavior` commits a failure `Result` | T-03, P-01, P-03, T-04 | P-01, P-03, T-03, T-04 | effect deltas (1,1,0) and (0,10,0) instead of zero; same-key retries no longer re-run | killed |
| NC-E06 | (defence in depth) | `IdempotencyBehavior` completes a constructed receipt on failure | P-01, P-03, T-03, T-04 | — | all four ENT-00 tests pass: the rollback removes the receipt | **equivalent** for ENT-00 (killed by the existing C01 suite, see note) |
| NC-E07 | §6.6 | `PLAN_RESTRICTED` mapped to 403 | P-01 | P-01 | 403 instead of 409 | killed |
| NC-E08 | R6 | K01's dependency on ENT-00 removed | validator | validator | validator: "plan-gated story K01 must depend (transitively) on ENT-00" | killed |
| NC-E09 | I-7 | Contacts' create handler calls the port | ARCH-E5, C01 AUTHZ-03 | ARCH-E5, C01 AUTHZ-03 | Contacts.Application references Billing.Contracts; a create got 409 instead of 201 | killed |
| NC-E10 | I-2 | a second, allow-all provider registered after Billing | ARCH-E2, T-07, P-01 | ARCH-E2, P-01, T-07 | two providers resolved; ARCH-E2 lists a second implementation; P-01 got 201 | killed |
| NC-E11 | I-8 | a dimension removed from `All` | ARCH-E4/T-11, U-02 | ARCH-E4/T-11, U-02 | set differs from the specification; 8 instead of 9 | killed |
| NC-E12 | OD-2 | `ReplayAsync` calls the port | P-07 | P-07 | replay got 409 instead of the original 201 | killed |
| NC-E13 | I-3 | the default's unit-of-work precondition removed | U-03, T-02 (a)/(b) | T-02 (a)/(b), U-03 | no exception thrown outside the unit of work | killed |
| NC-E14 | I-2 | the registration guard removed | U-05 | U-05 | an earlier registration was accepted | killed |
| NC-E15 | I-2 | the provider registered as a singleton | T-07, P-01, U-05 | P-01, T-07, U-05 | scope validation refuses the singleton (Development); P-01 got 500 | killed |
| NC-E16 | I-3 | the ARCH-E3 root rule disabled | T-10 | T-10 | OrphanGate no longer flagged | killed |
| NC-E17 | I-3 | T-01's provider uses a context from a new scope | T-01 | T-01 | 500 instead of 201 (a context from a new scope) | killed |
| NC-E18 | I-3 (m1) | ARCH-E3 ignores the bootstrap request | T-10 | T-10 | BootstrapHandler and CalledBootstrapHandler no longer flagged | killed |
| NC-E19 | I-3 (m2) | ARCH-E3 checks interface members only at roots | T-10 | T-10 | CalledAuthorizer and ReplayViaHandleHandler no longer flagged | killed |
| NC-E20 | I-3 (Nit 1) | ARCH-E3 exempts bootstrap handlers below the root | T-10 | T-10 | CalledBootstrapHandler no longer flagged | killed |

**Result: 19 of 20 killed by the intended tests for the intended reason; NC-E06 equivalent for ENT-00.** NC-E16 and NC-E18
were first run on `ae84287` and **survived**: the review fixes had added an overlapping interface-member rule, so a
mutation of the root rule alone was masked. The orphan-root fixture (`dc09f5c`) now isolates the root rule; NC-E16, NC-E18,
NC-E19 and NC-E20 were re-run on `dc09f5c` and killed. The other sixteen ran on `ae84287`, whose production code and
integration and unit tests are identical to `dc09f5c` (`dc09f5c` changed two architecture-test files only).

**Notes:**
- **Earlier runs:**
  - In the first run, the mutations NC-E02 and NC-E03 removed the only read of the injected port. The build then failed with CS9113 (an unread parameter is an error under warnings-as-errors), so those runs were **invalid**, not killed. The mutations were rewritten to keep the port referenced.
  - NC-E09 and NC-E10 add a project reference, so their builds use `RestoreLockedMode=false`. Only those mutation builds do; the lock files were reverted with the tree.
  - Test filters are class-qualified. An unqualified `*P_01_*` had also matched C01's `DUP_01_`.
- **NC-E06:**
  - **ENT-00 tests:** equivalent, as predicted. No SQL statement fails on the probe's path, so the rollback removes the constructed receipt.
  - **Existing suites:** the mutation is **killed by the existing C01 suite**: `Duplicate_rules_follow_option_a`, `DUP_01`, `CONC_10` and `PII_01` fail. After a failed statement the transaction is aborted, so the mutated `CompleteAsync` throws.
  - **Conclusion:** it is not counted as an ENT-00 kill, and there is no gap in the existing coverage.

### 17.6 Reviews and dispositions

**`code-reviewer`, on `8474425`: 0 Blocker, 0 Major, 8 Minor, 4 Nit.**

| Finding | Disposition |
|---|---|
| M1 | T-02 (g) made real; (h) added; hooks fail closed |
| M2 | the classifier excludes BuildingBlocks |
| M3 | IL decoded once per assembly. The test was measured at 4 s, so it stays Minor |
| M4 | the real-path check in all 16 gate tests |
| M5 | documented: U-03 carries "active unit of work, no workspace" |
| M6 / M7 / M8 | evidence: §17.2, the counts in §17.7, and §17.5 respectively |
| N1 | P-05 proves the log capture is live |
| N2 | no clearing of the shared bag |
| N3 | ARCH-E6 uses explicit probe type names |
| N4 | the `Billing.` namespace in `TestApiHost` is left as is (it compiles unambiguously) |

**Confirmation on `e3e00d4`:** no open Blocker, Major or Minor. Its Nit 1 is fixed in `ae84287`; Nit 2 is recorded in §18.

**`security-reviewer`, on `8474425`: 0 Blocker, 0 Major, 4 Minor, 6 Nit. HIGH stands.**

| Finding | Disposition |
|---|---|
| m1 | the default answered `None` inside a standalone tenant transaction (reproduced by a temporary test, not committed). ARCH-E3 now rejects the bootstrap request's handler, the only command outside `TransactionBehavior`'s joinable unit of work; the limitation is documented on `NoEntitlementQuery`. No BuildingBlocks API change (owner: no pipeline change) |
| m2 | every node in a chain that implements an interface member other than `ICommandHandler.HandleAsync` is rejected (new fixtures) |
| m3 | as code M1 |
| m4 | the counter counts billing rows |
| n1–n3 | fixed |
| n4–n6 | this evidence; n6 goes into the B01 obligations (§20) |

**Confirmation on `e3e00d4`:** no open Blocker, Major or Minor.
- **Nit 1** (bootstrap below the root): fixed in `ae84287` with the `CalledBootstrapHandler` fixture and NC-E20.
- **Nit 2** (case (g) accepted any exception): fixed. The provider must have been entered, and assertion and cancellation exceptions are not accepted.

### 17.7 Verification run record

**Environment:**
- macOS arm64;
- SDK 10.0.405 with runtime 10.0.16 (`DOTNET_ROOT` and `DOTNET_ROOT_ARM64` pinned to the 10.0.405 installation);
- every test host reported ".NET 10.0.16";
- PostgreSQL 17.8 test containers owned by each run;
- synthetic data only;
- the owner's manual environments (`docrelay-c01-manual-*`, `docrelay-smoke-*`, `docrelay-i01-*`) untouched.

**Backend, at `dc09f5c` (the final code):**
- locked restore with NuGet Audit on (no override anywhere): 0 NU19xx;
- `dotnet list package --vulnerable --include-transitive`: 74 of 74 projects have none;
- Release build: 0 warnings, 0 errors;
- full suite without the `RemoteAws` category: **2,719 total, 2,716 passed, 0 failed, 3 N/A** (reported by the runner as
  skipped). The three are T-02 (e/f), (g) and (h), N/A because the default provider reads no data. They are not "passed";
- the earlier run at `8474425` was 2,718 total, 2,716 passed, 2 skipped. 2,678 before ENT-00 plus 40 = 2,718; the review fixes added (h), giving 2,719.

**ENT-00 tests:**
- unit 7;
- architecture 10;
- integration 24 (gate 16, contract suite 6 with 3 N/A, composition 2).

**After `dc09f5c`:**
- comment wording in six test files;
- one reviewed entry in `scripts/tests/test_ci_scope.py`, later replaced by a classifier rule (below and §22);
- this evidence.

**Repository:**
- **Hygiene, backlog and dependency plan:** passed; the plan is acyclic and approvals and completions are verified.
- **Script tests:** 219 of 219.
- **OpenAPI breaking-change check** against `origin/main`: none (no contract change).
- **Gitleaks 8.30.1** over `origin/main..HEAD`: no leaks.
- **Change classification:** backend only, no frontend and no contract change.

**Script test (history; the current state is §22).**
- **Comments:** the repository's path-reference check first failed on comments that named repository paths. They were
  reworded.
- **The real read:** the check then flagged ARCH-E4's real read of `docs/api/API_Specification.md`, which the classifier
  then treated as documentation.
- **`15c0da4`:** a reviewed `DOCUMENT_POINTERS` entry covered that read.
- **`8d76458`:** the owner did not accept that entry. It was **removed**. `scripts/ci_scope.py` now classifies the
  specification as a backend test input (one exact-path rule), so the read needs no exception.
- **Policy:** `docs/development/CI_EXECUTION_POLICY.md` §2 lists the rule.
- **CI tier:** because `scripts/ci_scope.py` itself changed, the change selects every scope.

**CI:** the PR CI on the exact head is recorded on the PR and in the final report; recording it here would change the head.

## 18. Remaining limitations (owner awareness; no decision required)

- **The runtime precondition cannot tell a standalone transaction from the command's.** `ITenantUnitOfWork.IsActive` is true for both. The only command that can run in a standalone transaction is the workspace bootstrap request, and ARCH-E3 forbids it at any depth. A data-reading B01 provider fails closed there (`RequireJoinable`). This is static enforcement plus the per-story review, not a runtime check.
- **ARCH-E3 keys the bootstrap exclusion on `IWorkspaceBootstrapRequest`.** A future command that runs outside the joinable unit of work without that marker would not be caught. Such a command would itself need an ADR-level change to `TransactionBehavior`.
- **A delegate created inside `HandleAsync` and invoked later** is attributed to `HandleAsync`. This is a convention (§6.8).
- **ARCH-E3 has no production caller today.** It guards the gated stories, and T-10 proves its predicate.
- **T-02 (e/f), (g) and (h)** are N/A for the default and mandatory for B01.
- **The probe exercises the port, not a real gated operation.** Each gated story proves its own gate (§20).

## 19. OD-6: the unresolved architecture decision (deadline)

- **ENT-00 adds no cross-module edge.** It changes no module-cycle rule, and no cycle exception was needed.
- **The decision is still required:** before the first of W03, K01, D02 or B01.
- **Owner's preferred direction:** a narrowly constrained option (a), not a blanket Contracts-cycle exception.
- **The future decision must distinguish:**
  - actual project and assembly reference cycles, which stay prohibited;
  - module-level graph cycles involving dependency-free Contracts;
  - runtime synchronous invocation cycles, which stay prohibited;
  - strongly typed asynchronous event relationships, which are preferred over string-based consumption;
  - cross-module implementation coupling: Domain, Application implementation, Infrastructure and DbContext access, which stay prohibited.
- **Any exception** must be precisely defined, independently reviewed and protected by architecture tests.

## 20. Future obligations (not complete; not ENT-00)

**B01:**
- **Replace the default inside the Billing module,** updating ARCH-E2 and T-07.
- **Pass `EntitlementQueryContractTests`,** implementing `ReadsData`, `GrantAsync`, `RevokeAsync` and `InjectFault`; `InjectFault` breaks only the provider's own data access. Also pass T-01.
- **Read entitlements only in the caller's joinable unit of work,** under RLS, and never open a standalone transaction.
- **Answer `None`** for any unconfigured dimension.
- **Throw on failure.**
- **Keep no cache** across requests.
- **Make the provider's constructor perform no I/O,** because it is constructed before authorization (n6).
- **Trials, reconciliation and quotas** (`QUOTA_EXCEEDED`, a separate contract), each with its own lock analysis (OD-7).
- **With B03:** define what `CreateCheckout` is gated on.

**Every gated story (W03, K01, K02, K04, K05, D02, B03):**
- call the port in command handling after every in-transaction authorization re-check and before any effect, as ARCH-E3 requires;
- prove 409 `PLAN_RESTRICTED` with no effect on real PostgreSQL;
- add an IL check covering its handler, and showing that no ungated handler of its module reaches the port;
- **prove its own replay semantics under OD-2's boundary.** Operations that issue access grants, upload URLs, credentials or capabilities may not assume the replay exemption.

**Story-specific:**
- **W03:** narrow W01's §10.36 guardrail by an approved change (subject to OD-6). Settle how `AcceptInvitation` is scoped.
- **D02:** scope the recipient grant to the workspace for `InitializeUpload`.
- **K05 and B01:** decide whether the Worker re-checks entitlements for batch and retry items.

**Unchanged, still open:**
- K01's behavioural snapshot test;
- W04 and H04;
- AT-01;
- D01-T04;
- G01-T04 and its source-integrity proposal;
- the Ops-surface design obligation;
- `?search=` redaction;
- every production-readiness and legal gate.

## 21. Completion disposition

**Ready for the owner's review.** ENT-00 is not complete:
- **Completion record:** after the owner's merge and a green `main` CI, a separate documentation PR records `amendment_progress.json` `completed.ENT-00` and sets the row status to `Completed`.
- **Evidence for that record:** this file, citing **§10.37 PLAN_RESTRICTED** with P-01 and T-03.
- **Until then:** no backlog file is changed.

## 22. Final owner review and CI coverage correction (2026-12-11)

**Owner disposition.** The implementation and verification report for head `15c0da4` (CI run 48725278990) was accepted,
subject to one CI coverage correction. The following owner dispositions are final.

- **N/A cases accepted.**
  - T-02 (e/f) (data-reading workspace isolation), (g) (provider data-access failure) and (h) (cross-request cache) are
    accepted as N/A for `NoEntitlementQuery` only.
  - They stay **mandatory for B01's data-reading provider**; B01 does not inherit the N/A disposition.
  - **Counts:** 2,719 total, 2,716 passed, 0 failed, 3 N/A. Not "2,719 passed".
- **Negative controls accepted.**
  - 19 killed.
  - NC-E06 is equivalent for ENT-00, with the separate evidence that the existing C01 suite kills it (§17.5).
  - The ENT-00 mutation count is not inflated by that C01 kill.
- **Transaction-boundary limitations accepted** for the current always-denying provider (§18).
  - ARCH-E3, the bootstrap exclusion and the existing production pipeline are kept.
  - **B01 must establish a real joinable-transaction guarantee for its data-reading provider.**
  - The delegate convention and the per-handler verification obligations stay.
  - Static checks alone do not guarantee every future runtime invocation.
- **OD-6** stays unresolved, with its deadline (§19). ADR-012, the SAD and the module-cycle enforcement are unchanged.

**The original coverage gap.**
- **What the entry relied on:** the `DOCUMENT_POINTERS` entry added in `15c0da4` treated a change to
  `docs/api/API_Specification.md` as documentation-only, and relied on the always-on dependency-plan validator.
- **Why that is not enough:** the validator checks only that each owning story **reaches** ENT-00. It does not check that
  the specification's gated operations **equal** `EntitlementDimension` and `openapi.yaml`. A specification-only change
  could therefore drift the entitlement inventory while documentation-only CI stayed green.

**The correction** (commit `8d76458`).
- **`scripts/ci_scope.py`:** one exact-path rule, `docs/api/API_Specification.md` → backend ("read by the entitlement-dimension
  drift test, ENT-00 ARCH-E4").
  - It sits in the block of executable inputs under `docs/`, next to the error catalog, the raw-SQL inventory and the
    storage validation matrix, and before the generic documentation rule.
  - Nothing else under `docs/` changes scope.
  - The workflow, the gate and the conservative classification of CI orchestration files are unchanged.
- **`scripts/tests/test_ci_scope.py`:**
  - the ENT-00 `DOCUMENT_POINTERS` entry is **removed**; no other exception is touched;
  - test 11 no longer asserts the old documentation-only result for the specification;
  - the new test 11b proves:
    - the specification alone selects the backend;
    - together with `openapi.yaml` it gives the full scope;
    - the PRD, the SAD, `Implementation_Guide.md`, the permission matrix, the endpoint catalog and an evidence file stay
      documentation-only;
  - test 17 still proves that a change to the classifier selects every scope;
  - the path-reference guard passes **without** the exception, and is now anchored on ARCH-E4's real read
    (`Path.Combine` segments of the specification), so it cannot pass vacuously.

**Focused verification.**
- **Script tests:** 220 of 220.
- **Controlled drift test.** One temporary, uncommitted mutation: W03's `AcceptInvitation` no longer listed
  `PLAN_RESTRICTED` or `QUOTA_EXCEEDED`, while `InviteMember` stayed gated. Results:
  - **dependency-plan validator:** **passes**. W03 still reaches ENT-00; the gated stories are unchanged;
  - **old classifier (`15c0da4`):** the change is documentation, no scope;
  - **corrected classifier:** **backend**;
  - **ARCH-E4:** **fails** ("Expected: AcceptInvitation").

  The specification was restored byte-identical (same blob hash), and ARCH-E4 passes again. The approved operation
  inventory is unchanged.
- **Production code:** unchanged since `dc09f5c`. The §17 implementation evidence remains valid.

**Remaining limitations:** §18. CI results for the final head are on the PR (see the final report).

## 23. Formal completion (recorded 2026-12-11)

**Merge:**

| Item | Value |
|---|---|
| PR | #53, merged by the owner as `f49aacc3d1a84525acec20a17893270a2dabbc39` (2026-12-11 07:14 UTC) |
| Approved head | `2d14227816509bc64d732fa1a7b2af8a553980cc`, the PR's head at merge |
| Merge content | the parents are `9df9dac` and `2d14227`. The merge's tree (`065d7e5`) equals the tree of `2d14227`, so the merge contains exactly the reviewed content |
| Pre-merge CI | the ready-for-review run 48732319855 on `2d14227`: `CI gate` green, every job selected and passed, including the visual matrix compare. Before it, the draft run 48731523476, also green |
| Post-merge `main` push CI | run 48734758533 on `f49aacc`: **`CI gate` green**. Every job passed: hygiene, classification, backend, frontend, portal and marketing browser tests, identity end-to-end, OpenAPI check, and UI components with the visual matrix compare |

**Results, verified from the `main` run's log (not copied from the PR):**
- **.NET:** total 2,719, passed 2,716, failed 0, **N/A 3**. The three are T-02 (e/f), (g) and (h), N/A only for
  `NoEntitlementQuery`.
- **Test cases:** ENT-00 added 41 (2,678 → 2,719).

**Results from the ENT-00 runs:**
- **Negative controls:** 19 of 20 killed, run on the final code (§17.5). NC-E06 is equivalent for ENT-00 and is killed
  separately by the existing C01 suite, which is not counted as an ENT-00 kill.
- **Script tests:** 220 of 220.
- **Vulnerability audit:** 74 of 74 projects clean.

**Which evidence is which:**
- **Historical:** the earlier negative-control runs, and the `8474425` and `15c0da4` counts.
- **Final implementation evidence:** `dc09f5c` and §17.
- **Final CI evidence:** this section.

**Prerequisites verified on `f49aacc`:**
- F03 is complete (`progress.json`).
- GATE-ADR015 is approved, and ADR-015 is Accepted.
- The amended dependency graph is acyclic (`check_dependency_plan.py`).
- ADR-012 lockstep holds: Microsoft packages and dotnet-ef at 10.0.16, Cbor 11.0.1, SDK 10.0.405.
- NuGet Audit is enabled, with no override in any props, targets or project file.
- No Blocker or Major is open.

**Canonical acceptance (ADR-015 §7, §10.37, A9.5).**

| Requirement | Status | Evidence |
|---|---|---|
| `IEntitlementQuery` and `EntitlementDecision` in Billing.Contracts, dependency-free | met | ARCH-E1, U-02 |
| `NoEntitlementQuery` registered by Billing.Infrastructure; `None` for every workspace and dimension | met | U-01, U-05, T-07, P-01 |
| a plan-gated command checks the port inside its transaction | met **for the test-only probe** | P-06, T-01, U-03, ARCH-E3 |
| `None` → 409 `PLAN_RESTRICTED`, with no side effect | met | P-01, T-03, P-03, T-04 |
| a test-only gated probe proves it | met | §8, §17 |
| the evidence cites **§10.37 PLAN_RESTRICTED** | met | P-01 and T-03 (§17.3), with the positive controls P-02 and T-03b (business effect and receipt observable when granted) and the transaction-sharing proof T-01 (§17.4) |

**Scope of the proof.** ENT-00 proves the entitlement port through a **test-only gated probe**. No production plan-gated
operation exists yet; each gated story must prove its own gate. W01's separate §10.37 evidence ("§10.37 W01 part":
`S10_36`, `S10_37_W01_part_…`) is unchanged and remains W01's.

**The CI coverage correction (accepted by the owner):**
- `docs/api/API_Specification.md` is classified as a backend test input (`scripts/ci_scope.py`), with its classification
  regression tests (test 11b and the anchored path-reference guard).
- The ENT-00 `DOCUMENT_POINTERS` exception was removed.
- The controlled `AcceptInvitation` drift test is recorded in §22.
- Unchanged: the OpenAPI classification, the conservative CI-orchestration classification, and the documentation-only
  classification of unrelated documents.

**Accepted limitations (kept explicit; not satisfied by ENT-00):**
- T-02 (e/f), (g) and (h) are N/A only for `NoEntitlementQuery`, and **mandatory for B01's data-reading provider**.
- The default provider cannot tell a standalone transaction from a joinable one at runtime. ARCH-E3 and its bootstrap
  exclusion stay in force, and **B01 must establish a real joinable-transaction guarantee**.
- The delegate-invocation case is convention-based.
- Static checks do not guarantee every future runtime invocation. **Every gated story must prove its own
  transaction-bound enforcement and its replay semantics (OD-2's boundary).**

**OD-6:** still unresolved. A separate module-cycle architecture decision is required before the first of W03, K01, D02 or
B01. The owner's preferred direction is a narrowly constrained Contracts-only module-graph exception, subject to an
independent architecture review. ADR-012, the SAD, the module-cycle enforcement and the architecture tests are unchanged.

**Open obligations, unchanged:**
- B01: provider replacement, contract verification and transaction guarantees;
- every gated story's entitlement and replay verification;
- OD-6;
- K01: the recipient-snapshot behavioural test;
- W04 and H04: lifecycle serialization;
- AT-01;
- D01-T04;
- G01-T04 and its source-integrity proposal;
- the Ops-surface design obligation;
- deployment-level search redaction;
- every production-readiness and legal gate.

**Records changed by this completion:**
- `docs/backlog/amendment_progress.json` `completed.ENT-00`;
- the ENT-00 row's status in `docs/backlog/dependency_amendments.csv`: `Proposed` → `Completed`, following the W00,
  F04-T04 and I01-T04 convention;
- this section.

There is no `progress.json` entry, and no code, test, contract or CI change.

