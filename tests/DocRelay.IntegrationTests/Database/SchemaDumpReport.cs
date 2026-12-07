using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Testcontainers.PostgreSql;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// DIAGNOSTIC BRANCH ONLY (never merged): fails on purpose and prints <c>pg_dump --schema-only</c> of a freshly migrated
/// database, so the dump of the helper-rendered migrations and the dump of the frozen migrations (P1-A) can be compared
/// byte for byte. The test-owned probe schema is left out; the two random <c>\restrict</c> lines of pg_dump are removed.
/// </summary>
public sealed class SchemaDumpReport(PostgresFixture fixture)
{
    [Fact]
    public async Task Report()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await IsolatedDatabase.CreateAsync(fixture, nameof(SchemaDumpReport));
        var container = (PostgreSqlContainer)typeof(PostgresFixture)
            .GetField("_container", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(fixture)!;

        var result = await container.ExecAsync(
            ["pg_dump", "--schema-only", "--exclude-schema=tenancy_probe", "-U", "docrelay_admin", "-d", database.Name], ct);
        var lines = result.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Where(static line => !line.StartsWith("\\restrict ", StringComparison.Ordinal) && !line.StartsWith("\\unrestrict ", StringComparison.Ordinal))
            .ToList();
        var normalized = string.Join("\n", lines);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));

        var report = new StringBuilder();
        report.Append("SCHEMA-DUMP-REPORT sha256=").Append(hash)
            .Append(" bytes=").Append(Encoding.UTF8.GetByteCount(normalized))
            .Append(" lines=").Append(lines.Count)
            .Append(" exit=").Append(result.ExitCode)
            .Append(" stderr-bytes=").Append(result.Stderr.Length).Append('\n');
        foreach (var line in lines)
        {
            report.Append("SCHEMA-DUMP|").Append(line).Append('\n');
        }

        Assert.Fail(report.ToString());
    }
}
