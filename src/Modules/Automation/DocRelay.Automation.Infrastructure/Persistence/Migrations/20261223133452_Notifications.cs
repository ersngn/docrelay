using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Automation.Infrastructure.Persistence.Migrations;

/// <summary>
/// N01 (design §4.3): <c>automation.notifications</c>, one row per message with its encrypted, short-lived payload, and
/// <c>automation.delivery_attempts</c>, one row per planned provider call, modelled by EF Core (keys, CHECKs, the partial unique index that refuses a second
/// possible acceptance). Security is explicit, reviewed SQL in frozen scripts pinned by SHA-256 below: ENABLE + FORCE RLS with the canonical PUBLIC
/// <c>tenant_scope</c> policy; the runtime grants (SELECT, column-level INSERT without the times the database sets, UPDATE of the delivery state only; no DELETE,
/// no TRUNCATE; no other role holds anything); the registry and composite foreign keys <c>ON DELETE RESTRICT</c>. <c>collection_id</c> has no foreign key until K01
/// creates that table. The <c>automation</c> schema already exists (InitialSchema). Down drops both tables with their policies, grants and keys; it is for development
/// only.
/// </summary>
public partial class Notifications : Migration
{
    private const string Id = "20261223133452_Notifications";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(Notifications).Assembly, $"Automation/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.CreateTable(
            name: "delivery_attempts",
            schema: "automation",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                notification_id = table.Column<Guid>(type: "uuid", nullable: false),
                attempt_no = table.Column<int>(type: "integer", nullable: false),
                provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                provider_message_id = table.Column<string>(type: "character varying(180)", maxLength: 180, nullable: true),
                status = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                error_code = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_delivery_attempts", x => x.id);
                table.UniqueConstraint("uq_automation_delivery_attempts_attempt", x => new { x.workspace_id, x.notification_id, x.attempt_no });
                table.UniqueConstraint("uq_automation_delivery_attempts_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_delivery_attempts_attempt_no", "attempt_no BETWEEN 1 AND 20");
                table.CheckConstraint("ck_delivery_attempts_error_code", "error_code IS NULL OR (error_code COLLATE \"C\") ~ '^[a-z0-9_]{1,80}$'");
                table.CheckConstraint("ck_delivery_attempts_failed_code", "status <> 'failed' OR error_code IS NOT NULL");
                table.CheckConstraint("ck_delivery_attempts_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
                table.CheckConstraint("ck_delivery_attempts_open", "(status = 'sending') = (finished_at IS NULL)");
                table.CheckConstraint("ck_delivery_attempts_status", "status IN ('queued', 'sending', 'sent', 'delivered', 'bounced', 'failed', 'suppressed', 'cancelled')");
            });

        migrationBuilder.CreateTable(
            name: "notifications",
            schema: "automation",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                collection_id = table.Column<Guid>(type: "uuid", nullable: true),
                kind = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                delivery_address = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                locale = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                status = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                dedup_key = table.Column<string>(type: "character varying(180)", maxLength: 180, nullable: false),
                protected_payload = table.Column<byte[]>(type: "bytea", nullable: true),
                payload_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_error_code = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_notifications", x => x.id);
                table.UniqueConstraint("uq_automation_notifications_dedup_key", x => new { x.workspace_id, x.dedup_key });
                table.UniqueConstraint("uq_automation_notifications_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_notifications_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
                table.CheckConstraint("ck_notifications_kind", "kind IN ('invitation', 'reminder', 'correction', 'completion', 'team_invite')");
                table.CheckConstraint("ck_notifications_last_error_code", "last_error_code IS NULL OR (last_error_code COLLATE \"C\") ~ '^[a-z0-9_]{1,80}$'");
                table.CheckConstraint("ck_notifications_locale", "locale IN ('tr', 'en')");
                table.CheckConstraint("ck_notifications_payload_erased", "(status IN ('queued', 'sending')) = (protected_payload IS NOT NULL)");
                table.CheckConstraint("ck_notifications_payload_expires", "protected_payload IS NULL OR payload_expires_at IS NOT NULL");
                table.CheckConstraint("ck_notifications_reason", "status NOT IN ('failed', 'bounced') OR last_error_code IS NOT NULL");
                table.CheckConstraint("ck_notifications_sent", "status NOT IN ('sent', 'delivered') OR (sent_at IS NOT NULL AND last_error_code IS NULL)");
                table.CheckConstraint("ck_notifications_status", "status IN ('queued', 'sending', 'sent', 'delivered', 'bounced', 'failed', 'suppressed', 'cancelled')");
            });

        migrationBuilder.CreateIndex(
            name: "uq_delivery_attempts_possible_acceptance",
            schema: "automation",
            table: "delivery_attempts",
            columns: new[] { "workspace_id", "notification_id" },
            unique: true,
            filter: "status <> 'failed' OR error_code = 'outcome_unknown'");

        migrationBuilder.CreateIndex(
            name: "ix_automation_notifications_1",
            schema: "automation",
            table: "notifications",
            columns: new[] { "workspace_id", "status", "created_at" });

        migrationBuilder.Sql(Script("010_row_level_security.up.sql", "e6805dc889c30b39c7faa93aac92b1f1f7faa998ac4fe105e9b339807f2de8a3"));
        migrationBuilder.Sql(Script("011_grants.up.sql", "e513f239c001136bf40e4cc91a59163636bbca7d83269bc87acd5eac240c6e06"));
        migrationBuilder.Sql(Script("012_foreign_keys.up.sql", "4bc3cb987ab29d92a0732e3759061793b7b0ad1de29b02d5854637d0726c5160"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropTable(
            name: "delivery_attempts",
            schema: "automation");

        migrationBuilder.DropTable(
            name: "notifications",
            schema: "automation");
    }
}
