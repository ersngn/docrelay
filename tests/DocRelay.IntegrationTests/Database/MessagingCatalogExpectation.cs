namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The reviewed catalog contract of the <c>messaging</c> schema (ADR-014 F04, ADR-016 §6), owned by the tests and
/// independent of the code under test: it is not built from a migration, its scripts or any production SQL
/// helper (P1-B). It was captured once from PostgreSQL 17 after migrating main <c>cec159e</c> (no migration differed
/// from main on the capturing commit; P1-FINAL evidence) and reviewed against ADR-016 §6: the global dispatch queue has
/// no tenant policy, the runtime role may only enqueue, the scheduler reads and leases through column grants, and the
/// four tenant tables carry the canonical tenant policy. A deliberate schema or privilege change edits this file in the
/// same reviewed change as the new migration. U01 (ADR-016 Amendment A1, ADR-015 A12.1): the outbox, inbox and jobs policies
/// name <c>docrelay_app</c>, and the scheduler reads their metadata columns through narrowed SELECT policies. N01 (ADR-016 Amendment
/// A2): the queue lane, its CHECK, the lane-leading queued index and one INSERT and one SELECT column grant; no policy changed.
/// </summary>
internal static class MessagingCatalogExpectation
{
    public const string Schema = "messaging";

    /// <summary>Every column: <c>table|position|name|type|not null|default</c> (PostgreSQL deparse).</summary>
    public static IReadOnlySet<string> Columns { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "dispatch_queue|1|id|uuid|t|",
        "dispatch_queue|2|workspace_hint_id|uuid|t|",
        "dispatch_queue|3|job_id|uuid|t|",
        "dispatch_queue|4|status|character varying(48)|t|'queued'::character varying",
        "dispatch_queue|5|available_at|timestamp with time zone|t|now()",
        "dispatch_queue|6|lease_until|timestamp with time zone|f|",
        "dispatch_queue|7|lease_token|uuid|f|",
        "dispatch_queue|8|attempt_count|integer|t|0",
        "dispatch_queue|9|max_attempts|integer|t|8",
        "dispatch_queue|10|created_at|timestamp with time zone|t|now()",
        "dispatch_queue|11|lane|character varying(16)|t|'default'::character varying",
        "idempotency_requests|1|id|uuid|t|",
        "idempotency_requests|2|workspace_id|uuid|t|",
        "idempotency_requests|3|actor_scope_hash|bytea|t|",
        "idempotency_requests|4|operation|character varying(100)|t|",
        "idempotency_requests|5|idempotency_key|character varying(120)|t|",
        "idempotency_requests|6|request_hash|bytea|t|",
        "idempotency_requests|7|resource_id|uuid|f|",
        "idempotency_requests|8|status_code|integer|f|",
        "idempotency_requests|9|expires_at|timestamp with time zone|t|",
        "idempotency_requests|10|created_at|timestamp with time zone|t|now()",
        "inbox_messages|1|id|uuid|t|",
        "inbox_messages|2|workspace_id|uuid|t|",
        "inbox_messages|3|consumer|character varying(100)|t|",
        "inbox_messages|4|message_id|uuid|t|",
        "inbox_messages|5|processed_at|timestamp with time zone|t|now()",
        "inbox_messages|6|created_at|timestamp with time zone|t|now()",
        "jobs|1|id|uuid|t|",
        "jobs|2|workspace_id|uuid|t|",
        "jobs|3|job_type|character varying(100)|t|",
        "jobs|4|resource_id|uuid|t|",
        "jobs|5|idempotency_key|character varying(180)|t|",
        "jobs|6|payload|jsonb|t|'{}'::jsonb",
        "jobs|7|status|character varying(48)|t|'queued'::character varying",
        "jobs|8|last_error_code|character varying(80)|f|",
        "jobs|9|attempt_fence|integer|t|0",
        "jobs|10|version|bigint|t|1",
        "jobs|11|created_at|timestamp with time zone|t|now()",
        "outbox_messages|1|id|uuid|t|",
        "outbox_messages|2|workspace_id|uuid|t|",
        "outbox_messages|3|event_type|character varying(120)|t|",
        "outbox_messages|4|schema_version|smallint|t|1",
        "outbox_messages|5|aggregate_id|uuid|t|",
        "outbox_messages|6|aggregate_version|bigint|t|",
        "outbox_messages|7|correlation_id|uuid|t|",
        "outbox_messages|8|payload|jsonb|t|",
        "outbox_messages|9|status|character varying(48)|t|'pending'::character varying",
        "outbox_messages|10|available_at|timestamp with time zone|t|now()",
        "outbox_messages|11|published_at|timestamp with time zone|f|",
        "outbox_messages|12|created_at|timestamp with time zone|t|now()",
    };

