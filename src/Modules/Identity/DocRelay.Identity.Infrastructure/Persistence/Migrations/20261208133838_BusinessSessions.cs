using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// I02 (ADR-015 Amendment A8): <c>identity.sessions</c>, the durable business sessions, modelled by EF Core; the three
/// sign-in quota operations in <c>ck_request_quotas_operation</c>; and, in a frozen script pinned by SHA-256 below, the
/// reviewed grants for <c>docrelay_control</c>: the session columns and the credential read of <c>identity.users</c>
/// (<c>password_hash</c>, <c>two_factor_enabled</c>). Additive for existing rows. The down path revokes the credential
/// read and drops the table; restoring the old CHECK fails while sign-in quota rows exist (delete them first).
/// </summary>
public partial class BusinessSessions : Migration
{
    private const string Id = "20261208133838_BusinessSessions";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(BusinessSessions).Assembly, $"Identity/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.DropCheckConstraint(
            name: "ck_request_quotas_operation",
            schema: "identity",
            table: "request_quotas");

        migrationBuilder.CreateTable(
            name: "sessions",
            schema: "identity",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                audience = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                secret_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                security_stamp_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                persistent = table.Column<bool>(type: "boolean", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()"),
                last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_sessions", x => x.id);
                table.CheckConstraint("ck_sessions_audience", "\"audience\" = 'business'");
                table.CheckConstraint("ck_sessions_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
                table.CheckConstraint("ck_sessions_secret_hash", "octet_length(\"secret_hash\") = 32");
                table.CheckConstraint("ck_sessions_security_stamp_hash", "octet_length(\"security_stamp_hash\") = 32");
                table.CheckConstraint("ck_sessions_times", "\"last_seen_at\" <= \"expires_at\" AND \"created_at\" < \"expires_at\"");
                table.ForeignKey(
                    name: "fk_sessions_users",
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
            sql: "\"operation\" IN ('register', 'verify_email', 'resend_verification', 'sign_in', 'sign_in_account', 'sign_in_account_client')");

        migrationBuilder.CreateIndex(
            name: "ix_sessions_user_id_expires_at",
            schema: "identity",
            table: "sessions",
            columns: new[] { "user_id", "expires_at" });

        migrationBuilder.CreateIndex(
            name: "ux_sessions_secret_hash",
            schema: "identity",
            table: "sessions",
            column: "secret_hash",
            unique: true);

        migrationBuilder.Sql(Script("010_grants.up.sql", "21a031fdadd9641719eb90b33a7c4ee7e96010f85efb26927b5deb46e737e5e1"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql(Script("010_grants.down.sql", "d3387d943aaf0b2fdcb86979eb8b9e2e8fa4cda8c96ff191dd103e1e56b2e19f"));
        migrationBuilder.DropTable(
            name: "sessions",
            schema: "identity");

        migrationBuilder.DropCheckConstraint(
            name: "ck_request_quotas_operation",
            schema: "identity",
            table: "request_quotas");

        migrationBuilder.AddCheckConstraint(
            name: "ck_request_quotas_operation",
            schema: "identity",
            table: "request_quotas",
            sql: "\"operation\" IN ('register', 'verify_email', 'resend_verification')");
    }
}
