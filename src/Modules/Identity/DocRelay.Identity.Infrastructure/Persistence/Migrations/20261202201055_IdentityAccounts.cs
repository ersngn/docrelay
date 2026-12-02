using System;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DocRelay.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// I01-T01 (ADR-015 §2/§3/§8, Amendments A1 and A2): the global Identity accounts (<c>identity.users</c>,
/// <c>identity.user_tokens</c>, Database Design §08; no tenant RLS) with the email-first activation invariant (a pending
/// account has no password and no display name; <c>users_activation_guard</c> allows only the one initial activation),
/// and the complete <c>identity.outbound_messages</c> boundary brought forward from I01-T04, with the exact column
/// grants of <c>docrelay_control</c> and <c>docrelay_mailer</c>. The runtime role loses all identity access. Additive:
/// no existing table or column changes.
/// </summary>
public partial class IdentityAccounts : Migration
{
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
                email_confirmed = table.Column<bool>(type: "boolean", nullable: false),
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

        // Reviewed SQL (IdentitySql): the activation invariant, the outbound table and its ADR-015 policies, then schema
        // access and exact grants.
        migrationBuilder.Sql(IdentitySql.UsersActivationGuard());
        migrationBuilder.Sql(IdentitySql.CreateOutboundMessages());
        migrationBuilder.Sql(IdentitySql.OutboundMessagePolicies());
        migrationBuilder.Sql(IdentitySql.SchemaAccess());
        migrationBuilder.Sql(IdentitySql.Grants());
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        // Development rollback only (drops data); production never runs Down migrations.
        migrationBuilder.Sql("DROP TABLE \"identity\".\"outbound_messages\";");
        migrationBuilder.Sql(IdentitySql.RevokeSchemaAccess());

        migrationBuilder.DropTable(
            name: "user_tokens",
            schema: "identity");

        migrationBuilder.DropTable(
            name: "users",
            schema: "identity");

        migrationBuilder.Sql("DROP FUNCTION \"identity\".\"users_activation_guard\"();");
    }
}