    /// <summary>Every constraint: <c>table|name|definition</c>.</summary>
    public static IReadOnlySet<string> Constraints { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "dispatch_queue|ck_dispatch_queue_attempts|CHECK (((attempt_count >= 0) AND ((max_attempts >= 1) AND (max_attempts <= 20))))",
        "dispatch_queue|ck_dispatch_queue_id_uuidv7|CHECK ((COALESCE((uuid_extract_version(id))::integer, 0) = 7))",
        "dispatch_queue|ck_dispatch_queue_lane|CHECK (((lane)::text = ANY ((ARRAY['default'::character varying, 'email'::character varying])::text[])))",
        "dispatch_queue|ck_dispatch_queue_lease_only_running|CHECK ((((status)::text = 'running'::text) OR ((lease_token IS NULL) AND (lease_until IS NULL))))",
        "dispatch_queue|ck_dispatch_queue_queued_attempt_left|CHECK ((((status)::text <> 'queued'::text) OR (attempt_count < max_attempts)))",
        "dispatch_queue|ck_dispatch_queue_running_lease|CHECK ((((status)::text <> 'running'::text) OR ((lease_token IS NOT NULL) AND (lease_until IS NOT NULL))))",
        "dispatch_queue|ck_dispatch_queue_status|CHECK (((status)::text = ANY ((ARRAY['queued'::character varying, 'running'::character varying, 'succeeded'::character varying, 'dead'::character varying, 'cancelled'::character varying])::text[])))",
        "dispatch_queue|fk_dispatch_queue_job|FOREIGN KEY (workspace_hint_id, job_id) REFERENCES messaging.jobs(workspace_id, id) ON DELETE RESTRICT",
        "dispatch_queue|fk_dispatch_queue_workspace|FOREIGN KEY (workspace_hint_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "dispatch_queue|pk_dispatch_queue|PRIMARY KEY (id)",
        "dispatch_queue|uq_dispatch_queue_pointer|UNIQUE (workspace_hint_id, job_id)",
        "idempotency_requests|fk_idempotency_requests_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "idempotency_requests|pk_idempotency_requests|PRIMARY KEY (id)",
        "idempotency_requests|uq_idempotency_requests_key|UNIQUE (workspace_id, actor_scope_hash, operation, idempotency_key)",
        "idempotency_requests|uq_idempotency_requests_workspace_id|UNIQUE (workspace_id, id)",
        "inbox_messages|fk_inbox_messages_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "inbox_messages|pk_inbox_messages|PRIMARY KEY (id)",
        "inbox_messages|uq_inbox_messages_consumer_message|UNIQUE (workspace_id, consumer, message_id)",
        "inbox_messages|uq_inbox_messages_workspace_id|UNIQUE (workspace_id, id)",
        "jobs|ck_jobs_attempt_fence|CHECK ((attempt_fence >= 0))",
        "jobs|ck_jobs_status|CHECK (((status)::text = ANY ((ARRAY['queued'::character varying, 'running'::character varying, 'succeeded'::character varying, 'failed'::character varying, 'dead'::character varying, 'cancelled'::character varying])::text[])))",
        "jobs|ck_jobs_version|CHECK ((version > 0))",
        "jobs|fk_jobs_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "jobs|pk_jobs|PRIMARY KEY (id)",
        "jobs|uq_jobs_idempotency_key|UNIQUE (workspace_id, idempotency_key)",
        "jobs|uq_jobs_workspace_id|UNIQUE (workspace_id, id)",
        "outbox_messages|ck_outbox_messages_status|CHECK (((status)::text = ANY ((ARRAY['pending'::character varying, 'processing'::character varying, 'published'::character varying, 'dead'::character varying])::text[])))",
        "outbox_messages|fk_outbox_messages_workspace|FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces(id) ON DELETE RESTRICT",
        "outbox_messages|pk_outbox_messages|PRIMARY KEY (id)",
        "outbox_messages|uq_outbox_messages_workspace_id|UNIQUE (workspace_id, id)",
    };

