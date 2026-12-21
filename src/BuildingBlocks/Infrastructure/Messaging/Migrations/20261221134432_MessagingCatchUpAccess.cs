using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.BuildingBlocks.Infrastructure.Messaging.Migrations;

/// <summary>
/// U01 (design §5.4; ADR-016 Amendment A1; ADR-015 §9 amendment): the consumer catch-up access, with no model change. 010 names the
/// runtime role in the <c>tenant_scope</c> policies of <c>outbox_messages</c>, <c>inbox_messages</c> and <c>jobs</c> (was PUBLIC);
/// 011 grants <c>docrelay_scheduler</c> column-level <c>SELECT</c> on their metadata columns with one narrowed <c>FOR SELECT</c>
/// policy each, restricted to the subscribed pair (<c>audit.audit_requested</c> → <c>audit.recorder</c>). Reviewed SQL in frozen
/// scripts pinned by SHA-256. Down restores the previous state exactly.
/// </summary>
public partial class MessagingCatchUpAccess : Migration
{
    private const string Id = "20261221134432_MessagingCatchUpAccess";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(MessagingCatchUpAccess).Assembly, $"Messaging/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_tenant_scope_named_role.up.sql", "73e668d4bc4a2f76a901ba6ac8e1f28998e6710928732b59bb40cd922445845e"));
        migrationBuilder.Sql(Script("011_scheduler_catch_up_read.up.sql", "e6262ad62c87278f09c41295df27d56b206b9ba326a138ca9f605461c9513a2d"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("090_restore.down.sql", "6c03e24fa66bc8cef6e87356786ca898283dbbfd29cc6ec76a9767f6e62334f9"));
    }
}
