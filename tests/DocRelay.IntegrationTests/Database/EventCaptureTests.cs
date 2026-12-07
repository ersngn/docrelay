using Microsoft.Extensions.Logging;

namespace DocRelay.IntegrationTests.Database;

/// <summary>The log capture runs inside the code under test, as a logger of the host: it must never throw there.</summary>
public sealed class EventCaptureTests
{
    [Fact]
    public void A_state_that_repeats_a_key_is_captured_with_its_last_value()
    {
        using var capture = new EventCapture();
        var logger = capture.CreateLogger("category");
        KeyValuePair<string, object?>[] state = [new("Field", "first"), new("Field", "second")];

        logger.Log(LogLevel.Information, new EventId(7), state, exception: null, static (_, _) => "message");

        var logged = Assert.Single(capture.Events);
        Assert.Equal("second", logged.Fields["Field"]);
        Assert.Equal("message", logged.Message);
    }
}
