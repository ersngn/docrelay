# DocRelay backend engineering standards

**Status: mandatory for all backend work.** Owner decision Q7 of the I01-T01 architecture remediation (2026-12-03),
recorded in ADR-015 Amendment A4.

**Precedence.** The accepted ADRs (012–016), the SAD, the API contract and the database design take precedence.
Where this standard and an accepted ADR disagree, the ADR wins, and the conflict is raised as a proposed amendment.

**Reference implementation:** the Identity module (`src/Modules/Identity`) after I01-T01.

**How to read it.**
- **MUST** rules apply to every new or changed line. Most are enforced by tests (the "Gate" column in §18).
- **Existing technical debt** in merged code (F01–F05, W00) is listed in §19 and in
  [P1_FOUNDATION_REMEDIATION_PLAN.md](P1_FOUNDATION_REMEDIATION_PLAN.md). Debt is not a precedent: new code must not
  copy it, and it is not changed except by its own approved work package.

## 1. Clean Architecture and dependency direction (MUST)

| Layer | Owns | May depend on | Must not contain |
|---|---|---|---|
| Domain | Entities, value objects, pure policies, invariants, domain enums | SharedKernel, BCL | EF Core, Npgsql, ASP.NET Core, FluentValidation, `System.Data`, I/O, clocks, randomness, logging |
| Application | Commands, queries, handlers (use cases), narrow ports, application errors | Its own Domain, BuildingBlocks.Application, other modules' **Contracts** | DbContext, SQL, `UserManager`, framework or provider types, provider exceptions |
| Infrastructure | Port implementations, EF Core model and migrations, PostgreSQL-specific code, framework adapters, cryptography, serialization, validators (FluentValidation, ADR-014) | Its own Application/Domain, BuildingBlocks.Infrastructure | Use-case orchestration (handlers). Inside a registered module cycle a job handler class calls the port of another member itself, after its Application class; that call is no orchestration (ADR-019 Amendment A2) |
| Endpoints | HTTP mapping, request→command mapping, Problem Details | Its own Application, BuildingBlocks.Endpoints | Persistence (EF/Npgsql), business rules |
| Contracts | Cross-module DTOs, ports and integration events | Nothing (ADR-019 §2.1) | Persistence entities, internal types, behaviour that could forward a call (ADR-019 §2.4) |

- **Hosts** (Api, Worker, Migrator) are the only composition roots.
- Modules talk to each other only through Contracts or events; never through another module's DbContext, entities or
  internals (SAD §03).
- **A module cycle fails** unless it equals an entry of `ModuleCycleRegistry`, which is empty. Only the module that declares a
  port implements it, and what the implementation may name is an allow-list (ADR-019 §2.5, Amendment A2).
- Gates:
  - `SolutionArchitectureTests`;
  - `DependencyRulesTests`;
  - `ModuleGraphTests`, `EdgeRulesTests`, `PortRulesTests`, `ContractsRulesTests`, `LockOrderTests` (ADR-019, ARCH-C1 to C9);
  - `BackendStandardsTests.Use_case_handlers_live_in_their_module_application_layer`;
  - `…Domain_and_application_types_carry_no_persistence_or_framework_types_in_their_signatures`;
  - `…Module_contexts_live_in_infrastructure_and_map_only_their_own_entities`;
  - `…No_code_outside_a_module_infrastructure_uses_that_module_context`.

## 2. Organization and naming (MUST)

- **Folders are organized by feature, inside each layer:**
  - `Application/Accounts/Register/{RegisterCommand,RegisterHandler}.cs`;
  - `Domain/Verification/…`;
  - `Infrastructure/{Accounts,Verification,Outbound,Persistence/Configurations,Validation}`.

  There are no `Helpers`, `Utils` or `Common` folders.
- **One primary public type per file.** A small private nested type, or a record that exists only for that type, may
  stay with it.
