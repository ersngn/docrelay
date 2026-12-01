using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace DocRelay.Spikes.StorageScanner.Spike;

/*
 * EXPERIMENTAL (D01-T01 spike). A minimal clamd client (INSTREAM, PING, VERSION over TCP, "z" NUL-terminated
 * commands), written in-process rather than adding a client package. Bounded size, bounded time, strict
 * response parsing; every unexpected condition fails closed. Bytes are streamed to the scanner only; nothing
 * is written to disk or executed.
 */

public enum ScanVerdict
{
    Clean,
    Infected,
    Failed,
}

public sealed record ScanResult(ScanVerdict Verdict, FailureCode? Failure, string? Signature)
{
    public static ScanResult Clean() => new(ScanVerdict.Clean, null, null);

    public static ScanResult Infected(string signature) => new(ScanVerdict.Infected, FailureCode.Infected, signature);

    public static ScanResult Failed(FailureCode failure) => new(ScanVerdict.Failed, failure, null);
}

public interface IMalwareScanner
{
    Task<ScanResult> ScanAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken);
}

/// <param name="Timeout">Upper bound for one whole operation (connect, stream, verdict).</param>
/// <param name="MaxStreamBytes">Client-side bound (<see cref="SpikeLimits.MaxFileBytes"/>); larger input is never sent.</param>
/// <param name="ChunkBytes">INSTREAM chunk size.</param>
public sealed record ClamdOptions(string Host, int Port, TimeSpan Timeout, long MaxStreamBytes = SpikeLimits.MaxFileBytes, int ChunkBytes = 64 * 1024)
{
    /// <summary>
    /// Configuration requirement: the client timeout must stay below clamd's MaxScanTime, so a
    /// limit-truncated answer is never awaited. Only this default is asserted against the fixture; the
    /// constructor does not know the server's MaxScanTime.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
}

public sealed record ScannerReadiness(bool Ready, string? Engine, int? SignatureVersion, string? SignatureDate, FailureCode? Failure);

public sealed partial class ClamdScanner : IMalwareScanner
{
    private const int MaxReplyBytes = 1024;
    private readonly ClamdOptions options;

    public ClamdScanner(ClamdOptions options)
    {
        // Unbounded time or a zero chunk (which is the INSTREAM terminator) would break the bounds.
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.Timeout, TimeSpan.FromMinutes(5));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ChunkBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ChunkBytes, 64 * 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxStreamBytes, 1L);
        this.options = options;
    }

    public async Task<ScanResult> ScanAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        if (content.Length > options.MaxStreamBytes)
        {
            return ScanResult.Failed(FailureCode.TooLarge);
        }
        var reply = await ExchangeAsync(
            async (stream, ct) =>
            {
                await stream.WriteAsync("zINSTREAM\0"u8.ToArray(), ct);
                var header = new byte[4];
                for (var offset = 0; offset < content.Length; offset += options.ChunkBytes)
                {
                    var chunk = content.Slice(offset, Math.Min(options.ChunkBytes, content.Length - offset));
                    BinaryPrimitives.WriteUInt32BigEndian(header, (uint)chunk.Length);
                    await stream.WriteAsync(header, ct);
                    await stream.WriteAsync(chunk, ct);
                }
                BinaryPrimitives.WriteUInt32BigEndian(header, 0);
                await stream.WriteAsync(header, ct);
            },
            cancellationToken);
        if (reply.Failure is { } failure)
        {
            return ScanResult.Failed(failure);
        }
        return ParseScanReply(reply.Text!);
    }

    public async Task<ScannerReadiness> CheckReadinessAsync(CancellationToken cancellationToken)
    {
        var ping = await ExchangeAsync((stream, ct) => stream.WriteAsync("zPING\0"u8.ToArray(), ct).AsTask(), cancellationToken);
        if (ping.Failure is { } pingFailure)
        {
            return new ScannerReadiness(false, null, null, null, pingFailure);
        }
        if (ping.Text != "PONG")
        {
            return new ScannerReadiness(false, null, null, null, FailureCode.ScannerInvalidResponse);
        }
        var version = await ExchangeAsync((stream, ct) => stream.WriteAsync("zVERSION\0"u8.ToArray(), ct).AsTask(), cancellationToken);
        if (version.Failure is { } versionFailure)
        {
            return new ScannerReadiness(false, null, null, null, versionFailure);
        }
        // "ClamAV 1.5.5/28197/Mon Nov 30 06:27:54 2026": engine / signature version / signature date.
        var match = VersionReply().Match(version.Text!);
        if (!match.Success || !int.TryParse(match.Groups["db"].Value, out var db) || db <= 0)
        {
            return new ScannerReadiness(false, null, null, null, FailureCode.ScannerInvalidResponse);
        }
        return new ScannerReadiness(true, match.Groups["engine"].Value, db, match.Groups["date"].Value, null);
    }

    /// <summary>"stream: OK" or "stream: &lt;signature&gt; FOUND", exactly; anything else is invalid.</summary>
    private static ScanResult ParseScanReply(string text)
    {
        if (text == "stream: OK")
        {
            return ScanResult.Clean();
        }
        var found = FoundReply().Match(text);
        return found.Success ? ScanResult.Infected(found.Groups["signature"].Value) : ScanResult.Failed(FailureCode.ScannerInvalidResponse);
    }

    private async Task<Reply> ExchangeAsync(Func<NetworkStream, CancellationToken, Task> send, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(options.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var connected = false;
        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(options.Host, options.Port, linked.Token);
            connected = true;
            var stream = client.GetStream();
            await send(stream, linked.Token);
            return await ReadReplyAsync(stream, linked.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Reply.Fail(FailureCode.ScanCancelled);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return Reply.Fail(FailureCode.ScanTimeout);
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Before a connection exists the scanner is unavailable; afterwards the exchange is broken.
            return Reply.Fail(connected ? FailureCode.ScannerInvalidResponse : FailureCode.ScannerUnavailable);
        }
    }

    /// <summary>Reads until the peer closes, bounded; the reply must be exactly one NUL-terminated line.</summary>
    private static async Task<Reply> ReadReplyAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxReplyBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0)
            {
                break;
            }
            total += read;
        }
        if (total == 0 || total > MaxReplyBytes || buffer[total - 1] != 0 || Array.IndexOf(buffer, (byte)0, 0, total - 1) >= 0)
        {
            return Reply.Fail(FailureCode.ScannerInvalidResponse);
        }
        var text = Encoding.ASCII.GetString(buffer, 0, total - 1);
        return text.Any(char.IsControl) ? Reply.Fail(FailureCode.ScannerInvalidResponse) : new Reply(text, null);
    }

    // Printable, no spaces: real names include "_", "{}", "()", "+" (Sanesecurity/YARA). Anything else fails closed.
    [GeneratedRegex(@"^stream: (?<signature>[A-Za-z0-9][\x21-\x7E]*) FOUND$")]
    private static partial Regex FoundReply();

    [GeneratedRegex(@"^(?<engine>ClamAV [0-9]+\.[0-9]+\.[0-9]+)/(?<db>[0-9]+)/(?<date>[^/]+)$")]
    private static partial Regex VersionReply();

    private sealed record Reply(string? Text, FailureCode? Failure)
    {
        public static Reply Fail(FailureCode failure) => new(null, failure);
    }
}
