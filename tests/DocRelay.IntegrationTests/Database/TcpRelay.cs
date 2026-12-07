using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// A byte-transparent loopback TCP relay for transport-fault tests (P1-D.2): a data source whose host and port point at
/// it reaches the real PostgreSQL through it. It can withhold the server's bytes on the connections that exist when it
/// is armed (later connections, such as the provider's cancel request, pass through), release them in order, or reset
/// clients, so a test can lose the answer to a COMMIT the server applied. It never inspects or changes the bytes.
/// </summary>
internal sealed class TcpRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentQueue<Pair> _pairs = new();
    private readonly string _host;
    private readonly int _port;

    public TcpRelay(string connectionString)
    {
        var target = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
        _host = target.Host!;
        _port = target.Port;
        _listener.Start();
        _ = AcceptAsync();
    }

    public const string Host = "127.0.0.1";

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Points a connection string at the relay.</summary>
    public void Route(Npgsql.NpgsqlConnectionStringBuilder builder)
    {
        builder.Host = Host;
        builder.Port = Port;
    }

    /// <summary>Existing connections stop delivering the server's bytes to the client; the bytes are kept in order.</summary>
    public void WithholdServerToClient()
    {
        foreach (var pair in _pairs)
        {
            pair.Withhold();
        }
    }

    public async Task ReleaseWithheldAsync()
    {
        foreach (var pair in _pairs)
        {
            await pair.ReleaseAsync();
        }
    }

    /// <summary>Resets the clients whose bytes are withheld: the transport fails without any server message.</summary>
    public void ResetWithheldClients()
    {
        foreach (var pair in _pairs.Where(static p => p.IsWithholding))
        {
            pair.Reset();
        }
    }

    /// <summary>Resets every relayed connection, client and server side.</summary>
    public void ResetAll()
    {
        foreach (var pair in _pairs)
        {
            pair.Reset();
        }
    }

    public ValueTask DisposeAsync()
    {
        _listener.Stop();
        ResetAll();
        return ValueTask.CompletedTask;
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception)
            {
                return; // the listener stopped
            }

            var server = new TcpClient();
            try
            {
                await server.ConnectAsync(_host, _port);
            }
            catch (Exception)
            {
                client.Close();
                server.Dispose();
                continue;
            }

            var pair = new Pair(client, server);
            _pairs.Enqueue(pair);
            _ = pair.PumpAsync();
        }
    }

    private sealed class Pair(TcpClient client, TcpClient server)
    {
        private readonly SemaphoreSlim _toClient = new(1, 1);
        private readonly List<byte[]> _kept = [];
        private bool _withholding;
        private bool _serverClosed;

        public bool IsWithholding => Volatile.Read(ref _withholding);

        public void Withhold() => Volatile.Write(ref _withholding, true);

        public Task PumpAsync() => Task.WhenAll(ClientToServerAsync(), ServerToClientAsync());

        private async Task ClientToServerAsync()
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (true)
                {
                    var read = await client.GetStream().ReadAsync(buffer);
                    if (read == 0)
                    {
                        server.Client.Shutdown(SocketShutdown.Send);
                        return;
                    }

                    await server.GetStream().WriteAsync(buffer.AsMemory(0, read));
                }
            }
            catch (Exception)
            {
                // A reset or closed side ends the pump.
            }
        }

        private async Task ServerToClientAsync()
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (true)
                {
                    var read = await server.GetStream().ReadAsync(buffer);
                    await _toClient.WaitAsync();
                    try
                    {
                        if (read == 0)
                        {
                            if (_withholding)
                            {
                                _serverClosed = true; // delivered with the release
                            }
                            else
                            {
                                client.Client.Shutdown(SocketShutdown.Send); // the server's close reaches the client
                            }

                            return;
                        }

                        if (_withholding)
                        {
                            _kept.Add(buffer.AsSpan(0, read).ToArray());
                        }
                        else
                        {
                            await client.GetStream().WriteAsync(buffer.AsMemory(0, read));
                        }
                    }
                    finally
                    {
                        _toClient.Release();
                    }
                }
            }
            catch (Exception)
            {
                // A reset or closed side ends the pump.
            }
        }

        public async Task ReleaseAsync()
        {
            await _toClient.WaitAsync();
            try
            {
                Volatile.Write(ref _withholding, false);
                foreach (var chunk in _kept)
                {
                    await client.GetStream().WriteAsync(chunk);
                }

                _kept.Clear();
                if (_serverClosed)
                {
                    client.Client.Shutdown(SocketShutdown.Send);
                }
            }
            catch (Exception)
            {
                // The client side is already gone.
            }
            finally
            {
                _toClient.Release();
            }
        }

        public void Reset()
        {
            Abort(client);
            Abort(server);
        }

        private static void Abort(TcpClient side)
        {
            try
            {
                side.Client.LingerState = new LingerOption(true, 0); // RST, not FIN
                side.Close();
            }
            catch (Exception)
            {
                // Already closed.
            }
        }
    }
}
