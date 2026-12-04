using System.Security.Cryptography;
using System.Text;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;

namespace DocRelay.UnitTests.Persistence;

/// <summary>
/// P1-C (T-1, T-2): what the three role-verified data sources share, checked without a database. The connection flags
/// are forced whatever the connection string says, and each role's check statement is the reviewed text.
/// </summary>
public sealed class RoleVerifiedDataSourceTests
{
    private const string UnsafeFlags =
        "Host=design-time.invalid;Database=unit;Enlist=true;No Reset On Close=true;Multiplexing=true;Include Error Detail=true;Log Parameters=true";

    // SHA-256 of the statement with normalized line endings, recorded from main e15d0dc (docs/evidence/P1-C.md §2.1).
    private const string RuntimeCheck = "16a4135073c647212ab9e8527d8fea3a06fc9470ca3c040a0e7128c55f412325";
    private const string ControlAndSchedulerCheck = "1c673c464d7ac8446900ba865ef0c9340217db37bbef5ee40e2c173addb79c8e";

    [Fact]
    public void Every_role_verified_data_source_forces_the_safe_connection_flags()
    {
        using var runtime = RuntimeDataSource.Create(UnsafeFlags);
        using var control = ControlPlaneDataSource.Create(UnsafeFlags);
        using var scheduler = SchedulerDataSource.Create(UnsafeFlags);

        AssertSafe("runtime", runtime.DataSource);
        AssertSafe("control", control.DataSource);
        AssertSafe("scheduler", scheduler.DataSource);
    }

    [Fact]
    public void Each_role_check_statement_is_the_reviewed_text()
    {
        Assert.Equal(RuntimeCheck, Fingerprint(RuntimeDataSource.RoleCheckSql));
        Assert.Equal(ControlAndSchedulerCheck, Fingerprint(ControlPlaneDataSource.RoleCheckSql));
        Assert.Equal(ControlAndSchedulerCheck, Fingerprint(SchedulerDataSource.RoleCheckSql));

        // The runtime statement checks the workspace setting only (docs/evidence/P1-C.md §4); the other two check both.
        Assert.Contains("app.workspace_id", RuntimeDataSource.RoleCheckSql, StringComparison.Ordinal);
        Assert.DoesNotContain("app.user_id", RuntimeDataSource.RoleCheckSql, StringComparison.Ordinal);
        Assert.Contains("app.user_id", ControlPlaneDataSource.RoleCheckSql, StringComparison.Ordinal);
        Assert.Contains("app.user_id", SchedulerDataSource.RoleCheckSql, StringComparison.Ordinal);
    }

    private static void AssertSafe(string source, NpgsqlDataSource dataSource)
    {
        var effective = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString);
        Assert.False(effective.Enlist, $"{source}: Enlist");
        Assert.False(effective.NoResetOnClose, $"{source}: NoResetOnClose");
        Assert.False(effective.Multiplexing, $"{source}: Multiplexing");
        Assert.False(effective.IncludeErrorDetail, $"{source}: IncludeErrorDetail");
        Assert.False(effective.LogParameters, $"{source}: LogParameters");
    }

    private static string Fingerprint(string sql) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql.ReplaceLineEndings("\n"))));
}
