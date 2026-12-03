using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// I01-T01 (ADR-015 Amendments A1–A4): global accounts, the verification-token row and the outbound queue, modelled by
/// EF Core, plus the reviewed PostgreSQL security DDL as frozen scripts of this migration (embedded resources, each pinned
/// by SHA-256 below): the activation guard trigger, the outbound RLS policies, schema access and the exact column grants.
/// The scripts belong to this migration only; a later change is a new migration with new scripts.
/// </summary>
public partial class IdentityAccounts : Migration
{
    private const string Id = "20261202201055_IdentityAccounts";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(IdentityAccounts).Assembly, $"Identity/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.EnsureSchema(
            name: "identity");

        migrationBuilder.CreateTable(
            name: "users",
            schema: "identity",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                display_name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                locale = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                time_zone = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                normalized_user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                normalized_email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                email_confirmed = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                password_hash = table.Column<string>(type: "text", nullable: true),
                security_stamp = table.Column<string>(type: "text", nullable: true),
                concurrency_stamp = table.Column<string>(type: "text", nullable: true),
                phone_number = table.Column<string>(type: "text", nullable: true),
                phone_number_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                two_factor_enabled = table.Column<bool>(type: "boolean", nullable: false),
                lockout_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                lockout_enabled = table.Column<bool>(type: "boolean", nullable: false),
                access_failed_count = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_users", x => x.id);
                table.CheckConstraint("ck_users_activation_state", "(\"email_confirmed\" AND \"password_hash\" IS NOT NULL AND \"password_hash\" <> '' AND \"display_name\" IS NOT NULL AND btrim(\"display_name\") <> '') OR (NOT \"email_confirmed\" AND \"password_hash\" IS NULL AND \"display_name\" IS NULL)");
            });

        migrationBuilder.CreateTable(
            name: "outbound_messages",
            schema: "identity",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                kind = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                recipient_email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                locale = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                payload = table.Column<byte[]>(type: "bytea", nullable: false),
                key_version = table.Column<int>(type: "integer", nullable: false),
                status = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false, defaultValue: "queued"),
                attempt_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                max_attempts = table.Column<int>(type: "integer", nullable: false),
                available_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                lease_token = table.Column<Guid>(type: "uuid", nullable: true),
                last_error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_outbound_messages", x => x.id);
                table.CheckConstraint("ck_outbound_messages_attempts", "\"attempt_count\" >= 0 AND \"max_attempts\" > 0 AND \"attempt_count\" <= \"max_attempts\"");
                table.CheckConstraint("ck_outbound_messages_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
                table.CheckConstraint("ck_outbound_messages_kind", "\"kind\" IN ('email_verification', 'password_reset', 'email_change')");
                table.CheckConstraint("ck_outbound_messages_queued_attempt_left", "\"status\" <> 'queued' OR \"attempt_count\" < \"max_attempts\"");
                table.CheckConstraint("ck_outbound_messages_sending_lease", "\"status\" <> 'sending' OR (\"lease_token\" IS NOT NULL AND \"lease_until\" IS NOT NULL)");
                table.CheckConstraint("ck_outbound_messages_status", "\"status\" IN ('queued', 'sending', 'sent', 'dead')");
                table.ForeignKey(
                    name: "fk_outbound_messages_users",
                    column: x => x.user_id,
                    principalSchema: "identity",
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "user_tokens",
            schema: "identity",
            columns: table => new
            {
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                login_provider = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                value = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_user_tokens", x => new { x.user_id, x.login_provider, x.name });
                table.ForeignKey(
                    name: "fk_user_tokens_users",
                    column: x => x.user_id,
                    principalSchema: "identity",
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ix_outbound_messages_queued",
            schema: "identity",
            table: "outbound_messages",
            columns: new[] { "available_at", "id" },
            filter: "\"status\" = 'queued'");

        migrationBuilder.CreateIndex(
            name: "ix_outbound_messages_sending",
            schema: "identity",
            table: "outbound_messages",
            columns: new[] { "lease_until", "id" },
            filter: "\"status\" = 'sending'");

        migrationBuilder.CreateIndex(
            name: "ux_users_normalized_email",
            schema: "identity",
            table: "users",
            column: "normalized_email",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ux_users_normalized_user_name",
            schema: "identity",
            table: "users",
            column: "normalized_user_name",
            unique: true);

        migrationBuilder.Sql(Script("010_activation_guard.up.sql", "8c41f5c61288b665b6801c566551ae2a52e07d9385afe2d2f39e27461e11e8b2"));
        migrationBuilder.Sql(Script("020_outbound_policies.up.sql", "8fa6f50e7f98a98713ab357ebcda354c944c3e7419f8952d130294f59c2e1e3a"));
        migrationBuilder.Sql(Script("030_schema_access.up.sql", "c61c6f720eb3164f1915f0546ca3b763f187c26bde5404467cf6b082c198dd54"));
        migrationBuilder.Sql(Script("040_grants.up.sql", "36685bfaa5873fb33c8e9d82f360e929bd498733539700859bcf52b576c2d2be"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        // Development rollback only (drops data); production never runs Down migrations.
        migrationBuilder.DropTable(
            name: "outbound_messages",
            schema: "identity");

        migrationBuilder.Sql(Script("030_schema_access.down.sql", "18554fb23ef743b7b5ea591252a7d24b808bebfa36648c4c80cc2b1aea9f61f2"));

        migrationBuilder.DropTable(
            name: "user_tokens",
            schema: "identity");

        migrationBuilder.DropTable(
            name: "users",
            schema: "identity");

        migrationBuilder.Sql(Script("010_activation_guard.down.sql", "60e24374cf375dca33c99f2395b86ee3579891f44863a7e129c006870e98a8ff"));
    }
}
