using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocRelay.BuildingBlocks.Infrastructure.Messaging.Migrations;

/// <summary>
/// N01 (design §4.6; ADR-016 Amendment A2): <c>dispatch_queue.lane</c>, its CHECK, the lane-leading queued index and the two column
/// grants, with no model change (the queue is not mapped). Reviewed SQL in frozen scripts pinned by SHA-256. Down restores the
/// previous state and refuses while a pointer outside the default lane is open.
/// </summary>
public partial class MessagingJobLanes : Migration
{
    private const string Id = "20261223101643_MessagingJobLanes";

    private static string Script(string name, string sha256) =>
        MigrationScripts.Load(typeof(MessagingJobLanes).Assembly, $"Messaging/Migrations/{Id}/{name}", sha256);

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("010_dispatch_queue_lane.up.sql", "0e081ed879ad79be87d7a743a75cebde33f123a77328a00fd45a01d5be2fc341"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(Script("090_restore.down.sql", "de839958f9c02dab6468e25c7b5a12b10d1590068b6143637cdd4905be2f899f"));
    }
}
