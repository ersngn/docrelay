using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DocRelay.BuildingBlocks.Infrastructure.Messaging.Migrations;

/// <summary>
/// F04: the technical <c>messaging</c> schema (Database Design §08 + ADR-016 §2a <c>attempt_fence</c>): tenant
/// outbox, inbox, jobs and idempotency requests, plus the global <c>dispatch_queue</c> (ADR-016).
/// </summary>
public partial class MessagingSchema : Migration
{
    private const string Id = "20261129190027_MessagingSchema";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(MessagingSchema).Assembly, $"Messaging/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        // Schema closed to PUBLIC; USAGE for the runtime role only (ADR-013 §2).
        migrationBuilder.Sql(Script("010_module_schema.up.sql", "e313a68dd2e0bbba001acae2f73b348537f1dc8451ffdbc3bea264c1be73ed16"));

        migrationBuilder.CreateTable(
            name: "idempotency_requests",
            schema: "messaging",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                actor_scope_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                operation = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                idempotency_key = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                request_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                resource_id = table.Column<Guid>(type: "uuid", nullable: true),
                status_code = table.Column<int>(type: "integer", nullable: true),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_idempotency_requests", x => x.id);
                table.UniqueConstraint("uq_idempotency_requests_key", x => new { x.workspace_id, x.actor_scope_hash, x.operation, x.idempotency_key });
                table.UniqueConstraint("uq_idempotency_requests_workspace_id", x => new { x.workspace_id, x.id });
            });

        migrationBuilder.CreateTable(
            name: "inbox_messages",
            schema: "messaging",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                consumer = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                message_id = table.Column<Guid>(type: "uuid", nullable: false),
                processed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_inbox_messages", x => x.id);
                table.UniqueConstraint("uq_inbox_messages_consumer_message", x => new { x.workspace_id, x.consumer, x.message_id });
                table.UniqueConstraint("uq_inbox_messages_workspace_id", x => new { x.workspace_id, x.id });
            });

        migrationBuilder.CreateTable(
            name: "jobs",
            schema: "messaging",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                job_type = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                resource_id = table.Column<Guid>(type: "uuid", nullable: false),
                idempotency_key = table.Column<string>(type: "character varying(180)", maxLength: 180, nullable: false),
                payload = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                status = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false, defaultValueSql: "'queued'"),
                last_error_code = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                attempt_fence = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_jobs", x => x.id);
                table.UniqueConstraint("uq_jobs_idempotency_key", x => new { x.workspace_id, x.idempotency_key });
                table.UniqueConstraint("uq_jobs_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_jobs_attempt_fence", "attempt_fence >= 0");
                table.CheckConstraint("ck_jobs_status", "status IN ('queued', 'running', 'succeeded', 'failed', 'dead', 'cancelled')");
                table.CheckConstraint("ck_jobs_version", "version > 0");
            });

        migrationBuilder.CreateTable(
            name: "outbox_messages",
            schema: "messaging",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                event_type = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                schema_version = table.Column<short>(type: "smallint", nullable: false, defaultValue: (short)1),
                aggregate_id = table.Column<Guid>(type: "uuid", nullable: false),
                aggregate_version = table.Column<long>(type: "bigint", nullable: false),
                correlation_id = table.Column<Guid>(type: "uuid", nullable: false),
                payload = table.Column<string>(type: "jsonb", nullable: false),
                status = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false, defaultValueSql: "'pending'"),
                available_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_outbox_messages", x => x.id);
                table.UniqueConstraint("uq_outbox_messages_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_outbox_messages_status", "status IN ('pending', 'processing', 'published', 'dead')");
            });

        migrationBuilder.CreateIndex(
            name: "ix_idempotency_requests_expiry",
            schema: "messaging",
            table: "idempotency_requests",
            columns: new[] { "workspace_id", "expires_at" });

        migrationBuilder.CreateIndex(
            name: "ix_jobs_workspace_status",
            schema: "messaging",
            table: "jobs",
            columns: new[] { "workspace_id", "status", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_outbox_messages_workspace_status",
            schema: "messaging",
            table: "outbox_messages",
            columns: new[] { "workspace_id", "status", "available_at", "id" });

        // ADR-013 / ADR-016: tenant RLS (TO PUBLIC tenant_scope), least-privilege column grants, and the registry FK
        // ON DELETE RESTRICT, on every tenant table.
        migrationBuilder.Sql(Script("020_outbox_messages_row_level_security.up.sql", "46a7288b07b7096628ca69146bdc9875e1314982e350025a269da2d8ef365d73"));
        migrationBuilder.Sql(Script("021_outbox_messages_runtime_grants.up.sql", "ec6e99c948fac007e15fa18f87ab5d68aff49b0edd52be8b179bac4de081c744"));
        migrationBuilder.Sql(Script("022_outbox_messages_registry_foreign_key.up.sql", "b86ad473c37cfad52d0544f695a28a7b8e7a91a8e36081fdc7b0d55954cb1b41"));
        migrationBuilder.Sql(Script("030_inbox_messages_row_level_security.up.sql", "b8ecce077dd885455cbff5670c85c0766d10567d9db191d4658835514bf6cd85"));
        migrationBuilder.Sql(Script("031_inbox_messages_runtime_grants.up.sql", "c44a825b220dc45c1a79cd3388328e156cd6399744bd3675b8f7961426ca8e7d"));
        migrationBuilder.Sql(Script("032_inbox_messages_registry_foreign_key.up.sql", "244e15e2666a9bdab152541508c3ccbe93dabbcc34e8036cc9da436bcede7a66"));
        migrationBuilder.Sql(Script("040_jobs_row_level_security.up.sql", "7105f7de1bc7ea0f5e998a175ebe827abf3baef1761a92861a528c4f4f6d7831"));
        migrationBuilder.Sql(Script("041_jobs_runtime_grants.up.sql", "d95ae0c26832dafb7fb293cdd6fa816dc7013daa026d3282f65c5b8c7f8084a0"));
        migrationBuilder.Sql(Script("042_jobs_registry_foreign_key.up.sql", "dd8aaf7f55c87c17e856aabe98bf744dd790312f3555bfc87b3f9c3e8a1545d3"));
        migrationBuilder.Sql(Script("050_idempotency_requests_row_level_security.up.sql", "9e07d5ea906a7a2dbe993e3790e859293c53908cf32f5792a6a54bf92331887a"));
        migrationBuilder.Sql(Script("051_idempotency_requests_runtime_grants.up.sql", "6ec576fd708594a728d27ce50ffd7605fa8d04687f02ebb7043b22d63098cfd0"));
        migrationBuilder.Sql(Script("052_idempotency_requests_registry_foreign_key.up.sql", "89fdd580f9524773c1fc6a4e68bb3dd11091aa437bab122d1993b075912c3642"));

        // ADR-016: the global, metadata-only dispatch queue with its composite job binding FK, single-role
        // policies (no TO PUBLIC) and exact column grants for docrelay_app (enqueue) and docrelay_scheduler.
        migrationBuilder.Sql(Script("060_dispatch_queue.up.sql", "6d3da0afdf60540f61876bf80f4612c13256db14138b773790db64eee6401a9b"));
        migrationBuilder.Sql(Script("061_dispatch_queue_policies.up.sql", "878a9adf690d2e4a4cae1c3e45fd7dea18aa9b81701ca392d93e4d554e110412"));
        migrationBuilder.Sql(Script("062_dispatch_queue_grants.up.sql", "56b56b191788879c1eea062f801551340755bc3655a4779e102dc495c9eb01e2"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql("DROP TABLE \"messaging\".\"dispatch_queue\";");
        migrationBuilder.DropTable(
            name: "idempotency_requests",
            schema: "messaging");

        migrationBuilder.DropTable(
            name: "inbox_messages",
            schema: "messaging");

        migrationBuilder.DropTable(
            name: "jobs",
            schema: "messaging");

        migrationBuilder.DropTable(
            name: "outbox_messages",
            schema: "messaging");

        migrationBuilder.Sql("REVOKE USAGE ON SCHEMA \"messaging\" FROM \"docrelay_scheduler\";");
        migrationBuilder.Sql(Script("010_module_schema.down.sql", "95194968b862e8268f2b25a75b7db7aaf761ec882e92dd1ef8916b470a428f4d"));
    }
}