- **No empty folders, speculative interfaces or future-feature scaffolding** (YAGNI).
- **Names say what something is or does:** `ActivateAsync`, `ReadForUpdateAsync`, `PermitsTransition`. Prefixes such as
  `Manager`, `Helper` and `Processor` are avoided.
- **English identifiers, comments and commit messages.** User-facing text is TR/EN, in resources only (§11).

## 3. SOLID, DRY, KISS and YAGNI (MUST, reviewed)

- **SRP:** a class has one reason to change. In Identity, token cryptography, the state codec, persistence, the policy
  and orchestration are separate types.
- **OCP and DIP:** handlers depend on ports. Variation is a parameter of a policy (`ReissueTrigger`), not a copied
  class.
- **ISP:** ports are narrow and purpose-specific: `IAccountStore`, `IVerificationTokenStore`, `IPasswordCredentials`.
  There are no "god" interfaces.
- **LSP:** a framework adapter that cannot support an operation throws `NotSupportedException`. It **never** reports
  success for something it does not do (fail closed).
- **DRY:** one authoritative source per rule. Limits live in the Domain rules (`AccountRules`, `VerificationRules`),
  and policies in pure Domain classes.
- **Defense in depth is not duplication.** Repeating a rule at a persistence or database security boundary is
  intentional when the boundary must hold for every caller. Examples:
  - the token store's `PermitsTransition` re-check;
  - `users_activation_guard`;
  - CHECK constraints;
  - grants.

  The repeat **calls** the single policy wherever possible, rather than re-implementing it.
- **KISS:** no intent inferred from object diffs, no side-channel state, and no exceptions used for control flow.
- **YAGNI:** no generic framework for unimplemented features. A pattern needs a concrete problem (§6).

## 4. Logical CQRS (MUST)

- Commands mutate and return `Result<T>`; queries project and never mutate.
- There is one handler per use case, dispatched by the existing dispatcher (ADR-014). No new mediator package.
- Request validation is a FluentValidation validator in Infrastructure, run by the pipeline.
- Business rules belong in Domain or in the handler, never in validators.

## 5. Pragmatic DDD (MUST where there are business rules)

- Use **pure Domain policies** for decisions; they are deterministic and take time as a parameter. Example:
  `VerificationIssuancePolicy.Decide/Plan/PermitsTransition`.
- Use **immutable value objects and records** for states and values:
  - `VerificationTokenState` with `Consume()`;
  - `StoredVerificationToken`, which keeps **Missing distinct from Unreadable**;
  - `AccountSnapshot`.
- **Aggregates stay small.** An explicit state machine is an enum plus transition methods, not a library.
- **Expected business outcomes are typed results** (`IssuanceDecision`, `PendingAccountCreation`, `Result`), not
  exceptions.
- **Infrastructure failures are never disguised as business outcomes.** Database errors, invariant violations and
  cancellation propagate.

## 6. Design patterns: when to use them

| Pattern | Use when | Do not |
|---|---|---|
| Repository / store | One purpose-specific port per aggregate or persistence concern (`IAccountStore`) | Generic `IRepository<T>`, or a repository for every table |
| Unit of Work / transaction executor | One executor per data plane (tenant UoW; `IControlPlaneTransaction`) | Hand-written Begin/Commit/Rollback in handlers |
| Specification | Many composable, reused query predicates (none yet) | A single simple `Where` |
| Strategy | Genuinely different algorithms chosen at runtime | Variation expressible as a parameter |
| Factory | Construction with invariants or validation (`ControlPlaneTransactionOptions.ForUser`) | Wrapping `new` |
| Adapter | Wrapping a framework behind a port (`PasswordCredentials` around `UserManager`) | Leaking the framework type through the port |
| Decorator / Pipeline behavior | Cross-cutting concerns for **all** requests (validation, authorization, tenant transaction) | Use-case logic; flows with deliberate multiple transactions (Identity) |
| Value object | Identity-free values with invariants and redacted `ToString` | Primitive obsession for security values |
| Aggregate | Consistency boundary with invariants | Large object graphs |
| Domain event | A fact that other modules react to (via outbox) | In-process control flow |
| State machine | An explicit lifecycle (pending → confirmed; active → consumed) | Implicit flags spread over layers |
| Result | Expected failures | Exceptions for business outcomes |
| Options | Validated, strongly typed configuration (`ValidateOnStart`) | Reading `IConfiguration` in logic |
| Outbox / Inbox / idempotent consumer | Reliable cross-module or external messaging (F04) | Broker or new infrastructure without an ADR |

