# ADR-019: Module-graph cycles through dependency-free Contracts — a registered, narrowly constrained exception (OD-6)

- **Status:** **Accepted** by the owner on 2026-12-20.
- **Amendment A1 (scheduling a module's own job from a port):** approved by the owner on 2026-12-23 with the N01 design
  (revision 4, `549b4ed`); see its section at the end. It amends §2.5.3 (2) and §2.5.4.
- **Amendment A2 (enforcement as built):** approved by the owner on 2026-12-24 with the ADR019-T01 design (revision 3,
  `a0ebb57`), and three additions to it on 2026-12-25; see the last section. It amends §2.4, §2.5.2 to §2.5.4, §2.6, §3 and §5, and wins over them where they differ.
- **Date:** 2026-12-19. **Owner:** product/engineering owner. **Decision:** OD-6 (`docs/evidence/ENT-00.md` §13 OD-6 row,
  §19); gate `GATE-OD6`. **Risk:** HIGH (loosens an enforced architecture rule).
- **Direction:** the owner's preferred option (a) in a narrowly constrained form, not a blanket Contracts-cycle exception
  (ENT-00.md OD-6 decision row, line 676, and §19, line 895).
- **Supersedes on acceptance (by reference; the texts are edited only under a separate authorization, §6):** ADR-012 §2
  "The module graph must be acyclic" (line 48) and SAD §03 "Module dependencies must not form cycles; use events to remove
  cycles" (line 81), each only as far as §2.2 permits a registered component. **Does not change:** ADR-015 §7 (the
  entitlement port stays in `DocRelay.Billing.Contracts`; its line 384 "removes the cycle, because W01 never depends on B01"
  refers to the story-dependency graph and still holds), ENT-00, ARCH-E1..E6 or the W01 §10.36 guardrail (W03 and B01 amend
  those through their own approved changes).
- **Impacted specs/tests:** ADR-012 §2, SAD §03, `tests/DocRelay.ArchitectureTests` (`DependencyRules.FindViolations`,
  `FindModuleCycles`, `DependencyRulesTests`, `SolutionArchitectureTests`), future registering stories (W03, K01, D02, B01).
