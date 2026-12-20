using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// I04 (ADR-015 Amendment A11; design note I04 revision 3.1 §5.2): the MFA authenticators, setups, recovery codes,
/// second-factor challenges, failure budgets and step-up grants, modelled by EF Core; the three I04 quota operations in
/// <c>ck_request_quotas_operation</c>; and, in frozen scripts pinned by SHA-256 below, the reviewed grants for
/// <c>docrelay_control</c> (010) and the monotonic guards with the precondition that no account claims MFA without an
/// authenticator (020). Additive for existing rows and sessions. The down path drops the guards, revokes the grant on
/// <c>two_factor_enabled</c> and drops the tables; restoring the old CHECK fails while I04 quota rows exist.
/// </summary>
public partial class IdentityMfa : Migration
{
    private const string Id = "20261220190642_IdentityMfa";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(IdentityMfa).Assembly, $"Identity/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.DropCheckConstraint(
            name: "ck_request_quotas_operation",
            schema: "identity",
            table: "request_quotas");

        migrationBuilder.CreateTable(
            name: "mfa_authenticators",
            schema: "identity",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                protected_secret = table.Column<byte[]>(type: "bytea", nullable: false),
                last_used_step = table.Column<long>(type: "bigint", nullable: false),
                enabled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                disabled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_mfa_authenticators", x => x.user_id);
                table.CheckConstraint("ck_mfa_authenticators_last_used_step", "\"last_used_step\" >= 0");
                table.ForeignKey(
                    name: "fk_mfa_authenticators_users",
                    column: x => x.user_id,
                    principalSchema: "identity",
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "mfa_challenges",
            schema: "identity",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                binding_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                stamp_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                remember_me = table.Column<bool>(type: "boolean", nullable: false),
                replaced_session_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()"),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                failed_attempts = table.Column<int>(type: "integer", nullable: false),
                consumed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_mfa_challenges", x => x.id);
                table.CheckConstraint("ck_mfa_challenges_binding_hash", "octet_length(\"binding_hash\") = 32");
                table.CheckConstraint("ck_mfa_challenges_failed_attempts", "\"failed_attempts\" BETWEEN 0 AND 5");
                table.CheckConstraint("ck_mfa_challenges_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
                table.CheckConstraint("ck_mfa_challenges_stamp_hash", "octet_length(\"stamp_hash\") = 32");
                table.CheckConstraint("ck_mfa_challenges_times", "\"created_at\" < \"expires_at\"");
                table.ForeignKey(
                    name: "fk_mfa_challenges_users",
                    column: x => x.user_id,
                    principalSchema: "identity",
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "mfa_failure_budgets",
            schema: "identity",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                factor = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                window_started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                failures = table.Column<int>(type: "integer", nullable: false),
                cooldown_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_mfa_failure_budgets", x => new { x.user_id, x.factor });
                table.CheckConstraint("ck_mfa_failure_budgets_factor", "\"factor\" IN ('totp', 'recovery')");
                table.CheckConstraint("ck_mfa_failure_budgets_failures", "\"failures\" BETWEEN 1 AND 20");
                table.ForeignKey(
                    name: "fk_mfa_failure_budgets_users",
                    column: x => x.user_id,
                    principalSchema: "identity",
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "mfa_recovery_codes",
            schema: "identity",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                code_hash = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()"),
                used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_mfa_recovery_codes", x => x.id);
                table.CheckConstraint("ck_mfa_recovery_codes_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
                table.CheckConstraint("ck_mfa_recovery_codes_terminal", "\"used_at\" IS NULL OR \"revoked_at\" IS NULL");
                table.ForeignKey(
                    name: "fk_mfa_recovery_codes_users",
                    column: x => x.user_id,
                    principalSchema: "identity",
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "mfa_setups",
            schema: "identity",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                session_id = table.Column<Guid>(type: "uuid", nullable: false),
                protected_secret = table.Column<byte[]>(type: "bytea", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()"),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                consumed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                superseded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_mfa_setups", x => x.id);
                table.CheckConstraint("ck_mfa_setups_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
                table.CheckConstraint("ck_mfa_setups_times", "\"created_at\" < \"expires_at\"");
                table.ForeignKey(
                    name: "fk_mfa_setups_sessions",
                    column: x => x.session_id,
                    principalSchema: "identity",
                    principalTable: "sessions",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_mfa_setups_users",
                    column: x => x.user_id,
                    principalSchema: "identity",
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "step_up_grants",
            schema: "identity",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                session_id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                action = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                resource_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()"),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                consumed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                superseded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_step_up_grants", x => x.id);
                table.CheckConstraint("ck_step_up_grants_action", "\"action\" IN ('mfa.setup', 'mfa.disable')");
                table.CheckConstraint("ck_step_up_grants_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
                table.CheckConstraint("ck_step_up_grants_resource", "\"action\" NOT IN ('mfa.setup', 'mfa.disable') OR \"resource_id\" IS NULL");
                table.CheckConstraint("ck_step_up_grants_terminal", "\"consumed_at\" IS NULL OR \"superseded_at\" IS NULL");
                table.CheckConstraint("ck_step_up_grants_times", "\"created_at\" < \"expires_at\"");
                table.ForeignKey(
                    name: "fk_step_up_grants_sessions",
                    column: x => x.session_id,
                    principalSchema: "identity",
                    principalTable: "sessions",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_step_up_grants_users",
                    column: x => x.user_id,
                    principalSchema: "identity",
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.AddCheckConstraint(
            name: "ck_request_quotas_operation",
            schema: "identity",
            table: "request_quotas",
            sql: "\"operation\" IN ('register', 'verify_email', 'resend_verification', 'sign_in', 'sign_in_account', 'sign_in_account_client', 'mfa_verify', 'step_up_session', 'mfa_confirm_session')");

        migrationBuilder.CreateIndex(
            name: "ix_mfa_recovery_codes_live_user",
            schema: "identity",
            table: "mfa_recovery_codes",
            column: "user_id",
            filter: "\"used_at\" IS NULL AND \"revoked_at\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "ux_mfa_setups_live_session",
            schema: "identity",
            table: "mfa_setups",
            column: "session_id",
            unique: true,
            filter: "\"consumed_at\" IS NULL AND \"superseded_at\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "ux_step_up_grants_live",
            schema: "identity",
            table: "step_up_grants",
            columns: new[] { "session_id", "action" },
            unique: true,
            filter: "\"resource_id\" IS NULL AND \"consumed_at\" IS NULL AND \"superseded_at\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "ux_step_up_grants_live_resource",
            schema: "identity",
            table: "step_up_grants",
            columns: new[] { "session_id", "action", "resource_id" },
            unique: true,
            filter: "\"resource_id\" IS NOT NULL AND \"consumed_at\" IS NULL AND \"superseded_at\" IS NULL");

        migrationBuilder.Sql(Script("010_grants.up.sql", "617f8033c439515ba649d0e2aec96124e4d9ad0ecdbd1caf31ae4c2cfad3d433"));
        migrationBuilder.Sql(Script("020_guards.up.sql", "410838d5dcbfc292b54ad36d2e23c751ab2eb102f11193c25fb6efb5a8f3876a"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql(Script("020_guards.down.sql", "54fb2d889aa1a40fce1b405fa2922d799b837eba8b7b061352d99aa742ee856e"));
        migrationBuilder.Sql(Script("010_grants.down.sql", "73156666159a7004022fee6b86b06a1178871b2e2b4d0e83d112729ad5018bb3"));
        migrationBuilder.DropTable(
            name: "mfa_authenticators",
            schema: "identity");

        migrationBuilder.DropTable(
            name: "mfa_challenges",
            schema: "identity");

        migrationBuilder.DropTable(
            name: "mfa_failure_budgets",
            schema: "identity");

        migrationBuilder.DropTable(
            name: "mfa_recovery_codes",
            schema: "identity");

        migrationBuilder.DropTable(
            name: "mfa_setups",
            schema: "identity");

        migrationBuilder.DropTable(
            name: "step_up_grants",
            schema: "identity");

        migrationBuilder.DropCheckConstraint(
            name: "ck_request_quotas_operation",
            schema: "identity",
            table: "request_quotas");

        migrationBuilder.AddCheckConstraint(
            name: "ck_request_quotas_operation",
            schema: "identity",
            table: "request_quotas",
            sql: "\"operation\" IN ('register', 'verify_email', 'resend_verification', 'sign_in', 'sign_in_account', 'sign_in_account_client')");
    }
}
