using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// I01-T02 (ADR-015 Amendment A5): <c>identity.consent_records</c>, the append-only evidence of what an account holder
/// accepted at activation. The table is modelled by EF Core; its only grant (INSERT on six columns for
/// <c>docrelay_control</c>) is a frozen script of this migration, pinned by SHA-256 below. Additive: no existing object
/// changes. The down path drops the table; it exists for development only, because it destroys evidence.
/// </summary>
public partial class ConsentRecords : Migration
{
    private const string Id = "20261207121538_ConsentRecords";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(ConsentRecords).Assembly, $"Identity/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.CreateTable(
            name: "consent_records",
            schema: "identity",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                document = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                decision = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                locale = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_consent_records", x => x.id);
                table.CheckConstraint("ck_consent_records_decision", "(\"document\" = 'terms' AND \"decision\" = 'accepted') OR (\"document\" = 'marketing' AND \"decision\" IN ('granted', 'withdrawn'))");
                table.CheckConstraint("ck_consent_records_document", "\"document\" IN ('terms', 'marketing')");
                table.CheckConstraint("ck_consent_records_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
                table.CheckConstraint("ck_consent_records_locale", "\"locale\" IN ('tr', 'en')");
                table.CheckConstraint("ck_consent_records_version", "\"version\" ~ '^[A-Za-z0-9._-]{1,40}$'");
                table.ForeignKey(
                    name: "fk_consent_records_users",
                    column: x => x.user_id,
                    principalSchema: "identity",
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.Sql(Script("010_grants.up.sql", "2eb5dbdfc3909b4bb7b250d6f877bd77fa6c44830195d54b4a615c534a1fc3b5"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.DropTable(
            name: "consent_records",
            schema: "identity");
    }
}
