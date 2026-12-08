using System.Text.Json;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// I01-T03 (design §7, A10): the redaction guarantee holds for the shipped log levels. The API's shipped configuration keeps
/// <c>Microsoft.AspNetCore</c> at Warning or above, so hosting's request lines (URL with query string) and the
/// forwarded-headers middleware's address messages are never written; <c>RedactionTests</c> captures that category at this
/// minimum and everything else at Trace. A deployment that lowers the level is a production-readiness item.
/// </summary>
public sealed class ShippedLogLevelsTests
{
    private static readonly string Root = ProjectGraph.FindRepositoryRoot();

    [Fact]
    public void The_api_ships_framework_request_logging_at_warning_or_above()
    {
        using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "src", "Hosts", "DocRelay.Api", "appsettings.json")));
        var levels = settings.RootElement.GetProperty("Logging").GetProperty("LogLevel");

        Assert.Contains(levels.GetProperty("Microsoft.AspNetCore").GetString(), new[] { "Warning", "Error", "Critical", "None" });
        Assert.False(levels.TryGetProperty("Microsoft.AspNetCore.Hosting", out _), "no lower level for hosting's request logging");
        Assert.False(levels.TryGetProperty("Microsoft.AspNetCore.HttpOverrides", out _), "no lower level for forwarded-header logging");
    }
}