- **Review history:** revision 1 → architect review "revise" (M1–M4, m1–m10, n1–n5); revision 2 → focused re-review found
  two new Majors in the same invariant (N1: the whole-program call-graph rule failed on today's Workspaces ports; N2: the
  Contracts allow-list rejected today's Contracts) and two Minors (N3, N4). Per DEVELOPMENT_WORKFLOW.md §7 the owner was
  asked and chose a **redesign** (2026-12-19): a simpler, reference-based leaf rule instead of the call graph, then a fresh
  architect review. Revision 3 → fresh architect review "revise" (M1–M4, m1–m7, nits); the owner chose to apply every fix
  and have a fourth (fresh) review (2026-12-19). Revision 4 → fourth review "revise, not redesign" (M1, M2: the rule text
  rejected compiler-generated members of today's compiled code; m1–m9; nits); the owner chose: apply every fix, verify every
  "today's code passes" claim with a throwaway probe over the compiled assemblies, then a focused re-review (2026-12-19). Revision 5 → focused re-review "revise, small" (N-M1 introduced by revision 5;
  N-M2 pre-existing); the owner chose: fix N-M1 and declare N-M2 as a review convention, then a focused re-review
  (2026-12-19). Dispositions: §9.

## 1. Context

**Rules today** (ADR-012 §2; `tests/DocRelay.ArchitectureTests/DependencyRules.cs`):
- Only a module's `Application` and `Infrastructure` may reference another module, and only its `Contracts` (`IsAllowed`,
  lines 153–166). `Domain` and `Endpoints` reference no other module. `Contracts` reference nothing (line 157).
- `FindModuleCycles` (line 228) runs inside `FindViolations` (line 111) on the **csproj** graph
  (`SolutionArchitectureTests`); compiled references are checked per edge only (`IsCompiledReferenceAllowed`).
  `DependencyRulesTests.Module_cycle_through_contracts_is_reported` (line 164) proves a Contracts-only cycle is reported.

**Consequence:** a Contracts project has no outgoing edge, so the project and assembly graphs cannot be cyclic, and every
possible module cycle (when `FindViolations` is otherwise clean) consists only of edges into Contracts. Unqualified option
(a), "a cycle is allowed when every edge targets Contracts", would therefore allow **every** module cycle. The narrowing has
to come from additional constraints.

**Why a cycle is coming:** W03 (Workspaces), K01 (Collections) and D02 (Documents) consume `IEntitlementQuery` in
`DocRelay.Billing.Contracts`. B01 (Billing) needs `WorkspaceCreated` and the workspace authorization ports in
`DocRelay.Workspaces.Contracts`. Plan order puts the first likely cycle at W03 (ARCH-E5 keeps Workspaces off Billing until
then). Billing tends to become a hub: Workspaces, Collections and Documents may merge into one strongly connected component.
Current graph (acyclic): Contacts → Audit, Workspaces; Templates → Audit, Workspaces; Workspaces → Audit.

| Relationship (ENT-00 §19) | Decision |
|---|---|
| Project and compiled-assembly reference cycles | **prohibited**, without exception (structurally implied; asserted, ARCH-C1) |
| Module-level cycles through dependency-free Contracts | **permitted only as registered components** with exact per-edge allow-lists (§2.2, §2.3) |
| Runtime synchronous invocation cycles | **prohibited**. The owner-only implementation rule (§2.5.1) closes cycles without a reference cycle; inside a registered component the reference-closure leaf rule (§2.5.2–§2.5.4) and the Contracts rule (§2.4) exclude the listed channels. The tests target accidental coupling; deliberate evasion and the items of §5 are review matters |
| Strongly typed asynchronous events across a cycle | **preferred** over strings; event types are used only by their inbox handler and its registration (§2.3) |
| Cross-module implementation coupling (Domain, Application implementation, Infrastructure, DbContext, schema) | **prohibited** (unchanged rules) |

## 2. Decision

### 2.1 Unchanged prohibitions
1. The DocRelay project-reference and compiled assembly-reference graphs are acyclic.
2. Cross-module references target only another module's `Contracts` (`IsAllowed` unchanged).
3. `Contracts` reference nothing (relaxing it still needs an ADR-012 amendment).
4. No module reads another module's DbContext, entities, tables or schema (persistence guardrails unchanged).
5. Hosts unchanged.

### 2.2 Registered components (the only exception)
- **Edges are module-level.** Module A has an edge to module B when any A project reaches a B project through the
  **transitive** csproj project-reference graph, or any A assembly references a B assembly in its compiled metadata. For an
  edge **inside a registered component**, presence in one of the two sources and absence in the other is a violation
  (for example a registration in B01's Billing.Infrastructure reaches Workspaces.Contracts transitively through
  Billing.Application; a compiled reference with no csproj path, or a csproj path with no compiled reference, fails).
  Outside components the existing per-project checks are unchanged.
- Every strongly connected component with two or more modules must equal, with exactly the same members, an entry of the
  **module-cycle registry** (`tests/DocRelay.ArchitectureTests/ModuleCycleRegistry.cs`). Anything else fails, exactly as a
  cycle does today. `FindViolations` becomes registry-aware; with the empty registry its result is unchanged.
- An entry names: its members; for **every edge inside the component** the source, the target and the exact allow-list of
  target Contracts types with each type's kind (§2.3); the approving story design and owner approval; the date; the
  declared cross-member lock order and the names of its interleaving tests (§2.6).
- An entry is added or widened only through an owner-approved HIGH story design with an independent architect review that
  cites this ADR; the registry change, its approval reference and the consuming code land in one PR. Approval provenance is
  a convention (main is unprotected); the tests check its presence and shape (§5).
- The registry is **exact**: a stale entry, a stale internal edge, an internal edge without at least one metadata type
  reference (for example an edge used only through inlined constants or `nameof`), or an unused allow-listed type fails.
- **Initial registry: empty** (OD-19-1). ADR-019 registers no component.

### 2.3 Edge type allow-lists
- Inside a component, a member's assemblies may reference from another member's Contracts only allow-listed types.
  **Covered usage forms** (one extractor, §3): IL operands of every method body (`InlineType`, `InlineMethod`,
  `InlineField`, `InlineTok`, `InlineSig`), member and local signatures, field types (including compiler-generated closure
  and state-machine fields), base types, implemented interfaces, generic arguments (TypeSpec, MethodSpec) and custom
  attributes, attributed per declaring type. **Signature types of referenced members count as references** (the parameter,
  return and generic-argument types of every referenced method, field or property, for example `IServiceProvider` reached
  through `HttpContext.RequestServices`), so enum and DTO surface types used only through a port are decidable.
- **Not covered by metadata** (inlined constants, `nameof`, `typeof` serialized in attribute arguments, default parameter
  values): these open no call channel, and an internal edge used only this way is reported as stale (§2.2).
- Allow-listed types are of two kinds:
  - **event:** a sealed record with `Name` and `SchemaVersion` constants, plus the types of its transitive public surface.
    Permitted use sites: exactly the implementing type of `IIntegrationEventHandler<TEvent>` (and its compiler-generated
    nested types) and exactly one `AddIntegrationEventHandler<TEvent, THandler>` registration whose `THandler` is that
    handler; the registration's `eventName` argument must be a single `ldstr` operand at that call whose value equals
    `TEvent.Name` (a computed or non-literal argument fails). Registration sites are attributed per instruction, not per
    type. Any other or unattributable site fails.
  - **port:** an interface plus the types of its **transitive public surface** (parameter, return and member types,
    recursively, within the same Contracts assembly).
- A non-sealed type is allowed in a kind only when every subtype is sealed and declared in the same Contracts assembly
  (closed hierarchies such as `RequirementFieldConfig`); this is a type check.
- Edges outside registered components are unchanged.

### 2.4 Contracts rule (members of a component; today's Contracts are must-pass positive controls)
`Contracts` reference nothing, so behaviour inside a Contracts type can forward a call only through something handed to it
or stored in it. The rule is checked on the **compiled** Contracts assembly: every type, including nested, non-public and
compiler-generated types. A member's Contracts therefore:
1. **Static fields, properties and events** may only be constants, or init-only fields and get-only properties whose type is
   a primitive, `string`, an enum, the declaring sealed type, or `IReadOnlyList<T>`/`IReadOnlyCollection<T>` of a sealed type
   of the same Contracts (the `EntitlementDimension` pattern). The `AssemblyReference.Assembly` anchor is the single named
   exception. **Static methods** may only be property accessors, the static constructor and compiler-synthesized record
   operators (`op_Equality`, `op_Inequality`).
2. No delegate-, `Func`/`Action`-, `event`-, `object`- or `dynamic`-typed members or parameters, except compiler-synthesized
   record members (`Equals(object)`, `EqualityContract`, `PrintMembers`) and genuine overrides of
   `ToString`/`Equals(object)`/`GetHashCode`.
3. No interface method with a body (instance or `static virtual`), no extension methods.
4. **No interface-typed parameter at all** (including `IEnumerable<T>` and the read-only collection interfaces, which would
   let a caller pass a lazy iterator that runs caller code inside a provider); collections cross Contracts as arrays or
   `ImmutableArray<T>`.
   **Rules (2) and (4) apply recursively** to every array element type and every generic argument of a member, parameter
   or return type (`ImmutableArray<T>`, `Nullable<T>`, tuples, `ReadOnlyMemory<T>`, `Task<T>`, …): for example
   `ImmutableArray<Func<…>>`, `Func<Task>[]` and `Task<IFoo>` parameters are prohibited. The single exception is a
   `Task`/`Task<T>`/`ValueTask<T>` **return** type of an interface method, whose argument is still checked.
5. No type that can be derived from outside its Contracts assembly: every type is sealed, static, an enum, an interface, or
   a closed hierarchy (§2.3).
6. `InternalsVisibleTo` only to the module's own assemblies or test assemblies (today: `Templates.Contracts` →
   `Templates.Infrastructure`).