- Prefer composition to inheritance.
- A base class needs at least two real users and a demonstrated benefit.
- Keep SharedKernel and BuildingBlocks small. **No custom enterprise framework.**

## 7. EF Core-first persistence (MUST)

- **One module-owned DbContext.**
  - Mappings live in `IEntityTypeConfiguration<T>` classes, written with the Fluent API.
  - The model maps the approved tables exactly (names, types, nullability, defaults, constraints, keys, partial
    indexes).
- **Reads:**
  - use LINQ projections of **granted columns only**, with `AsNoTracking` for read-only data;
  - never materialize a full entity from a table with restricted columns.
- **Writes:**
  - `SaveChangesAsync` (change tracking) or `ExecuteUpdateAsync` (set-based, immediate, no tracking);
  - optimistic concurrency through concurrency tokens; null-safe predicates must be proven.
- **Least privilege beats ORM convenience.**
  - A column the role may not insert or update is excluded from EF writes (`NotWrittenByTracking`). A tracked change to
    such a column fails closed; it is never silently dropped.
  - Nothing is generated or read back (no `RETURNING`) unless the role may SELECT it.
  - **Grants are never widened to make EF work.**
- **Every EF write on a restricted table has a generated-SQL test** that runs as the real role
  (`GeneratedSqlTests` pattern): exact column lists, predicates, no `RETURNING`.
- **`ExecuteUpdateAsync` bypasses the change tracker.** Never leave a stale tracked copy of a row that is updated
  set-based in the same transaction.
- **A repository may flush explicitly** (`SaveChangesAsync`) when statement order matters, and documents why. Otherwise
  the transaction executor flushes staged changes before commit.

## 8. Raw SQL: exceptions only (MUST)

- **Allowed only for:**
  - row locks (`FOR UPDATE`, `SKIP LOCKED`);
  - atomic upserts, claims and dedupes that EF cannot express;
  - session and transaction settings (`set_config`, `SET LOCAL`);
  - database time (`clock_timestamp()`);
  - catalog and role verification;
  - in migrations only: RLS, policies, grants, triggers and functions.
- **Convenience is never a reason.**
- **Every runtime call site** is parameterized, lives in a clearly named member of an Infrastructure class, and is a row
  of [RAW_SQL_INVENTORY.md](RAW_SQL_INVENTORY.md). The row gives the owner, member, API, operation, rationale,
  privileges, security constraints and evidence.
- **No directory-wide exemption.** Gate: `BackendStandardsTests.Runtime_raw_sql_matches_the_reviewed_inventory_exactly`
  (IL-based).

## 9. Migrations (MUST)

- **EF migrations and the Fluent API** for everything relational: tables, columns, keys, FKs, CHECKs, defaults, unique
  and partial indexes.
- **PostgreSQL-only DDL** (RLS, policies, grants and revokes, trigger functions, triggers) goes in **versioned SQL
  scripts per migration**:
  - path: `Persistence/Migrations/Sql/{migration id}/NNN_name.{up|down}.sql`;
  - embedded with an explicit `LogicalName` (one csproj line per migration);
  - loaded by `MigrationScripts.Load(assembly, name, sha256)`, which fails closed;
  - LF line endings are enforced by `.gitattributes`.
