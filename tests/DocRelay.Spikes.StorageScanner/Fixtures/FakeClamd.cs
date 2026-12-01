using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DocRelay.Spikes.StorageScanner.Fixtures;

/// <summary>
/// Deterministic fault injection for the clamd protocol: a loopback TCP server that drains the request
/// and then replies with a scripted (possibly malformed) answer, hangs, or closes mid-reply. It only
/// complements the real ClamAV container; real scanner behaviour is always proven against ClamAV itself.
/// </summary>
public sealed class FakeClamd : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _connections;

    private FakeClamd(Behavior behavior)
    {
        _listener.Start();
        _loop = Task.Run(() => AcceptLoopAsync(behavior));
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Connections => Volatile.Read(ref _connections);

    /// <summary>Replies with exactly these bytes (a NUL terminator is not added).</summary>
    public static FakeClamd Replying(string raw) => new(new Behavior(Encoding.ASCII.GetBytes(raw), Hang: false));

    /// <summary>Accepts and drains the request but never answers.</summary>
    public static FakeClamd Hanging() => new(new Behavior([], Hang: true));

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync(Behavior behavior)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => ServeAsync(client, behavior));
        }
    }

    private async Task ServeAsync(TcpClient client, Behavior behavior)
    {
        using (client)
        {
            var stream = client.GetStream();
            try
            {
                await DrainRequestAsync(stream, _stop.Token);
                if (behavior.Hang)
                {
                    await Task.Delay(Timeout.Infinite, _stop.Token);
                }
                await stream.WriteAsync(behavior.Reply, _stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Reads "zCOMMAND\0" and, for INSTREAM, the length-prefixed chunks up to the zero-length end.</summary>
    private static async Task DrainRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var command = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, ct) == 1 && one[0] != 0)
        {
            command.Add(one[0]);
        }
        if (!Encoding.ASCII.GetString([.. command]).EndsWith("INSTREAM", StringComparison.Ordinal))
        {
            return;
        }
        var header = new byte[4];
        var buffer = new byte[64 * 1024];
        while (true)
        {
            await stream.ReadExactlyAsync(header, ct);
            var length = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
            if (length == 0)
            {
                return;
            }
            for (var remaining = length; remaining > 0;)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct);
                if (read == 0)
                {
                    return;
                }
                remaining -= read;
            }
        }
    }

    private sealed record Behavior(byte[] Reply, bool Hang);
}
