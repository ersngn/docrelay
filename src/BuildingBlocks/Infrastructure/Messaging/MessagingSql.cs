using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.BuildingBlocks.Infrastructure.Messaging;

/// <summary>
/// Reviewed SQL for the <c>messaging</c> schema security (ADR-016). Migrations and the catalog-invariant
/// canonical fixtures use the same text, so the catalog comparison is exact.
/// </summary>
public static class MessagingSql
{
    public const string Schema = MessagingDbContext.SchemaName;
    public const string DispatchQueue = "dispatch_queue";

    /// <summary>The tenant tables of the schema (ADR-013 conventions + registry FK ON DELETE RESTRICT).</summary>
    public static IReadOnlyList<string> TenantTables { get; } = ["outbox_messages", "inbox_messages", "jobs", "idempotency_requests"];

    /// <summary>Runtime privileges per tenant table: least privilege; no DELETE (retention is D-05).</summary>
    public static IReadOnlyDictionary<string, string> RuntimeGrants { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["outbox_messages"] = "GRANT SELECT, INSERT, UPDATE (status, published_at, available_at) ON TABLE \"messaging\".\"outbox_messages\" TO \"docrelay_app\";",
        ["inbox_messages"] = "GRANT SELECT, INSERT ON TABLE \"messaging\".\"inbox_messages\" TO \"docrelay_app\";",
        ["jobs"] = "GRANT SELECT, INSERT, UPDATE (status, attempt_fence, last_error_code, version) ON TABLE \"messaging\".\"jobs\" TO \"docrelay_app\";",
        ["idempotency_requests"] = "GRANT SELECT, INSERT, UPDATE (request_hash, resource_id, status_code, expires_at, created_at) ON TABLE \"messaging\".\"idempotency_requests\" TO \"docrelay_app\";",
    };

    /// <summary>ADR-016 §2: the global pointer table, its CHECKs, both FKs (ON DELETE RESTRICT) and claim indexes.</summary>
    public static string CreateDispatchQueue(string schema = Schema)
    {
        var s = TenantSql.Identifier(schema);
        return $"""
            CREATE TABLE {s}."dispatch_queue" (
              "id" uuid NOT NULL,
              "workspace_hint_id" uuid NOT NULL,
              "job_id" uuid NOT NULL,
              "status" varchar(48) NOT NULL DEFAULT 'queued',
              "available_at" timestamptz NOT NULL DEFAULT now(),
              "lease_until" timestamptz,
              "lease_token" uuid,
              "attempt_count" integer NOT NULL DEFAULT 0,
              "max_attempts" integer NOT NULL DEFAULT 8,
              "created_at" timestamptz NOT NULL DEFAULT now(),
              CONSTRAINT "pk_dispatch_queue" PRIMARY KEY ("id"),
              CONSTRAINT "uq_dispatch_queue_pointer" UNIQUE ("workspace_hint_id", "job_id"),
              CONSTRAINT "ck_dispatch_queue_id_uuidv7" CHECK (COALESCE(uuid_extract_version("id"), 0) = 7),
              CONSTRAINT "ck_dispatch_queue_status" CHECK ("status" IN ('queued', 'running', 'succeeded', 'dead', 'cancelled')),
              CONSTRAINT "ck_dispatch_queue_attempts" CHECK ("attempt_count" >= 0 AND "max_attempts" BETWEEN 1 AND 20),
              CONSTRAINT "ck_dispatch_queue_running_lease" CHECK ("status" <> 'running' OR ("lease_token" IS NOT NULL AND "lease_until" IS NOT NULL)),
              CONSTRAINT "ck_dispatch_queue_lease_only_running" CHECK ("status" = 'running' OR ("lease_token" IS NULL AND "lease_until" IS NULL)),
              CONSTRAINT "ck_dispatch_queue_queued_attempt_left" CHECK ("status" <> 'queued' OR "attempt_count" < "max_attempts"),
              CONSTRAINT "fk_dispatch_queue_job" FOREIGN KEY ("workspace_hint_id", "job_id") REFERENCES {s}."jobs" ("workspace_id", "id") ON DELETE RESTRICT,
              CONSTRAINT "fk_dispatch_queue_workspace" FOREIGN KEY ("workspace_hint_id") REFERENCES "workspace"."workspaces" ("id") ON DELETE RESTRICT
            );
            CREATE INDEX "ix_dispatch_queue_queued" ON {s}."dispatch_queue" ("available_at", "id") WHERE "status" = 'queued';
            CREATE INDEX "ix_dispatch_queue_running" ON {s}."dispatch_queue" ("lease_until", "id") WHERE "status" = 'running';
            """;
    }

    /// <summary>ADR-016 §3: ENABLE + FORCE RLS and exactly three single-role policies (no TO PUBLIC).</summary>
    public static string DispatchQueuePolicies(string schema = Schema)
    {
        var t = $"{TenantSql.Identifier(schema)}.\"dispatch_queue\"";
        return $"""
            ALTER TABLE {t} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {t} FORCE ROW LEVEL SECURITY;
            CREATE POLICY "dispatch_enqueue" ON {t} AS PERMISSIVE FOR INSERT TO "docrelay_app"
              WITH CHECK ("workspace_hint_id" = {TenantSql.CurrentWorkspaceExpression} AND "status" = 'queued'
                          AND "lease_token" IS NULL AND "lease_until" IS NULL AND "attempt_count" = 0);
            CREATE POLICY "dispatch_scheduler_select" ON {t} AS PERMISSIVE FOR SELECT TO "docrelay_scheduler"
              USING ("status" IN ('queued', 'running', 'succeeded', 'dead', 'cancelled'));
            CREATE POLICY "dispatch_scheduler_update" ON {t} AS PERMISSIVE FOR UPDATE TO "docrelay_scheduler"
              USING ("status" IN ('queued', 'running'))
              WITH CHECK ("status" IN ('queued', 'running', 'succeeded', 'dead', 'cancelled') AND "attempt_count" <= "max_attempts");
            """;
    }

    /// <summary>ADR-016 §3: exact column grants; nothing at table level.</summary>
    public static string DispatchQueueGrants(string schema = Schema)
    {
        var s = TenantSql.Identifier(schema);
        var t = $"{s}.\"dispatch_queue\"";
        return $"""
            GRANT USAGE ON SCHEMA {s} TO "docrelay_scheduler";
            GRANT INSERT ("id", "workspace_hint_id", "job_id", "available_at", "max_attempts") ON TABLE {t} TO "docrelay_app";
            GRANT SELECT ("id", "workspace_hint_id", "job_id", "status", "available_at", "lease_until", "lease_token", "attempt_count", "max_attempts") ON TABLE {t} TO "docrelay_scheduler";
            GRANT UPDATE ("status", "available_at", "lease_until", "lease_token", "attempt_count") ON TABLE {t} TO "docrelay_scheduler";
            """;
    }

    /// <summary>Expected scheduler column privileges (catalog invariant, ADR-016 §6.3/§6.5).</summary>
    public static IReadOnlyDictionary<string, string[]> SchedulerColumnGrants { get; } = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["SELECT"] = ["attempt_count", "available_at", "id", "job_id", "lease_token", "lease_until", "max_attempts", "status", "workspace_hint_id"],
        ["UPDATE"] = ["attempt_count", "available_at", "lease_token", "lease_until", "status"],
    };

    /// <summary>Expected runtime column privileges on the queue.</summary>
    public static IReadOnlyDictionary<string, string[]> RuntimeQueueColumnGrants { get; } = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["INSERT"] = ["available_at", "id", "job_id", "max_attempts", "workspace_hint_id"],
    };
}
