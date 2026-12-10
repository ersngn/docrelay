using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Workspaces.Infrastructure.Persistence.Migrations;

/// <summary>
/// W01 (ADR-015 §3/§5, Amendment A9): <c>workspace.memberships</c> and <c>workspace.settings</c> (tenant rows) and the
/// control-plane reservation table <c>workspace.creation_requests</c>, modelled by EF Core. Security is explicit, reviewed
/// SQL in frozen scripts pinned by SHA-256 below:
/// <list type="bullet">
/// <item>RLS: <c>tenant_scope TO docrelay_app</c> on memberships, <c>membership_self</c> and the registry's
/// <c>workspace_member_directory</c> for <c>docrelay_control</c>, the ADR-013 <c>tenant_scope</c> on settings, and the three
/// user-scoped reservation policies;</item>
/// <item>grants: schema USAGE for <c>docrelay_control</c>, the column-level registry INSERT for <c>docrelay_app</c> (A9 R6),
/// and exactly the ADR-015 §3 column privileges; no DELETE anywhere;</item>
/// <item>foreign keys: the registry (ON DELETE RESTRICT) and <c>identity.users</c>.</item>
/// </list>
/// No rows are seeded. Down drops the three tables (with their policies and grants) and restores W00's registry access.
/// </summary>
public partial class WorkspaceOnboarding : Migration
{
    private const string Id = "20261209170844_WorkspaceOnboarding";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(WorkspaceOnboarding).Assembly, $"Workspaces/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.CreateTable(
            name: "creation_requests",
            schema: "workspace",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                idempotency_key = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                request_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                created_workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValueSql: "'pending'"),
                status_code = table.Column<short>(type: "smallint", nullable: true),
                lease_token = table.Column<Guid>(type: "uuid", nullable: true),
                lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_creation_requests", x => x.id);
                table.UniqueConstraint("uq_creation_requests_created_workspace_id", x => x.created_workspace_id);
                table.UniqueConstraint("uq_creation_requests_user_key", x => new { x.user_id, x.idempotency_key });
                table.CheckConstraint("ck_creation_requests_completed", "status <> 'completed' OR (status_code = 201 AND completed_at IS NOT NULL)");
                table.CheckConstraint("ck_creation_requests_created_workspace_id_uuidv7", "COALESCE(uuid_extract_version(created_workspace_id), 0) = 7");
                table.CheckConstraint("ck_creation_requests_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
                table.CheckConstraint("ck_creation_requests_idempotency_key", "char_length(idempotency_key) BETWEEN 16 AND 120");
                table.CheckConstraint("ck_creation_requests_lease", "status <> 'pending' OR (lease_token IS NOT NULL AND lease_until IS NOT NULL)");
                table.CheckConstraint("ck_creation_requests_request_hash", "octet_length(request_hash) = 32");
                table.CheckConstraint("ck_creation_requests_status", "status IN ('pending', 'completed', 'failed')");
            });

        migrationBuilder.CreateTable(
            name: "memberships",
            schema: "workspace",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                role = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                status = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false, defaultValueSql: "'active'"),
                can_download = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_memberships", x => x.id);
                table.UniqueConstraint("uq_memberships_workspace_id", x => new { x.workspace_id, x.id });
                table.UniqueConstraint("uq_memberships_workspace_user", x => new { x.workspace_id, x.user_id });
                table.CheckConstraint("ck_memberships_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'::uuid");
                table.CheckConstraint("ck_memberships_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
                table.CheckConstraint("ck_memberships_role", "role IN ('owner', 'admin', 'member', 'viewer')");
                table.CheckConstraint("ck_memberships_status", "status IN ('active', 'suspended', 'removed')");
                table.CheckConstraint("ck_memberships_version", "version > 0");
            });

        migrationBuilder.CreateTable(
            name: "settings",
            schema: "workspace",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                default_access_policy = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false, defaultValueSql: "'link_only'"),
                owner_mfa_required = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                retention_days = table.Column<int>(type: "integer", nullable: true),
                link_ttl_hours = table.Column<int>(type: "integer", nullable: true),
                locale = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_settings", x => x.id);
                table.UniqueConstraint("uq_settings_workspace", x => x.workspace_id);
                table.UniqueConstraint("uq_settings_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_settings_default_access_policy", "default_access_policy IN ('link_only', 'email_otp')");
                table.CheckConstraint("ck_settings_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'::uuid");
                table.CheckConstraint("ck_settings_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
                table.CheckConstraint("ck_settings_link_ttl_hours", "link_ttl_hours IS NULL OR link_ttl_hours > 0");
                table.CheckConstraint("ck_settings_retention_days", "retention_days IS NULL OR retention_days > 0");
                table.CheckConstraint("ck_settings_version", "version > 0");
            });

        migrationBuilder.CreateIndex(
            name: "ix_creation_requests_user_created_at",
            schema: "workspace",
            table: "creation_requests",
            columns: new[] { "user_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_memberships_user_status",
            schema: "workspace",
            table: "memberships",
            columns: new[] { "user_id", "status" });

        migrationBuilder.CreateIndex(
            name: "ix_memberships_workspace_role_status",
            schema: "workspace",
            table: "memberships",
            columns: new[] { "workspace_id", "role", "status" });

        migrationBuilder.Sql(Script("010_row_level_security.up.sql", "f2a04b26c6d27ca91dbdc5e0d6d3f754b1295e0dfdd37d7a71c437bf5dde48e2"));
        migrationBuilder.Sql(Script("011_grants.up.sql", "923ef7b35e5aeb9074fb53e11c1663731cd473c5fc352f490ba7cffee6323a5e"));
        migrationBuilder.Sql(Script("012_foreign_keys.up.sql", "88ba2a0c33a36e2683f24acdf1a5cc2843dbb4db6552c460feb1e3bc1abede03"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("090_restore_w00_state.down.sql", "41bdcc17857753ca7405eb0eaf65ebc36b5dcc7e6c2524ece197bf11c1d15f71"));

        migrationBuilder.DropTable(
            name: "creation_requests",
            schema: "workspace");

        migrationBuilder.DropTable(
            name: "memberships",
            schema: "workspace");

        migrationBuilder.DropTable(
            name: "settings",
            schema: "workspace");
    }
}