7. **Compiler-synthesized types are exempt only by exact name and shape:** `<>z__ReadOnlyArray<T>`,
   `<>z__ReadOnlySingleElementList<T>`, `<>z__ReadOnlyList<T>`, `<PrivateImplementationDetails>` (and its nested
   `__StaticArrayInit*` structs), `Microsoft.CodeAnalysis.EmbeddedAttribute`, `System.Runtime.CompilerServices.NullableAttribute`,
   `NullableContextAttribute`, `NullablePublicOnlyAttribute`, `RefSafetyRulesAttribute`, `IsReadOnlyAttribute`. Shape: the
   type carries `[CompilerGenerated]` or `[Embedded]`, is internal and sealed, and has no static field of `object`, delegate
   or interface type. A hand-written type with such a name but another shape fails.

Allowed: computed members over the instance's own state (`WorkspaceAccess.MayWrite`), closed abstract record hierarchies.
Verified on the compiled assemblies at `c96d38e` by the probe of §3.1.

### 2.5 No synchronous invocation cycle

#### 2.5.1 Owner-only implementation (global)
No type outside module X implements, directly or through a base type, an interface declared in `X.Contracts`, and no type
outside X derives from a type declared in `X.Contracts`. This closes call cycles that need no reference cycle (module C
implementing a Workspaces "participant" interface that Workspaces resolves and calls). A future plugin-style interface needs
its own ADR. Today every implementation lives in the owning module (`IEntitlementQuery` in Billing; `IWorkspaceAccessQuery`
and `IWorkspaceMembershipGuard` in Workspaces; `IRequirementFieldCodec` in Templates).

#### 2.5.2 Port implementations and their closure (inside registered components)
- A **port implementation** of member M is any M type **assignable to** an interface declared in M's Contracts that another
  member uses (implementations through a base type count; §2.5.1 already forbids implementing another member's interface).
- Its **closure** starts with the port implementation and adds, transitively, every type **declared in M's assemblies** that
  a closure type references in any covered usage form (§2.3: IL operands, signatures, fields, base types, interfaces,
  generic arguments, attributes), including compiler-generated nested types (lambdas, closures, async and iterator state
  machines, local functions). It also adds:
  - every M implementation or subtype of any **DocRelay abstraction referenced by a closure type** (own-module, BuildingBlocks
    or SharedKernel interface, abstract or virtual class), including M's implementations of BuildingBlocks interfaces such as
    `IRequestAuthorizer<T>`. BCL, EF Core and Microsoft.Extensions interfaces are **not** expanded, even when closed over M
    types (for example `IDesignTimeDbContextFactory<T>` does not bring `WorkspacesDbContextDesignTimeFactory` in);
  - every M type that runs implicitly around the port's data access: implementations of EF Core `IInterceptor`, of
    `IValidateOptions<T>`, and the DI factory lambdas in M's module registration that construct a closure type.
- Lambdas handed to BuildingBlocks executors (`IControlPlaneTransaction.ExecuteAsync`, `ExecuteInTenantTransactionAsync`)
  are compiler-generated M types and are therefore inside the closure and checked; the executors themselves are allowed.

#### 2.5.3 What a closure may reference
1. **No interface from another member's Contracts.**
2. **BuildingBlocks and SharedKernel: an allow-list (fail-closed).** A closure type may reference only these BuildingBlocks
   and SharedKernel types; anything else in those assemblies fails:
   - results and errors: `Result<T>`, `Error`, `FieldError`, `ErrorCodes`, `FieldErrorCodes`;
   - transactions and tenancy: `ITenantUnitOfWork`, `IControlPlaneTransaction`, `ControlPlaneTransactionOptions`,
     `IControlPlaneContext`, `TransactionOutcome`, `TransactionOutcome<T>`, `TenantTransactionExtensions`,
     `IWorkspaceScope`;
   - actor: `ICurrentActor`, `ActorAudience`;
   - persistence: `ModuleDbContext`, `ModuleDbContextOptions`, `TenantDbContext`, `ITenantRow`, `TenantSql`,
     `DatabaseRoles`;
   - concurrency and paging values: `EntityTag`, `Precondition`, `Page<T>`, `PageRequest`, `KeysetPosition`;
   - every SharedKernel type (today only `AssemblyReference`).
   Everything else in BuildingBlocks and SharedKernel is excluded (fail-closed). Widening the allow-list is a change to
   this ADR's enforcement, reviewed like a registry change. Source check at `c96d38e` (traced by the fourth review): today's
   port closures reference only `ActorAudience`, `ControlPlaneTransactionOptions`, `IControlPlaneTransaction`,
   `ICurrentActor`, `ITenantUnitOfWork`, `IWorkspaceScope`, `ModuleDbContext`, `TenantDbContext`, `ITenantRow`,
   `TenantTransactionExtensions`, `TransactionOutcome` and `TransactionOutcome<T>` (`TenantSql` only through inlined
   constants).
   The **global dispatch, messaging, job and callback list** used by §2.5.4 is exact: `IDispatcher`, `Dispatcher`,
   `IPipelineBehavior<,>`, `RequestHandlerDelegate<>`, `ICommandHandler<,>`, `IQueryHandler<,>`, `IIdempotentHandler<,>`,
   `IRequestAuthorizer<>`, `IRequestValidator<>`, `IOutbox`, `IIntegrationEventHandler<>`, `IntegrationEventRegistry`,
   `ConsumerRegistration`, `IJobTypeHandler`, `CompleteJobHandler`, `StartJobHandler`, `FinalizeDeadJobHandler`,
   `OutboxPublishJob`, `EventDeliveryJob`, `JobOrchestrator`, `IModule`, `IEndpointModule`, `IMembershipLookupCoalescer`,
   `MembershipLookupCoalescer`, `IAdmissionGateObserver`; added with Amendment A1 (N01): `IExternalJobHandler`,
   `IDatabaseJobHandler`, `IJobExecutor`, `IJobLaneGate`, `PrepareExternalStepHandler`, `JobLaneRunner`, `JobTypeRegistry`,
   `ModuleJobServiceCollectionExtensions`. A BuildingBlocks type added later that dispatches, registers
   handlers or takes a callback is added to this list in the same PR (review convention, §5).
3. **Service location:** `IServiceProvider`, `IServiceScopeFactory`, `ActivatorUtilities`, `IServiceProvider.GetService`.
4. **Invoking members (MemberRefs, not types):** `MethodBase.Invoke`, `ConstructorInfo.Invoke`, `Type.InvokeMember`,
   `Type.GetType(string…)`, `Activator.CreateInstance*`, `LambdaExpression.Compile` and `Expression<T>.Compile`,
   `Delegate.DynamicInvoke`, `Delegate.CreateDelegate`, `MethodInfo.CreateDelegate`, `Assembly.GetType(string…)`,
   `Assembly.Load*`, `Marshal.GetDelegateForFunctionPointer`, `RuntimeMethodHandle.GetFunctionPointer`,
   `DispatchProxy.Create*`, any member of `System.Reflection.Emit`, the `dynamic` binder
   (`Microsoft.CSharp.RuntimeBinder.*`, `System.Runtime.CompilerServices.CallSite<>`) and `AppContext.GetData`. Building
   expression trees (EF LINQ: `Expression.Lambda`, `Expression.Parameter`, `MethodBase.GetMethodFromHandle`) is allowed.
5. **Static holders in the closure.**
   - A **non-readonly** static field of `object`, delegate or interface type is prohibited, except the compiler's delegate
     caches, exempt by exact pattern: delegate-typed static fields named `<>9__*` in a `[CompilerGenerated]` nested type
     `<>c`, and named `<N>__*` in a `[CompilerGenerated]` nested type `<>O`.
   - A **readonly** static field of `object` type is prohibited; of interface type it is allowed only as
     `IReadOnlySet<T>`, `IReadOnlyList<T>`, `IReadOnlyCollection<T>` or `IReadOnlyDictionary<TKey, TValue>` whose type
     arguments are primitives, `string` or enums (immutable data such as `WorkspaceRules.Locales`); of delegate type only
     when it carries `[GeneratedCode("Microsoft.Extensions.Logging.Generators", …)]` (logging source-generator callbacks,
     which reach only `ILogger`).

#### 2.5.4 Global registry-type check
Outside components, items 2.5.3 (2)'s excluded **dispatch, messaging, job and callback** types and items (3)–(4) are also
checked for every port implementation used by another module (closure as in §2.5.2), so a callback cycle through a
BuildingBlocks registry cannot form across components. Today's three port implementations (`WorkspaceAccessQuery`,
`WorkspaceMembershipGuard`, `NoEntitlementQuery`) are must-pass positive controls: the tests **invoke the closure checker
directly on these three types** with both the global list and the full §2.5.3 rule (their selection by scope is not relied
on: `NoEntitlementQuery` has no consumer outside Billing yet).

