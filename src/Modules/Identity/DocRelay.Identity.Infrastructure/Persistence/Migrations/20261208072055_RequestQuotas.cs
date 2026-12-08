using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// I01-T03 (ADR-015 Amendment A6): <c>identity.request_quotas</c>, the shared per-client quota windows of the anonymous
/// Identity operations. The table is modelled by EF Core; its grants (the four columns and DELETE for
/// <c>docrelay_control</c>) are a frozen script of this migration, pinned by SHA-256 below. Additive: no existing object
/// changes. The down path drops the table (quota state only).
/// </summary>
public partial class RequestQuotas : Migration
{
    private const string Id = "20261208072055_RequestQuotas";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(RequestQuotas).Assembly, $"Identity/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.CreateTable(
            name: "request_quotas",
            schema: "identity",
            columns: table => new
            {
                operation = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                partition_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                window_ends_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                permits_used = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_request_quotas", x => new { x.operation, x.partition_hash });
                table.CheckConstraint("ck_request_quotas_operation", "\"operation\" IN ('register', 'verify_email', 'resend_verification')");
                table.CheckConstraint("ck_request_quotas_partition_hash", "octet_length(\"partition_hash\") = 32");
                table.CheckConstraint("ck_request_quotas_permits_used", "\"permits_used\" BETWEEN 1 AND 1000001");
            });

        migrationBuilder.CreateIndex(
            name: "ix_request_quotas_window_ends_at",
            schema: "identity",
            table: "request_quotas",
            column: "window_ends_at");

        migrationBuilder.Sql(Script("010_grants.up.sql", "35bbf9b9a8ab86d785a7cf64c3126a5def84a82a548463da29e768ca634348fd"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.DropTable(
            name: "request_quotas",
            schema: "identity");
    }
}
