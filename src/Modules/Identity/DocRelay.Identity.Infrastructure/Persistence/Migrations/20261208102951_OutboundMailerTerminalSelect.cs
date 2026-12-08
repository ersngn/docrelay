using System;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// I01-T04 (ADR-015 Amendment A7, owner-approved option A): one permissive SELECT policy for <c>docrelay_mailer</c> on
/// <c>identity.outbound_messages</c> admitting terminal rows (<c>sent</c>, <c>dead</c>) until they expire, so the fenced
/// finishes' new rows pass the SELECT check PostgreSQL applies to an UPDATE that reads the table. A frozen script pinned
/// by SHA-256 below. No grant, CHECK, UPDATE policy, other role or other table changes. The down path drops the policy.
/// </summary>
public partial class OutboundMailerTerminalSelect : Migration
{
    private const string Id = "20261208102951_OutboundMailerTerminalSelect";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(OutboundMailerTerminalSelect).Assembly, $"Identity/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_mailer_terminal_select.up.sql", "94dfd4723b21dfed4db8850dd0ddc0fd35ab36799455abdf40429b039cd6ad00"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_mailer_terminal_select.down.sql", "eea49ae46ddcff9ad7550129b015ff7d12ac57286bd72bce7f77218f56c023a2"));
    }
}
