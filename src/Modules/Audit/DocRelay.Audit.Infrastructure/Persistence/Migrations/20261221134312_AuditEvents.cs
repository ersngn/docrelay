using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Audit.Infrastructure.Persistence.Migrations;

/// <summary>
/// U01 (design §5.1): <c>audit.audit_events</c>, one row per source event (<c>UNIQUE (workspace_id, source_event_id)</c>),
/// identifiers and allow-listed codes only, modelled by EF Core. Security is explicit, reviewed SQL in frozen scripts pinned by
/// SHA-256 below: ENABLE + FORCE RLS with the canonical PUBLIC <c>tenant_scope</c> policy; the append-only runtime grant
/// (<c>SELECT</c> and a column-level <c>INSERT</c> without <c>created_at</c>; no UPDATE, DELETE or TRUNCATE); the defence-in-depth
/// guard triggers; the registry foreign key <c>ON DELETE RESTRICT</c>. The <c>audit</c> schema already exists (InitialSchema).
/// Down drops the table, which removes its policy, grants, triggers and keys, then the guard function.
/// </summary>
public partial class AuditEvents : Migration
{
    private const string Id = "20261221134312_AuditEvents";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(AuditEvents).Assembly, $"Audit/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.CreateTable(
            name: "audit_events",
            schema: "audit",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                source_event_id = table.Column<Guid>(type: "uuid", nullable: false),
                actor_type = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                action_code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                resource_type = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                resource_id = table.Column<Guid>(type: "uuid", nullable: true),
                outcome = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                reason_code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                correlation_id = table.Column<Guid>(type: "uuid", nullable: false),
                occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_audit_events", x => x.id);
                table.UniqueConstraint("uq_audit_audit_events_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_audit_events_action_code", "(action_code COLLATE \"C\") ~ '^[a-z][a-z0-9_]*(\\.[a-z][a-z0-9_]*)+$'");
                table.CheckConstraint("ck_audit_events_actor_type", "actor_type IN ('user', 'recipient', 'system', 'platform_admin')");
                table.CheckConstraint("ck_audit_events_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
                table.CheckConstraint("ck_audit_events_outcome", "outcome IN ('success', 'denied', 'failure')");
                table.CheckConstraint("ck_audit_events_reason_code", "reason_code IS NULL OR (outcome <> 'success' AND (reason_code COLLATE \"C\") ~ '^[a-z][a-z0-9_.]*$')");
                table.CheckConstraint("ck_audit_events_resource_type", "(resource_type COLLATE \"C\") ~ '^[a-z][a-z0-9_-]*$'");
            });

        migrationBuilder.CreateIndex(
            name: "ix_audit_audit_events_1",
            schema: "audit",
            table: "audit_events",
            columns: new[] { "workspace_id", "occurred_at", "id" },
            descending: new[] { false, true, true });

        migrationBuilder.CreateIndex(
            name: "ix_audit_audit_events_2",
            schema: "audit",
            table: "audit_events",
            columns: new[] { "workspace_id", "resource_id", "occurred_at", "id" },
            descending: new[] { false, false, true, true });

        migrationBuilder.CreateIndex(
            name: "uq_audit_audit_events_source_event",
            schema: "audit",
            table: "audit_events",
            columns: new[] { "workspace_id", "source_event_id" },
            unique: true);

        migrationBuilder.Sql(Script("010_row_level_security.up.sql", "1780f8857d32dc4284a8ad04986b5cdd4c2b1662be4ff2e6d9a82fa5e33af08f"));
        migrationBuilder.Sql(Script("011_grants.up.sql", "6e9bb3387450f0795c5498e0d0f38289129484558ac489a2568b7638ad33ab5d"));
        migrationBuilder.Sql(Script("012_append_only_guard.up.sql", "5bcfc24cabdcd25c6cd3255860f50117986f7af1b950e81861d7622c8bb92a8e"));
        migrationBuilder.Sql(Script("013_foreign_keys.up.sql", "f3f7df47d81201eccea856658a74ba1085938ce9f76c19a2a5f6b74a26079f77"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropTable(
            name: "audit_events",
            schema: "audit");
        migrationBuilder.Sql(Script("090_drop_append_only_guard.down.sql", "f3139aa4084c4a4738a80253b178a61d86f5576b8b82ceb1a5d14a8ecc221c0e"));
    }
}