#### 2.5.5 Executors and `SaveChanges` (global)
`ControlPlaneTransaction` saves every module's control-plane context that has changes, so an allowed executor could run
another member's `SaveChanges*` override. Therefore **no type declared in a module assembly and derived from `ModuleDbContext`
overrides `SaveChanges`, `SaveChangesAsync` or their overloads** (a global type check). The only overrides allowed are
BuildingBlocks' own (`TenantDbContext`, tenant-scope enforcement), which are BuildingBlocks code under review. Verified on
today's code by the probe of §3.1. Subscriptions to the save events (`SavingChanges`, `SavedChanges`, `SaveChangesFailed`)
and `ChangeTracker` events registered by a module context are **not** checked (§5); overriding `OnConfiguring` stays
allowed (`TemplatesDbContext` does today).

#### 2.5.6 Consequences
- **Providers answer from their own module's data.** Billing's `IEntitlementQuery` provider and any seat or quota port must
  not read through Workspaces. **Enforcement of a plan limit reads or reserves Billing-owned rows inside the caller's
  joinable unit of work, under the declared lock order (§2.6)**; event-maintained data serves reconciliation only, never an
  admission decision (eventually consistent counts could over-admit).
- **B01** precedes the enforcement item in plan order: it must conform by design, checked in its HIGH review; it creates no
  component on its own.
- **Permitted:** command and query handlers (not port implementations) may use allow-listed ports of other members, for
  example a Workspaces `InviteMember` handler calling `IEntitlementQuery` while a Billing command handler calls a Workspaces
  authorization port (owner/admin-only operations still need their own role re-check, as `IWorkspaceMembershipGuard`
  documents).

### 2.6 Cross-member lock order
Bidirectional synchronous ports run inside the caller's tenant unit of work (`IWorkspaceMembershipGuard` share-locks the
membership row; entitlement and quota reads are joinable; `InviteMember` reserves usage). Each registering design therefore:
- declares the cross-member lock order, consistent with ADR-023 (registry → membership → settings) and OD-7;
- proves it with a real-PostgreSQL interleaving test per pair of opposing operations, with deterministic barriers, showing
  no `40P01` and defined business outcomes (a reversed-order control must be detected). The registry entry cites these
  tests by fully qualified name and test project; ARCH-C6 loads that project's assembly from the deterministic path
  `tests/<Project>/bin/<Configuration>/net10.0/<Project>.dll` (the configuration of the running architecture tests; a
  missing file fails) and checks the methods exist and carry `[Fact]`/`[Theory]`. Presence is not passing: passing is the same CI run's job;
- adds a **mandatory** IL ordering check for each command handler inside the component that calls another member's port.
  The registry entry names, per handler, its **re-check members** (for example `IWorkspaceMembershipGuard.RevalidateWriteAsync`
  outside Workspaces, `IWorkspaceStore.LockMembershipAsync` inside it). The check requires that **every control-flow path**
  from the handler's entry (including its async state machine) to a call of another member's port passes a call to one of
  them (dominance, not offset order). This is the per-gated-story IL obligation of ENT-00 §20 (lines 918–920) applied to
  components.

