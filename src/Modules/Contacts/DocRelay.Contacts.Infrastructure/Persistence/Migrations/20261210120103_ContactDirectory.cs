using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Contacts.Infrastructure.Persistence.Migrations;

/// <summary>
/// C01 (design §5.2): <c>contacts.contacts</c> with the D01 email CHECKs, the S2 <c>search_key</c> (D07), the keyset index and
/// the partial unique active-email index (D02–D04), modelled by EF Core. Security is explicit, reviewed SQL in frozen
/// scripts pinned by SHA-256 below: ENABLE + FORCE RLS with the canonical PUBLIC <c>tenant_scope</c> policy; the runtime
/// grant <c>SELECT, INSERT</c> and a column-level <c>UPDATE</c> that excludes <c>id</c>, <c>workspace_id</c> and
/// <c>created_at</c> (I-2), with no DELETE or TRUNCATE (I-3); the registry foreign key <c>ON DELETE RESTRICT</c>. The
/// <c>contacts</c> schema already exists (InitialSchema). Down drops the table, which removes its policy, grants and keys.
/// </summary>
public partial class ContactDirectory : Migration
{
    private const string Id = "20261210120103_ContactDirectory";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(ContactDirectory).Assembly, $"Contacts/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.CreateTable(
            name: "contacts",
            schema: "contacts",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                workspace_id = table.Column<Guid>(type: "uuid", nullable: false),
                type = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                display_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                search_key = table.Column<string>(type: "character varying(480)", maxLength: 480, nullable: false),
                email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                email_normalized = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                locale = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                external_ref = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                archived_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                version = table.Column<long>(type: "bigint", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_contacts", x => x.id);
                table.UniqueConstraint("uq_contacts_contacts_workspace_id", x => new { x.workspace_id, x.id });
                table.CheckConstraint("ck_contacts_email_ascii", "(email COLLATE \"C\") ~ '^[!-~]+$'");
                table.CheckConstraint("ck_contacts_email_normalized", "email_normalized = lower(email COLLATE \"C\")");
                table.CheckConstraint("ck_contacts_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'::uuid");
                table.CheckConstraint("ck_contacts_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
                table.CheckConstraint("ck_contacts_locale", "locale IN ('tr', 'en')");
                table.CheckConstraint("ck_contacts_type", "type IN ('person', 'organization')");
                table.CheckConstraint("ck_contacts_version", "version > 0");
            });

        migrationBuilder.CreateIndex(
            name: "ix_contacts_contacts_1",
            schema: "contacts",
            table: "contacts",
            columns: new[] { "workspace_id", "email_normalized" });

        migrationBuilder.CreateIndex(
            name: "ix_contacts_contacts_2",
            schema: "contacts",
            table: "contacts",
            columns: new[] { "workspace_id", "updated_at", "id" },
            descending: new[] { false, true, true });

        migrationBuilder.CreateIndex(
            name: "uq_contacts_contacts_active_email",
            schema: "contacts",
            table: "contacts",
            columns: new[] { "workspace_id", "email_normalized" },
            unique: true,
            filter: "archived_at IS NULL");

        migrationBuilder.Sql(Script("010_row_level_security.up.sql", "413438dd768b3c9f296d100098db9c2b67ab5ad443ee4d9817959218c88248df"));
        migrationBuilder.Sql(Script("011_grants.up.sql", "a1ba844742b6cf47f2337e1afa48f0cece414cf199bc1a8ccf3193ae764d8481"));
        migrationBuilder.Sql(Script("012_foreign_keys.up.sql", "a7f75a3156073c115f3dc00e7dbb1842464c0a73421aefadb865e29b2abba55d"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropTable(
            name: "contacts",
            schema: "contacts");
    }
}