    /// <summary>Every index: <c>table|name|definition</c> (partial-index predicates included).</summary>
    public static IReadOnlySet<string> Indexes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "dispatch_queue|ix_dispatch_queue_queued|CREATE INDEX ix_dispatch_queue_queued ON messaging.dispatch_queue USING btree (lane, available_at, id) WHERE ((status)::text = 'queued'::text)",
        "dispatch_queue|ix_dispatch_queue_running|CREATE INDEX ix_dispatch_queue_running ON messaging.dispatch_queue USING btree (lease_until, id) WHERE ((status)::text = 'running'::text)",
        "dispatch_queue|pk_dispatch_queue|CREATE UNIQUE INDEX pk_dispatch_queue ON messaging.dispatch_queue USING btree (id)",
        "dispatch_queue|uq_dispatch_queue_pointer|CREATE UNIQUE INDEX uq_dispatch_queue_pointer ON messaging.dispatch_queue USING btree (workspace_hint_id, job_id)",
        "idempotency_requests|ix_idempotency_requests_expiry|CREATE INDEX ix_idempotency_requests_expiry ON messaging.idempotency_requests USING btree (workspace_id, expires_at)",
        "idempotency_requests|pk_idempotency_requests|CREATE UNIQUE INDEX pk_idempotency_requests ON messaging.idempotency_requests USING btree (id)",
        "idempotency_requests|uq_idempotency_requests_key|CREATE UNIQUE INDEX uq_idempotency_requests_key ON messaging.idempotency_requests USING btree (workspace_id, actor_scope_hash, operation, idempotency_key)",
        "idempotency_requests|uq_idempotency_requests_workspace_id|CREATE UNIQUE INDEX uq_idempotency_requests_workspace_id ON messaging.idempotency_requests USING btree (workspace_id, id)",
        "inbox_messages|pk_inbox_messages|CREATE UNIQUE INDEX pk_inbox_messages ON messaging.inbox_messages USING btree (id)",
        "inbox_messages|uq_inbox_messages_consumer_message|CREATE UNIQUE INDEX uq_inbox_messages_consumer_message ON messaging.inbox_messages USING btree (workspace_id, consumer, message_id)",
        "inbox_messages|uq_inbox_messages_workspace_id|CREATE UNIQUE INDEX uq_inbox_messages_workspace_id ON messaging.inbox_messages USING btree (workspace_id, id)",
        "jobs|ix_jobs_workspace_status|CREATE INDEX ix_jobs_workspace_status ON messaging.jobs USING btree (workspace_id, status, created_at)",
        "jobs|pk_jobs|CREATE UNIQUE INDEX pk_jobs ON messaging.jobs USING btree (id)",
        "jobs|uq_jobs_idempotency_key|CREATE UNIQUE INDEX uq_jobs_idempotency_key ON messaging.jobs USING btree (workspace_id, idempotency_key)",
        "jobs|uq_jobs_workspace_id|CREATE UNIQUE INDEX uq_jobs_workspace_id ON messaging.jobs USING btree (workspace_id, id)",
        "outbox_messages|ix_outbox_messages_workspace_status|CREATE INDEX ix_outbox_messages_workspace_status ON messaging.outbox_messages USING btree (workspace_id, status, available_at, id)",
        "outbox_messages|pk_outbox_messages|CREATE UNIQUE INDEX pk_outbox_messages ON messaging.outbox_messages USING btree (id)",
        "outbox_messages|uq_outbox_messages_workspace_id|CREATE UNIQUE INDEX uq_outbox_messages_workspace_id ON messaging.outbox_messages USING btree (workspace_id, id)",
    };

    /// <summary>Every policy: <c>table|name|permissive|command|roles|using=…|check=…</c> (r = SELECT, a = INSERT, w = UPDATE, * = ALL).</summary>
    public static IReadOnlySet<string> Policies { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "dispatch_queue|dispatch_enqueue|true|a|docrelay_app|using=<null>|check=((workspace_hint_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid) AND ((status)::text = 'queued'::text) AND (lease_token IS NULL) AND (lease_until IS NULL) AND (attempt_count = 0))",
        "dispatch_queue|dispatch_scheduler_select|true|r|docrelay_scheduler|using=((status)::text = ANY ((ARRAY['queued'::character varying, 'running'::character varying, 'succeeded'::character varying, 'dead'::character varying, 'cancelled'::character varying])::text[]))|check=<null>",
        "dispatch_queue|dispatch_scheduler_update|true|w|docrelay_scheduler|using=((status)::text = ANY ((ARRAY['queued'::character varying, 'running'::character varying])::text[]))|check=(((status)::text = ANY ((ARRAY['queued'::character varying, 'running'::character varying, 'succeeded'::character varying, 'dead'::character varying, 'cancelled'::character varying])::text[])) AND (attempt_count <= max_attempts))",
        "idempotency_requests|tenant_scope|true|*|public|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        "inbox_messages|tenant_scope|true|*|docrelay_app|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        "jobs|tenant_scope|true|*|docrelay_app|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        "outbox_messages|tenant_scope|true|*|docrelay_app|using=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|check=(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)",
        // ADR-016 Amendment A1 (U01): the scheduler's narrowed catch-up reads.
        "inbox_messages|catch_up_scheduler_select|true|r|docrelay_scheduler|using=((consumer)::text = 'audit.recorder'::text)|check=<null>",
        "jobs|catch_up_scheduler_select|true|r|docrelay_scheduler|using=(((job_type)::text = 'event.deliver'::text) AND ((idempotency_key)::text ~~ 'deliver:%:audit.recorder'::text))|check=<null>",
        "outbox_messages|catch_up_scheduler_select|true|r|docrelay_scheduler|using=((event_type)::text = 'audit.audit_requested'::text)|check=<null>",
    };

    /// <summary>Every table privilege of a role other than the owner: <c>table|role|privilege</c>.</summary>
    public static IReadOnlySet<string> TableGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "idempotency_requests|docrelay_app|INSERT",
        "idempotency_requests|docrelay_app|SELECT",
        "inbox_messages|docrelay_app|INSERT",
        "inbox_messages|docrelay_app|SELECT",
        "jobs|docrelay_app|INSERT",
        "jobs|docrelay_app|SELECT",
        "outbox_messages|docrelay_app|INSERT",
        "outbox_messages|docrelay_app|SELECT",
    };

    /// <summary>Every column privilege of a role other than the owner: <c>table|column|role|privilege</c>.</summary>
    public static IReadOnlySet<string> ColumnGrants { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "dispatch_queue|attempt_count|docrelay_scheduler|SELECT",
        "dispatch_queue|attempt_count|docrelay_scheduler|UPDATE",
        "dispatch_queue|available_at|docrelay_app|INSERT",
        "dispatch_queue|available_at|docrelay_scheduler|SELECT",
        "dispatch_queue|available_at|docrelay_scheduler|UPDATE",
        "dispatch_queue|id|docrelay_app|INSERT",
        "dispatch_queue|id|docrelay_scheduler|SELECT",
        "dispatch_queue|job_id|docrelay_app|INSERT",
        "dispatch_queue|job_id|docrelay_scheduler|SELECT",
        "dispatch_queue|lane|docrelay_app|INSERT",
        "dispatch_queue|lane|docrelay_scheduler|SELECT",
        "dispatch_queue|lease_token|docrelay_scheduler|SELECT",
        "dispatch_queue|lease_token|docrelay_scheduler|UPDATE",
        "dispatch_queue|lease_until|docrelay_scheduler|SELECT",
        "dispatch_queue|lease_until|docrelay_scheduler|UPDATE",
        "dispatch_queue|max_attempts|docrelay_app|INSERT",
        "dispatch_queue|max_attempts|docrelay_scheduler|SELECT",
        "dispatch_queue|status|docrelay_scheduler|SELECT",
        "dispatch_queue|status|docrelay_scheduler|UPDATE",
        "dispatch_queue|workspace_hint_id|docrelay_app|INSERT",
        "dispatch_queue|workspace_hint_id|docrelay_scheduler|SELECT",
        // The reservation upsert rewrites an expired reservation (request_hash, expires_at, created_at, and the two receipt
        // columns); the receipt itself writes resource_id and status_code.
        "idempotency_requests|created_at|docrelay_app|UPDATE",
        "idempotency_requests|expires_at|docrelay_app|UPDATE",
        "idempotency_requests|request_hash|docrelay_app|UPDATE",
        "idempotency_requests|resource_id|docrelay_app|UPDATE",
        "idempotency_requests|status_code|docrelay_app|UPDATE",
        "jobs|attempt_fence|docrelay_app|UPDATE",
        "jobs|last_error_code|docrelay_app|UPDATE",
        "jobs|status|docrelay_app|UPDATE",
        "jobs|version|docrelay_app|UPDATE",
        "outbox_messages|available_at|docrelay_app|UPDATE",
        "outbox_messages|published_at|docrelay_app|UPDATE",
        "outbox_messages|status|docrelay_app|UPDATE",
        // ADR-016 Amendment A1 (U01): metadata only, never payload, correlation, error, attempt or time columns.
        "inbox_messages|consumer|docrelay_scheduler|SELECT",
        "inbox_messages|message_id|docrelay_scheduler|SELECT",
        "inbox_messages|workspace_id|docrelay_scheduler|SELECT",
        "jobs|id|docrelay_scheduler|SELECT",
        "jobs|idempotency_key|docrelay_scheduler|SELECT",
        "jobs|job_type|docrelay_scheduler|SELECT",
        "jobs|status|docrelay_scheduler|SELECT",
        "jobs|workspace_id|docrelay_scheduler|SELECT",
        "outbox_messages|event_type|docrelay_scheduler|SELECT",
        "outbox_messages|id|docrelay_scheduler|SELECT",
        "outbox_messages|status|docrelay_scheduler|SELECT",
        "outbox_messages|workspace_id|docrelay_scheduler|SELECT",
    };

    /// <summary>ADR-016 §6.5 as amended by Amendment A1: the scheduler's exact column SELECT grants on the catch-up tables.</summary>
    public static IReadOnlyDictionary<string, string[]> SchedulerCatchUpColumnGrants { get; } = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["inbox_messages"] = ["consumer", "message_id", "workspace_id"],
        ["jobs"] = ["id", "idempotency_key", "job_type", "status", "workspace_id"],
        ["outbox_messages"] = ["event_type", "id", "status", "workspace_id"],
    };

    /// <summary>The dispatch queue's exact column privileges per role (ADR-016 §6), by privilege.</summary>
    public static IReadOnlyDictionary<string, string[]> SchedulerQueueColumnGrants { get; } = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["SELECT"] = ["attempt_count", "available_at", "id", "job_id", "lane", "lease_token", "lease_until", "max_attempts", "status", "workspace_hint_id"],
        ["UPDATE"] = ["attempt_count", "available_at", "lease_token", "lease_until", "status"],
    };

    public static IReadOnlyDictionary<string, string[]> RuntimeQueueColumnGrants { get; } = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["INSERT"] = ["available_at", "id", "job_id", "lane", "max_attempts", "workspace_hint_id"],
    };
}