- **Applied migrations and their scripts are immutable.** A change is a new migration with new scripts. Gates:
  - the pin in the migration;
  - the reviewed manifest in `MigrationScriptTests`;
  - `BackendStandardsTests.Migrations_call_no_mutable_sql_helpers` (no C# SQL helper may be called from a migration).
- **Catalog invariant tests compare against a test-owned, reviewed expectation** (`IdentityCatalogExpectation`).
  - They never compare against the migration SQL or a production helper.
  - Every rule has a meaningful negative mutation.
- **Prove fresh install and the upgrade from the latest main** (schema dump equivalence when a migration is
  reorganized).
- **Down migrations are for development only.** Production never runs them.

## 10. Transactions and Unit of Work (MUST)

- **The use case owns the transaction boundary.**
  - The handler, or an Application service it calls and that documents the boundary (Identity's `VerificationReissue`
    for its two deliberate transactions), calls the data plane's executor.
  - Handlers, services and repositories never call Begin, Commit or Rollback.
- **Commit rule per data plane:**
  - **Control plane** (`IControlPlaneTransaction`): an explicit `TransactionOutcome`, so a successful `Result` may
    still roll back (enumeration-safe denials).
  - **Tenant plane** (`ITenantUnitOfWork.ExecuteAsync`, one executor since P1-D): an explicit `TransactionOutcome`.
    The pipeline's `TransactionBehavior` maps the command's `Result.IsSuccess` to Commit and a failed `Result` to
    Rollback (the CQRS rule is unchanged). The standalone `ExecuteInTenantTransactionAsync` joins the active unit of work,
    or runs an exclusive transaction on the same executor that commits whenever its work returns (unchanged contract).
  - A tenant command that needs "success but roll back" is not expressible through `TransactionBehavior` today. Raise it
    with the owner (a handler-level outcome would change the pipeline contract); never invent a workaround.
- **Commit and rollback are explicit (both planes, P1-D for the tenant plane).**
  - The work returns `TransactionOutcome.Commit(value)` or `TransactionOutcome.Rollback(value)`.
  - Denied, read-only and failed-business outcomes roll back.
  - Exceptions roll back and are rethrown.
- **The executor owns the whole lifecycle:**
  - the connection, the transaction-local scope settings and context enlistment;
  - flushing staged changes before commit (control plane: the executor flushes; tenant plane: each joined or standalone
    `ExecuteInTenantTransactionAsync` call flushes its context, and P1-D added no extra `SaveChanges`);
  - commit, rollback, and cleanup (detach, `ChangeTracker.Clear()` and a fresh connection object, after every outcome on
    both planes);
  - **no nesting or concurrent use** (an atomic claim), and fail-closed use outside a transaction (command guard); on the
    tenant plane, joined operations never overlap (parallel database operations on one transaction are rejected), only
    the owner's flow may run commands, and an operation, SaveChanges or command still running when the outcome is
    decided (an unawaited child task) disqualifies the transaction: its contexts become unusable (never reset
    concurrently or reused), and a connection still in use is released by the thread that ends its last command, never
    concurrently (P1-D evidence §17–§18);
  - **structured awaiting (owner decision, P1-D evidence §19):** every database operation inside a transaction is
    awaited before the work returns. Parallel database operations and fire-and-forget database work inside a
    transaction are prohibited. An abandoned reader may keep its connection and an uncommitted server transaction
    (accepted development-stage limitation). A server-side transaction timeout policy, abandoned-connection recovery
    and a pool exhaustion assessment are production-readiness requirements. P1-D.2 adds forced server-side limits and
    pool sizes as initial development and test defaults (below); the three requirements stay open for production
    (the values, the client-side slot of an abandoned reader, and the connection budget of a real deployment);
  - exception-safe cleanup that never overrides a committed outcome.
- **A database error aborts the PostgreSQL transaction** (no savepoints in executor-owned transactions), and PostgreSQL
  answers a later COMMIT with a silent rollback. Both executors therefore refuse to commit after any failed or cancelled
  command (enforced). Both executors also verify the commit itself (the tenant executor since P1-D, the control plane
  since P1-D.1): a probe pipelined before COMMIT, in the same round trip, fails on an aborted transaction, which covers
  failures that EF command interception never sees (a reader failing mid-stream, a raw command). Under structured
  awaiting nothing runs between the probe and the COMMIT. Code that catches a provider exception still returns a
  rollback outcome, so that the answer is explicit.
- **The commit also verifies ownership (P1-D.2, ADR-015 A4.6).** The executor commits only its own transaction: a
  token stored when the transaction begins is checked by the commit probe, and a transaction that was ended or
  replaced behind the executor is refused as an ownership violation with unknown earlier effects.
  - **Never** send transaction control, a savepoint, a session reset or a change of a forced limit as SQL text, and
    never call a savepoint API. Architecture tests screen the string literals of the compiled code for them (any
    letter case for the plain forms; SQL comments and dollar-quoted bodies removed first); the only transaction
    control in SQL text is the executors' own COMMIT. The screen does not see SQL composed at run time, so the rule
    holds by review as well.
  - **Never** read, write or copy the ownership token setting outside `TransactionOwnership` and the executor code
    that uses it (a guardrail test pins the five files). The check finds a transaction ended or replaced by mistake; it is not a
    defence against code that copies the token on purpose.
  - The check runs on commit paths only. A premature COMMIT followed by a rollback outcome, an exception or an
    aborted transaction, and a savepoint rollback, are not detected at runtime (accepted for development; the
    production disposition is open).
  - A control-plane lookup that never commits uses `ControlPlaneTransactionOptions.UnscopedRollbackOnly`. `Unscoped`
    is for the rare unscoped transaction that commits; it pays one statement at begin.
- **Cleanup never changes an outcome:** a committed result or the original exception always stands, and an
  unrecoverable context fails closed.
- **Commit uses `CancellationToken.None`:** the request token never cancels a started commit. Cancellation applies until
  then. Both data planes follow this (control plane since PR #23, tenant plane since P1-E).
- **The commit invariant (ADR-015 A4.6, owner amendment P1-D.2).** The full text is in the ADR; the rules for code are:
  - **Success only on confirmation:** a transaction is reported as committed only when the server answered its
    commit.
  - **"Not committed" only with evidence:** the executor never sent the COMMIT, or the server reported a non-fatal
    error and the session survived. Never claim more: a message says what the executor did with its own transaction
    ("the executor did not commit it"), not that all work was rolled back.
  - **Everything else is ambiguous:** a lost session, a FATAL error, a bound that expired without an answer, and any
    state the classification does not know. The provider's failure propagates unchanged. Never classify it as a
    rollback or as "not applied", and never add a blind retry.
  - **No rollback call after a failed commit step.** The provider's answer there proves nothing; disposal ends what is
    still open. The one exception is the aborted-transaction refusal, whose transaction is still open and is rolled
    back explicitly.
  - **The classification is internal** (`TransactionOutcomeClassifier`). Never introduce a public result type for it,
    and never make behaviour depend on which command of a batch an error is attributed to.
- **Repeat safety (no blind retry).**
  - A **blind retry** runs an operation's effect again after an attempt whose outcome is not confirmed as "not
    applied", without a durable server-side mechanism that makes the second run a no-op or an exact replay.
  - The executors, the pipeline, the provider and EF never retry a transaction. A worker re-runs a job only through
    the fenced completion path.
  - A caller may repeat an operation after an ambiguous outcome only through a repeat-safe path: the same idempotency
    key and payload, a fenced job redelivery, a decision taken from committed state under a lock, or `If-Match`.
  - **Every new write operation states its repeat behaviour** after an applied commit whose acknowledgement was
    lost, and has a test for it.
  - An ambiguous outcome stays an HTTP 500; no public error code is added for it.
- **Outcome logging.** Every outcome other than a confirmed commit or rollback is logged once: event 41004 (control
  plane) or 41005 (tenant), with the class, the step, the exception's type name, the SQLSTATE, the severity, the
  session state and the rollback state. Never log an exception object, a server message, SQL text, a parameter or an
  identifier from these paths. A failed rollback is reported by the outcome event; the cleanup events (41001, 41002)
  are for the steps after the outcome. A tenant transaction that ends with work still running on a path that does not
  commit is reported by event 41003, not by an outcome event.
- **Forced time limits and pool sizes (`DataSourceLimits`, `HostDatabaseLimits`).**
  - The three restricted data sources force them, whatever the connection string says: the server's statement,
    idle-in-transaction and transaction limits (startup options), the command timeout, the commit bound, the
    cancellation wait, the connect and pool-wait timeout, pooling itself and the pool size. A connection string that
    names several hosts still gets one pool per host; the pool budget assumes one host.
  - **No host and no configuration supplies a time limit.** A host states only its pool sizes, as code constants.
    Only tests pass other limits, through the internal factory overloads.
  - **Never change a pinned limit inside a transaction** (for example a session-level `SET statement_timeout`).
  - The statement limit does not act on the commit step; the commit is bounded by the commit bound and the
    transaction limit.
  - The values are initial development and test defaults. Production values are an open deployment decision, and the
    commit step's bound (M-1) stays a Major production-readiness item until they are decided and verified.
  - The Migrator is not affected.
- **The two executors side by side.** They are two classes on purpose (different roles, scopes and context models);
  what they share is the outcome rule set, not a base class.

  | | Tenant plane (`TenantUnitOfWork`) | Control plane (`ControlPlaneTransaction`) |
  |---|---|---|
  | Database role | `docrelay_app` | `docrelay_control` |
  | Scope | `app.workspace_id`, set by the scope interceptor on every adoption | `app.user_id`, set once at begin (`ForUser`); none when unscoped |
  | Contexts | join lazily; one joined operation at a time (leases) | every registered context is enlisted at begin |
  | Ownership token | stored by the first scope statement | stored by the begin statement; none for `UnscopedRollbackOnly` |
  | Unawaited work at the outcome | detected: the transaction is disqualified, contexts become unusable, event 41003 | forbidden by contract only |
  | Commit | probe and `COMMIT` in one batch, with the commit bound | the same |
  | Outcome classification | `TransactionOutcomeClassifier` | the same |
  | Outcome event | 41005 | 41004 |
  | Cleanup event | 41002 | 41001 |
  | After every outcome | change tracker cleared, transaction detached, a fresh connection object per context | the same |

- **Deliberate multi-transaction flows** (Identity: an unscoped lookup, then a user-scoped write) are explicit separate
  executor calls, documented on the handler. Never fold them into a universal behavior.
- **Document the lock order and keep it.** Identity locks the account, then the token.

## 11. Errors and localization (MUST)

- **Expected failures use `Result`/`Error`** with stable codes from `ErrorCodes`/`FieldErrorCodes`, mapped to RFC 9457
  by the shared catalog. TR/EN text lives only in the resources.
- **Framework errors map by explicit rules** (by code set or by source), never by code-name prefixes. Unknown errors are
  never turned into new user-facing codes.
- **No exception or database detail** reaches responses, logs or `ToString`.

## 12. Configuration, async and nullability (MUST)

- **Configuration:** strongly typed options per section, validated by `IValidateOptions` with `ValidateOnStart`.
  - Limits come from Domain rules.
  - Nothing connects to a service or reads keys at startup; readiness is checked lazily and fails closed (503).
- **Async:**
  - async all the way, with `CancellationToken` on every I/O method, passed through;
  - `ConfigureAwait(false)` in libraries;
  - no `.Result` or `.Wait()`.
- **Nullable reference types and warnings-as-errors are on.** No `!` without a proof comment, or an invariant the line
  above establishes.
  - **One standing exception:** a command or query member that its request validator requires (`NotEmpty`) may be
    dereferenced with `!` in the handler. The pipeline validates before every handler.
  - Prefer patterns (`is { } x`) or `[NotNullWhen]` over `!` everywhere else.
- **Framework APIs without a `CancellationToken`** (for example `UserManager.CreateAsync`): check the token before
  calling them, and record the limitation.

## 13. Sensitive data, logging and observability (MUST)

- **Types that hold secrets or PII** override `ToString` to redact their content. This covers commands, tokens, hashes,
  snapshots, payloads and entities.
- **Nothing is logged** that could identify someone or grant access: raw tokens, digests, keys, passwords, hashes,
  email addresses, payloads or SQL parameter values. `LogParameters` and `IncludeErrorDetail` stay off.
- **Logging uses `LoggerMessage` source generators** with stable event ids.
- **Tests use synthetic data only.**
- **Metrics (first introduced by I04-SEC-02):**
  - instruments are created through the host's `IMeterFactory`, on one meter per module (`DocRelay.<Module>`);
  - instruments are named `docrelay.<module>.<area>.<measure>` (for example `docrelay.identity.admission.refusals`) and
    carry a unit and a description;
  - tag names are snake_case, and tag values come only from closed, low-cardinality sets mapped by exhaustive switches;
  - an identifier (account, workspace, email, address, session, token) is **never** a tag;
  - exporters, exemplars and trace links need a reviewed decision (SAD §16).

## 14. Security and concurrency (MUST)

- **Least privilege:**
  - per-role connection credentials;
  - exact column grants;
  - FORCE RLS for tenant tables;
  - a non-owner runtime role;
  - fail-closed role verification when a connection opens.
- **Persisted security state uses database time.** Locks are taken before reading time-dependent state.
- **Concurrency correctness** is shown by tests with many concurrent requests across separate DI scopes and data
  sources (application instances), not by reasoning alone.

## 15. Testing (MUST)

- **Unit:** pure Domain policies at every boundary; codecs and formats with known-answer vectors from an independent
  implementation; framework adapters against the framework itself as the oracle.
- **Integration:** real PostgreSQL (Testcontainers) and real restricted roles.
  - Generated-SQL tests cover restricted writes; catalog invariants run with negative controls.
  - Rollback is shown by fault injection, and concurrency by real parallel requests.
- **Architecture:** the gates in §18.
- **Mutation evidence for security invariants:**
  - every mutant must **build** (check `0 Error(s)` and fresh binaries) before its test result counts;
  - tests run against stale binaries are not evidence.
- **Characterization first:** before a refactoring, the existing suite is the safety net.
  - Existing tests are not deleted or weakened to make a refactoring pass.
  - An assertion may only become stronger (for example a root-cause assertion instead of an exception type).
- **Test counts and green CI are not proof of design quality.**

## 16. Code review checklist (human; cannot be fully automated)

- The responsibility split and naming (SRP, cohesion); the absence of speculative abstractions.
- The justification of every new port, pattern or base class.
- The text of every new raw-SQL statement, and its inventory row.
- Error mapping and localization keys; redaction of new sensitive types.
- Lock order, transaction boundaries and outcome choice (commit or rollback) in new handlers.
- That migrations are new rather than edited, and that the catalog expectation changes were deliberate.
- Security residual risks recorded in the ADR or evidence.

## 17. Definition of Done (backend)

- The acceptance criteria are covered by tests. All applicable checks selected by change-aware CI pass on the final
  commit, with `CI gate` green (`docs/development/CI_EXECUTION_POLICY.md`). Full cross-stack CI is required when both
  scopes are affected, when the classification requires it, or when explicitly authorized.
- There is no new layer violation, unexplained raw SQL or migration edit, and the inventory and expectations are
  updated in the same PR.
- Evidence is written (commands run, results, limitations). Human review is done.
- Completion is recorded only per CLAUDE.md, after the merge.

## 18. Automated gates

| Rule | Gate |
|---|---|
| Layer dependencies, framework-free Domain/Application, no persistence in Endpoints | `SolutionArchitectureTests`, `DependencyRulesTests` |
| Module cycles only as an exact registry entry (none today); every assembly is read | `ModuleGraphTests` (ARCH-C1, C2, C6, C8) |
| Who implements a port, and what an implementation may name | `PortRulesTests` (ARCH-C5) |
| What a Contracts assembly may hold | `ContractsRulesTests` (ARCH-C7) |
| Inside a registered cycle: allowed types, events, and a membership re-check before a port call. Structure only: authorization and deadlocks are proven by the registering story (ADR-019 A2.7). Not complete: FU-ADR019-1 to FU-ADR019-3 are resolved before the first registration (`docs/evidence/ADR019-T01.md` §14.3) | `EdgeRulesTests`, `LockOrderTests` (ARCH-C3, C4, C6) |
| A module schedules only its own jobs | `ModuleJobTypeOwnershipTests` (ARCH-C9, ADR-019 Amendment A1) |
| No framework or persistence types in Domain/Application signatures | `BackendStandardsTests.Domain_and_application_types_carry_no_persistence_or_framework_types_in_their_signatures` |
| Handlers in a module's Application layer (explicit F04 baseline) | `BackendStandardsTests.Use_case_handlers_live_in_their_module_application_layer` |
| Module context ownership, no cross-module entities or contexts | `BackendStandardsTests.Module_contexts_*`, `…No_code_outside_*` |
| Raw SQL only per the inventory | `BackendStandardsTests.Runtime_raw_sql_matches_the_reviewed_inventory_exactly` (with a scanner self-check) |
| No mutable helpers in migrations (explicit merged baseline) | `BackendStandardsTests.Migrations_call_no_mutable_sql_helpers` |
| Immutable migration scripts | `MigrationScriptTests` |
| Tenant and control-plane setting writers, no pooling, no retries | `PersistenceGuardrailTests` |
| Catalog security contract | `CatalogInvariantTests`, `IdentityCatalogInvariantTests` |
| Analyzers | warnings are errors everywhere. Production code (`src/`) builds with the recommended analyzer rule set (`Directory.Build.props`), the code-metrics rules CA1502 and CA1506 at their default thresholds, and the .NET naming conventions (IDE1006); the scoped exceptions, each with its reason, are in `.editorconfig` (P1-G). Tests and spikes keep the default rule set (`tests/Directory.Build.props`). A suppression in code is a `#pragma` with the reason on the same line |

## 19. Technical debt management

- **Debt is recorded, never silent:** the inventory status "Baseline", the explicit baselines in
  `BackendStandardsTests`, and the [P1 plan](P1_FOUNDATION_REMEDIATION_PLAN.md).
- **Each item has an owner work package and exit criteria.** Removing a baseline entry is part of that work package,
  which also proves that the baseline list shrank.
- **Known merged debt (P1, not changed by I01-T01):**
  - helper-rendered SQL in merged migrations, and catalog tests that partly derive their expectation from production
    helpers (dispatch queue, tenant probes);
  - ~~three copies of the role check~~: resolved by P1-C (PR #29; one `RoleVerifyingDataSource`; inventory row RS-25). The
    architecture test `Only_the_role_verifying_builder_creates_data_sources_and_only_the_three_factories_use_it` pins
    it;
  - ~~two tenant transaction mechanisms, commits that use the request token, and a tenant commit rule
    (`Result.IsSuccess`) that differs from the control plane's explicit outcome~~: resolved by P1-E (commit token) and
    P1-D (one executor with explicit outcomes; PR #26, merged). The architecture test
    `Only_the_transaction_executors_control_transaction_lifecycles` pins the remaining owners;
  - ~~two EF-expressible raw UPDATEs (RS-13, RS-15)~~: resolved by P1-F (both are `ExecuteUpdateAsync` calls; the
    generated SQL is asserted as the real role by `MessagingGeneratedSqlTests`);
  - ~~the analyzer baseline~~: resolved for production code by P1-G (see the Analyzers row above); tests and spikes
    keep the default rule set (35 findings of the recommended set, recorded in `docs/evidence/P1-FINAL.md` §5).
