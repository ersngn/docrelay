using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The restricted data sources force their pool size (P1-D.2), so a test can no longer ask for one through its
/// connection string. Harnesses register this value instead: the size the test wrote into its connection-string builder
/// becomes the host value the registrations read. A test that asks for nothing keeps the provider's default, as before.
/// </summary>
internal static class TestPools
{
    public static HostDatabaseLimits From(NpgsqlConnectionStringBuilder runtime) =>
        new(runtimePoolSize: runtime.MaxPoolSize, controlPoolSize: HostDatabaseLimits.Api.ControlPoolSize);
}