### 2.7 Rejected narrowings
| Alternative | Why rejected |
|---|---|
| Blanket (a) | equals "every cycle" (§1); rejected by the owner |
| One-directional ports (back edge events only) | B01's workspace-scoped commands need the Workspaces authorization ports every workspace module uses; it would force (b) or a duplicate authorization path |
| Two-module cap | likely too strict once Billing becomes a hub (OD-19-3) |
| Whole-program call-graph proof (revision 2) | failed on today's code (delegates handed to BuildingBlocks executors) and needed BCL/virtual-dispatch rules; the owner chose the simpler reference-based rule (2026-12-19), accepting the convention items of §5 |
| (b) neutral port location; (c) string-typed events | not the owner's direction; (c) gives up compile-time event typing |

## 3. Mandatory architecture tests (enforcement item ADR019-T01; §6)

| ID | Test | Fails when |
|---|---|---|
| ARCH-C1 | Project and compiled-assembly graphs acyclic (negative control on a synthetic model) | any cycle |
| ARCH-C2 | Registry-aware component check on the union graph; csproj/compiled agreement; exact registry | unregistered or different component; edge in one graph only; stale entry or edge; internal edge without a type reference |
| ARCH-C3 | Allow-lists over all covered usage forms (§2.3); no unused entry | unlisted type in any covered form; stale entry |
| ARCH-C4 | Event types only at their handler and its single registration | any other or unattributable site |
| ARCH-C5 | Owner-only implementation (§2.5.1, global); closure leaf rule (§2.5.2–§2.5.3) inside components; global registry-type check (§2.5.4) | a foreign implementation or subtype; a prohibited reference in a closure |
| ARCH-C6 | Registry shape: ≥2 members, no overlapping entries, approval reference, lock-order declaration, interleaving tests named and present (reflection), allow-list per internal edge, each type exists in the named Contracts with the declared kind; the mandatory lock-order IL check per internal command handler (§2.6) | malformed entry; missing interleaving test; port before membership re-check |
| ARCH-C7 | Contracts rule of members (§2.4); today's twelve Contracts assemblies as positive controls | a prohibited member, derivation or `InternalsVisibleTo` |
| ARCH-C8 | Scan completeness: scanned assemblies equal the `src` csproj set | a missing assembly (vacuous pass) |
| ARCH-C9 | Existing rules hold as amended by their owning stories: `IsAllowed`, Contracts reference nothing, ARCH-E1..E6, §10.36, `Module_cycle_through_contracts_is_reported` against the empty registry | a regression |

**Implementation constraints:**
- In-repo tooling only (ADR-012 §3). `System.Reflection.Metadata` ships in the shared framework
  (`Microsoft.NETCore.App`), so no new package is added (test-only fixture projects get their own lock files).
- **A new extractor**, not `IlCalls` (which drops unresolved `ldtoken` operands, skips `InlineType`/`InlineField` and keeps
  process-wide state): per declaring type, it decodes every IL operand (`InlineType`, `InlineMethod`, `InlineField`,
  `InlineTok`, `InlineSig`), signatures, field types, base types, interfaces, TypeSpecs, MethodSpecs and custom attributes,
  resolving same-assembly `TypeDef`/`MethodDef`/`FieldDef` tokens as well as `TypeRef`/`MemberRef`. Any unresolved token or
  undecodable signature fails the test (fail-closed). No call-graph or virtual-dispatch analysis is required.
- Results are returned per call; no process-wide state is shared with ARCH-E3, so test order and parallelism cannot change
  results.
- Positive controls run on the assemblies of the configuration being tested, and must pass in **Release** (the
  configuration CI builds and tests, `ci.yml`) as well as Debug: compiler-generated shapes differ between them.
- **Fixtures:** real compiled assemblies from test-only projects under `tests/` (in `DocRelay.slnx`, named with `Tests` so
  production scans exclude them, with an injected classifier), at least one per extractor; synthetic models for graph rules.
  No production assembly gains a test type (ARCH-E6).
- The fourth review's seven additional rows are adopted (compiled Contracts with exact synthesized exemptions; delegate
  caches; interface parameters; signature-type references; `eventName`; lock-order dominance; direct positive controls).
- The revision 3 review's 22-row minimum test matrix is adopted for the enforcement item (each row with its negative
  control), extended by: owner-only implementation through a base class; each §2.5.3 (4) member and (5) holder; an EF
  LINQ query in a port (must pass); a DI factory lambda and an `IInterceptor` in the closure; the closed-hierarchy rule;
  `eventName` = `TEvent.Name`; the lock-order IL check.

### 3.1 Compiled-code probe (verification of this ADR's "today's code passes" claims)
A throwaway, never-committed reflection probe over the assemblies compiled at `c96d38e` checks §2.4 on all twelve Contracts
assemblies, the §2.5.3 (5) holder rule over every type of the Workspaces and Billing Infrastructure assemblies (a superset
of today's port closures), §2.5.1 owner-only implementation over every production assembly, and §2.5.5, against the rule text of this revision, in **both Debug and Release** builds. Result for revision 6 (2026-12-19), Debug and Release identical:
**0 violations**, with §2.4 (2) and (4) checked recursively, genuine overrides checked, synthesized types matched by full
name (the only one present today: `<>z__ReadOnlyArray<T>` in Billing.Contracts) and delegate caches required to be nested.
Counts: over 67 production assemblies —
12 Contracts assemblies (42 types, including the synthesized `<>z__ReadOnlyArray<T>`, exempt by name and shape); 74 static
holders in the Workspaces and Billing assemblies (67 compiler delegate caches, 4 readonly immutable data sets, 3
logging-generator callbacks); no foreign implementation or derivation; 13 module DbContexts, none overriding
`SaveChanges*`. The probe is evidence for the claims, not the enforcement item's implementation; it lives outside the
repository and is not committed.

## 4. Failure modes

| Failure | Prevention | Detection |
|---|---|---|
| A cycle appears without approval | registry-aware ARCH-C2 | build fails |
| A component silently widens (new type, new edge, new member) | exact registry and allow-lists | ARCH-C2/C3 |
| A synchronous call loop through a port, decorator, foreign implementation, dispatcher, BuildingBlocks handler registry, service location, reflection or Contracts behaviour | owner-only implementation, closure leaf rule with the BuildingBlocks allow-list, Contracts rule | ARCH-C5/C7 |
| A synchronous call loop through a callback the module builds in its own DI registration (§5) | review convention (owner decision 2026-12-19) | registering story's HIGH review |
| Event consumed synchronously | event use-site rule | ARCH-C4 |
| Deadlock between members (opposing lock orders) | declared lock order per registration | real-PostgreSQL interleaving tests (§2.6) |
| Vacuous pass (assembly not scanned, extractor returns nothing) | scan completeness; per-extractor fixtures | ARCH-C8, fixture controls |
| Order-dependent results | per-call results | random-order double run |
| A story starts before enforcement | plan dependency (§6) | until ADR019-T01 merges the unchanged `FindModuleCycles` rejects every cycle: a liveness problem, never a safety one |

## 5. Enforced versus convention

| Enforced by tests | Convention (review and owner approval) |
|---|---|
| component membership and edges, allow-lists and kinds, event use sites, owner-only implementation, the closure leaf rule with the BuildingBlocks allow-list and the invoking-member list, the Contracts rule, the lock-order IL check, scan completeness, registry shape | that an approval reference is genuine (main is unprotected); a BuildingBlocks type added later that dispatches or takes a callback (added to the §2.5.3 list in the same PR); **callbacks a member builds outside the closure and hands to it** (owner decision 2026-12-19): class-typed static holders of delegates or interfaces (for example `static readonly List<Func<…>>`, `ConcurrentDictionary<string, Func<…>>`, `Func<…>[]`), delegates registered in DI (`services.AddSingleton<Func<…>>(sp => …)`), and the member's own implementations of BCL or Microsoft.Extensions interfaces registered in DI — each registering story's HIGH review checks the module's service registration for these; save-event and `ChangeTracker` subscriptions in module contexts (§2.5.5); the correctness of a declared lock order beyond its tested pairs; a loop through a **BCL or EF abstraction** whose DocRelay implementation lives in another member (BCL/EF types are not expanded); in-process signalling between members (`Channel`, `TaskCompletionSource` waits); deliberate evasion beyond the listed members (the tests target accidental coupling); out-of-process calls (none exist) |

## 6. Sequencing and gate (EXECUTION_PLAN.md gate resolution)

1. **This package** (gate resolution) contains only ADR-019. It edits no plan, CSV, status, ADR-012 or SAD text.
2. The owner accepts the exact reviewed text. The `approvedGates` record of `GATE-OD6` in `amendment_progress.json` is a
   **separate change** from this package (by or on the explicit instruction of the owner), merged with green main CI. The queue then advances to B01. B01 alone creates no
   component (Workspaces does not reference Billing before W03), so it is not blocked by enforcement.
3. **Separately authorized by the owner** (not part of this package):
   - a plan change (revision 2, architect-reviewed) adding **ADR019-T01** (HIGH, the tests of §3 with an empty registry) as a
     `new_item`, with `added_dependency` edges from every story that consumes the port (W03, K01, K02, K04, K05, D02, B03; ENT-00 line
     917) so that no component can be registered before the enforcement is merged;
   - the textual amendments of ADR-012 §2 and SAD §03 pointing to this ADR.
4. The first registering story registers its component in its HIGH design (members, allow-lists, lock order) and passes
   ARCH-C1..C9.

## 7. Consequences
- **Positive:** the port stays where ADR-015 and ENT-00 put it; typed events and the workspace authorization ports stay
  usable; every cycle is visible, owner-approved, exact and machine-checked; synchronous loops and implementation coupling
  stay excluded.
- **Negative:** a registry to maintain; the leaf rule is a static over-approximation (a safe design it rejects is
  restructured, never the test weakened); providers must answer from their own data; enforcement is substantially larger
  than `FindModuleCycles`.

## 8. Owner decisions

| ID | Decision | Recommendation |
|---|---|---|
| OD-19-1 | Initial registry content | **Empty**; the first registering story's design registers its component with exact allow-lists |
| OD-19-2 | Enforcement before use | **ADR019-T01** (HIGH) via a separately authorized plan revision, as a prerequisite of every story that consumes the port: W03, K01, K02, K04, K05, D02, B03 (§6) |
| OD-19-3 | Component granularity once Billing is a hub | **One registry entry per strongly connected component, no size cap**; ordinary authorization edges inside it (for example Collections → Workspaces authorization ports) are allow-listed like any internal edge. Alternative: a two- or three-member cap with an ADR amendment to exceed it |
| OD-19-4 | Event types only at their handler and registration | **Yes** |
| OD-19-5 | Leaf rule form and scope | **Owner decisions 2026-12-19:** a reference-based rule (redesign after revision 2), with every fix of the revision 3 review (fourth review). Scope: owner-only implementation globally; the closure leaf rule inside registered components; the registry-type check for every cross-module port implementation |

## 9. Review dispositions
**Revision 1 (architect review):** M1 → §2.4, §2.5 (now the reference-based rule), §1 row, ARCH-C5/C7. M2 → §2.6, §4.
M3 → §6, header. M4 → §2.3, ARCH-C4. m1 → §2.2. m2 → §2.3. m3 → ARCH-C8. m4 → §3. m5 → §2.2, ARCH-C9. m6 → §5. m7 →
OD-19-3. m8 → §2.5. m9 → header. m10 → §3. n1 → status line. n2 → direction citation. n3 → §2.5 example. n4 → ARCH-C9.
n5 → ARCH-C1.

**Revision 2 (focused re-review) and the owner's redesign decision:** N1 → the call graph is replaced by the reference
closure (§2.5): lambdas handed to BuildingBlocks executors are own compiler-generated types and are checked, not rejected;
no BCL/virtual expansion is needed; today's port implementations are positive controls. N2 → the Contracts allow-list is
replaced by a deny-list (§2.4); today's Contracts are positive controls. N3 → the csproj/compiled agreement rule applies
inside components only (§2.2). N4 → the full rule applies inside components only; only the registry-type check is global
(§2.5). The completeness traded away is stated in §5.

**Revision 3 (fresh architect review) — every fix applied on the owner's decision:** M1 → §2.5.3 (4) bans invoking
members, not types; expression-tree construction allowed; today's ports pass the full rule (§2.5.4). M2 → §2.5.1 owner-only
implementation, global. M3 → §2.3 and §3 extractor (IL operands, same-assembly tokens), §2.5.2 closure (subtypes and
implementations of non-BCL abstractions, assignability, interceptors, options validators, DI factories). M4 → §2.5.3 (2)
BuildingBlocks/SharedKernel allow-list (fail-closed; corrected generic names). m1 → §2.4. m2 → §2.3 transitive surface and
closed hierarchies. m3 → §2.2 module-level edges over the transitive csproj graph. m4 → §2.5.5. m5 → §2.5.3 (4) and §5.
m6 → §2.6 mandatory IL check, ARCH-C6. m7 → §3 new fail-closed extractor. Nits → `CancellationToken` exception removed
(struct), "or decorates" folded into owner-only implementation, "no new package", §6 step 2.

**Revision 4 (fourth review) — every fix applied on the owner's decision:** M1 → §2.4 checked on compiled assemblies, exact
synthesized-type exemptions with a shape check (7). M2 → §2.5.3 (5) exact delegate-cache exemption; the probe also found readonly immutable data sets and logging-generator callbacks, now exempt by exact type and attribute. m1 → §2.4 (1) fields,
properties and events; static methods limited. m2 → §2.4 (4) no interface parameters. m3 → §2.5.5 global `SaveChanges`
rule (module contexts only; BuildingBlocks' `TenantDbContext` override is the base mechanism). m4 → §2.6 named re-check members and dominance. m5 → §2.6 test presence mechanism. m6 → §2.3 signature types, `ldstr`
`eventName`, per-instruction attribution. m7 → §2.5.4 direct invocation. m8 → §2.5.2 wording; BCL/EF interfaces not
expanded. m9 → §2.5.3 exact global list. Nits → dead clause removed; reflection members added; `WorkspaceScope` dropped;
source-check list corrected; §6 edge set fixed. Every "today's code passes" claim verified by the compiled-code probe (§3.1).

**Revision 5 (focused re-review) — the owner's decision: fix N-M1, declare N-M2:** N-M1 → §2.4 rules (2) and (4) apply
recursively to element types and generic arguments; probe extended (§3.1). N-M2 → §5 lists callbacks built outside the
closure (class-typed static holders, DI-registered delegates, the member's own BCL/Microsoft.Extensions implementations) as a
review convention, and §4 states it. m2 → resolved with N-M1. m3/n1 → save-event and `ChangeTracker` subscriptions declared
in §2.5.5 and §5; `OnConfiguring` allowed. n2 → §3 Release and Debug. n3 → OD-19-2. n4 → §2.6 deterministic path. Probe
gaps → genuine-override check, namespace-qualified synthesized types, nested `<>c`/`<>O` check (§3.1).

## Amendment A1 — Scheduling a module's own job from a port (owner-approved 2026-12-23, N01)

- **Status:** approved with the N01 design (`docs/evidence/N01.md` revision 4 at `549b4ed`, Appendix A.2), for development;
  applied in N01 PR 1. It registers no component and permits no cycle.
- **§2.5.3 (2):** `IJobScheduler`, `ModuleJobType` and the types of its public surface (lane, `ExternalOutcomePolicy`,
  backoff) join the allow-list. **§2.5.4:** they are not on the global prohibited list; `IOutbox` stays on it.
- **Why they differ.** `IOutbox` publishes an event whose consumers are resolved from a registry and may belong to any
  module. `IJobScheduler` inserts a job that runs the declaring module's own handler, later, in another transaction. It calls
  nothing and takes no callback.
- **What enforces it:**
  - the scheduler accepts only a registered declaration object. Registrations are held in a BuildingBlocks-internal wrapper
    (as `EventRegistration` is), so no module can obtain another module's declaration from the container;
  - each declaration is `internal` to its module (compiler);
  - an architecture test: every `ModuleJobType` is declared, registered and used in one module only.
  The scheduler itself does not know its caller. ADR019-T01 takes the architecture test over.
- **The job runtime's other new types** dispatch, register handlers or are called back, so they join §2.5.4's prohibited list, as
  §2.5.3 (2) requires in the same PR.
- **Tests:** `ModuleJobTypeOwnershipTests`, `JobSchedulerTests` (T35), `JobTypeRegistryTests`.

## Amendment A2 — Enforcement as built (owner-approved 2026-12-24, ADR019-T01)

- **Status:** approved with the ADR019-T01 design (`docs/evidence/ADR019-T01.md` revision 3 at `a0ebb57`, OD-1 to OD-7), as proposed there in Appendix A. A2.7 is mandatory for every registering story, beside the interleaving tests of §2.6.
- **Three additions, approved word for word on 2026-12-25** with PR #113 at `85a645d` (implementation decisions I10 to I14, evidence §13.3): the last two sentences of A2.3, the last two of A2.4 (a), and in A2.4 (b) the sentence on a call of own code.
  The tests do not enforce the additions to A2.4 completely. The two open cases, and how the tests read the additions, stand in §14.3 of the evidence.
- **Binding prerequisite of the first registration (owner, 2026-12-25).** FU-ADR019-1, FU-ADR019-2 and FU-ADR019-3 (evidence §14.3) are resolved before the first entry of the registry is accepted, with regression tests and negative controls in Release and
  Debug. Correcting the checks is preferred to weakening this ADR. A2.7 and the proofs on PostgreSQL stay as they are. Until an explicitly approved registration the registry stays empty.
- **What the tests are not:** they check the structure of compiled code. They prove neither that an operation is authorized nor that no deadlock can occur (design §7).

It registers no component. It is stricter or more precise than the text it amends, with one narrowing, A2.4 (d).
- **A2.1 Controls (§2.4, §2.5.4).** The must-pass controls are every implementation of an interface declared in a module's Contracts and every Contracts assembly, whether another module uses them or not.
  They replace the three implementations named in §2.5.4, one of which no longer exists.
- **A2.2 One closure rule (§2.5.2 to §2.5.4; stricter).** The closure also takes the declaring type of a nested type. §2.5.3 (2) to (5) apply to every implementation of a Contracts interface, inside and outside registered components. Rule (1) stays limited to
  components. The allow-list is exact by assembly and name and replaces the prohibited list: a BuildingBlocks or SharedKernel type that is not allowed fails. From SharedKernel only `AssemblyReference` is allowed. Rule (3) covers the whole
  namespace `Microsoft.Extensions.DependencyInjection`. Rule (4) also covers `MethodInvoker`, `ConstructorInvoker`, `PropertyInfo.GetValue` and `SetValue`, and `[UnsafeAccessor]`. Any method, hosts included, that takes a service provider
  and names a closure type is a factory and fails.
- **A2.3 Contracts (§2.4; stricter).** ARCH-C7 runs on every Contracts assembly permanently. An interface type is also forbidden as the direct result of a member, except for the static members that (1)
  allows. `<Module>` is not a type in the sense of this section while it declares no member.
  A Contracts assembly declares no type parameter, because one can stand for a delegate or an interface. Its interfaces inherit from no interface outside it, because a call of such a member names no port.
- **A2.4 Lock order (§2.6; stricter, with one narrowing).**
  - (a) **Place.** In the modules of a component, the hosts and BuildingBlocks, an instruction that names a member of another member's port, apart from a re-check of (c), stands only in a handler class of a member: sealed, not generic, derived directly from `object`, and without an interface that is not a handler
    interface. There it stands in a handler method, or in private code that the handler methods of the class use, and runs when it is called: no iterator and no own async
    method builder. For a method that it is not approved for, a re-check of (c) is a port call like any other. `async void` fails like an own async method builder.
  - (b) **Order.** In a command handler method, which implements a member of `ICommandHandler<,>` or `IIdempotentHandler<,>`, every path from its start passes an approved re-check, and reads its answer, before a port call. The re-check counts only if its
    task is returned directly or awaited directly, in the same `try`. The answer stays in a local variable; put into a field, a property or a new object it is lost. Read means that a branch, a comparison or a call uses the answer or one of its
    members. A call of own code that reaches a port does not read the answer that it gets. What cannot be followed counts as unguarded.
  - (c) **Re-checks** are a closed list in the test code: `IWorkspaceMembershipGuard.RevalidateWriteAsync` and, inside Workspaces, `IWorkspaceStore.LockMembershipAsync`. The entry approves re-checks per command handler method; every path needs one of
    them, and no other counts. A re-check that is not about the membership also names the only handler methods it is approved for, and that also holds for own methods that lead to it. Every re-check on the list refuses to run without
    an active unit of work. An own method may stand for a re-check if it returns an answer, cannot be overridden, and each of its normal ends
    comes after the answer of such a re-check; one may lead to another, without a circle. New rows are reviewed like a change of the allow-list.
  - (d) **Narrowing:** an async body is followed as in a synchronous completion. The jumps to resume points, at its start and at the start of a `try`, are not paths of their own.
  - (e) **Side entries.** No class of the module names a member of a handler interface, and no other class names a method that reaches a port. In the modules only endpoints name the dispatcher. Code that reaches a port is called, or handed as a
    delegate directly to a member of the closed list of executors: `ITenantUnitOfWork.ExecuteAsync`, `IControlPlaneTransaction.ExecuteAsync`, `TenantTransactionExtensions.ExecuteInTenantTransactionAsync`. From `System.Type` and `System.Reflection`,
    code of the module uses only an allow-list of harmless members; `Activator`, `dynamic`, compiled expressions, expression factories that take the name of a member, the Visual Basic runtime, `Unsafe` (but for the compiler's own helpers), function
    pointers and `[UnsafeAccessor]` fail. No type of a member or a host implements an executor, or the re-check of another module.
  - (f) **Exceptions** exist only for methods of `IDatabaseJobHandler` and `IExternalJobHandler`: one method, one port member, both with their signatures, and a reason. Command handlers have none. Query handlers, authorizers and event handlers
    need none, because §2.6 does not bind them.
- **A2.5 Identity and ids.** DocRelay types are identified by assembly and full name, methods by type, name and signature. What a framework or package type is, comes from the assembly that defines it; a delegate is `System.Delegate` and everything
  that derives from it. ARCH-C5 includes §2.5.5, ARCH-C9 includes the job ownership of Amendment A1.
- **A2.6 Record.** The test matrix adopted in §3 stands in `docs/evidence/ADR019-T01.md`, Appendix B, and the measured state of `b2c0171` in its §2.
- **A2.7 Duties that no test covers (§5).** Reviewers check the following, and each registering story proves it per handler on PostgreSQL, with a removed and a downgraded member and no effect. For an operation without a membership, a revoked
  invitation or grant takes their place.
  - A re-check is for the same workspace, for the caller, and in the same transaction as the port call. Its answer is respected, for `LockMembershipAsync` with the status of membership and workspace. Operations for owners and admins check the role.
  - A command handler that schedules an excepted job, or publishes an event whose handler calls another member's port, passes the membership re-check itself.

  A gated story whose module is in no component gets nothing from ARCH-C6; the IL check of ENT-00 §20 stays its duty.
