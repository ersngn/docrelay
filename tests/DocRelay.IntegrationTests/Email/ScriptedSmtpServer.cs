using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DocRelay.IntegrationTests.Email;

/// <summary>A scripted reply: a line to send, or a stall (send nothing until the client goes away) or a drop (close).</summary>
internal sealed record SmtpReply(string? Line, bool Stall = false, bool Drop = false)
{
    public static readonly SmtpReply Ok = new("250 2.0.0 ok");
    public static readonly SmtpReply Stalls = new(null, Stall: true);
    public static readonly SmtpReply Drops = new(null, Drop: true);

    public static SmtpReply Of(string line) => new(line);
}

/// <summary>What the scripted server does at each step; the defaults accept one message.</summary>
internal sealed record SmtpScript
{
    public bool ImplicitTls { get; init; }

    public bool OfferStartTls { get; init; }

    public bool OfferAuth { get; init; }

    /// <summary>Further EHLO keywords, for example PIPELINING and CHUNKING (the client then sends commands in one write, and content with BDAT).</summary>
    public string[] Extensions { get; init; } = [];

    public SmtpReply Greeting { get; init; } = SmtpReply.Of("220 scripted.test ESMTP");

    public SmtpReply Auth { get; init; } = SmtpReply.Of("235 2.7.0 authenticated");

    public SmtpReply MailFrom { get; init; } = SmtpReply.Ok;

    public SmtpReply RcptTo { get; init; } = SmtpReply.Ok;

    /// <summary>The answer to DATA, before any content. BDAT has none: its content follows at once.</summary>
    public SmtpReply Data { get; init; } = SmtpReply.Of("354 end with <CRLF>.<CRLF>");

    public SmtpReply AfterData { get; init; } = SmtpReply.Of("250 2.0.0 queued");

    public SmtpReply Quit { get; init; } = SmtpReply.Of("221 2.0.0 bye");
}

/// <summary>
/// A minimal in-test SMTP endpoint on a free loopback port (ADR-015 A7 adapter contract): plain, STARTTLS or implicit
/// TLS with a throwaway certificate, replies scripted per stage. It records connections, command verbs and whether a
/// message body arrived — never sends anything anywhere. The record is a proof for the mark "definitely not accepted": it also holds what a client sends ahead
/// while the server stalls or before it drops the connection, and a body counts only when it is complete. Read it after <see cref="SettledAsync"/>.
/// </summary>
internal sealed class ScriptedSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly SmtpScript _script;
    private readonly X509Certificate2? _certificate;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;
    private readonly ConcurrentBag<Task> _sessions = [];
    private int _connections;

    private ScriptedSmtpServer(SmtpScript script, X509Certificate2? certificate)
    {
        _script = script;
        _certificate = certificate;
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public static ScriptedSmtpServer Start(SmtpScript script, X509Certificate2? certificate = null) => new(script, certificate);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Connections => Volatile.Read(ref _connections);

    public ConcurrentQueue<string> Verbs { get; } = new();

    public int MessagesReceived => Verbs.Count(static v => v == "DATA-END");

    /// <summary>Every session so far has ended (the client hung up), so nothing is missing in the record.</summary>
    public Task SettledAsync() => Task.WhenAll(_sessions).WaitAsync(TimeSpan.FromSeconds(10));

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _accepting;
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            Interlocked.Increment(ref _connections);
            _sessions.Add(Task.Run(() => ServeAsync(client)));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var owned = client;
        Stream stream = client.GetStream();
        try
        {
            if (_script.ImplicitTls)
            {
                stream = await UpgradeAsync(stream);
            }

            if (!await ReplyAsync(stream, _script.Greeting))
            {
                return;
            }

            while (!_stop.IsCancellationRequested)
            {
                var line = await ReadLineAsync(stream);
                if (line is null)
                {
                    return;
                }

                var verb = VerbOf(line);
                Verbs.Enqueue(verb);
                switch (verb)
                {
                    case "EHLO":
                    case "HELO":
                        var capabilities = new List<string> { "250-scripted.test", "250-8BITMIME", "250-SIZE 10485760" };
                        if (_script.OfferStartTls && stream is not SslStream)
                        {
                            capabilities.Add("250-STARTTLS");
                        }

                        if (_script.OfferAuth)
                        {
                            capabilities.Add("250-AUTH PLAIN LOGIN");
                        }

                        capabilities.AddRange(_script.Extensions.Select(static e => "250-" + e));
                        capabilities.Add("250 ENHANCEDSTATUSCODES");
                        await WriteAsync(stream, string.Join("\r\n", capabilities));
                        break;
                    case "STARTTLS":
                        await WriteAsync(stream, "220 2.0.0 ready");
                        stream = await UpgradeAsync(stream);
                        break;
                    case "AUTH":
                        if (!await ReplyAsync(stream, _script.Auth))
                        {
                            return;
                        }

                        break;
                    case "MAIL":
                        if (!await ReplyAsync(stream, _script.MailFrom))
                        {
                            return;
                        }

                        break;
                    case "RCPT":
                        if (!await ReplyAsync(stream, _script.RcptTo))
                        {
                            return;
                        }

                        break;
                    case "DATA":
                        if (!await ReplyAsync(stream, _script.Data))
                        {
                            return;
                        }

                        if (_script.Data.Line?.StartsWith("354", StringComparison.Ordinal) != true)
                        {
                            break; // refused: whatever comes next is recorded as a command
                        }

                        string? body;
                        while ((body = await ReadLineAsync(stream)) is not null && body != ".")
                        {
                        }

                        if (body is null)
                        {
                            return; // hung up inside the content: no message
                        }

                        Verbs.Enqueue("DATA-END");
                        if (!await ReplyAsync(stream, _script.AfterData))
                        {
                            return;
                        }

                        break;
                    case "BDAT":
                        var chunk = new byte[int.Parse(line.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture)];
                        await stream.ReadExactlyAsync(chunk, _stop.Token);
                        if (!line.EndsWith("LAST", StringComparison.OrdinalIgnoreCase))
                        {
                            await WriteAsync(stream, "250 2.0.0 chunk received");
                            break;
                        }

                        Verbs.Enqueue("DATA-END");
                        if (!await ReplyAsync(stream, _script.AfterData))
                        {
                            return;
                        }

                        break;
                    case "QUIT":
                        await ReplyAsync(stream, _script.Quit);
                        return;
                    case "RSET":
                    case "NOOP":
                        await WriteAsync(stream, "250 2.0.0 ok");
                        break;
                    default:
                        await WriteAsync(stream, "502 5.5.1 not implemented");
                        break;
                }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException
                                          or System.Security.Authentication.AuthenticationException)
        {
            // The client went away or refused the certificate: the script ends there.
        }
        finally
        {
            await stream.DisposeAsync();
        }
    }

    private async Task<Stream> UpgradeAsync(Stream stream)
    {
        var tls = new SslStream(stream, leaveInnerStreamOpen: false);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
        return tls;
    }

    /// <summary>Sends the scripted reply; false when the script stalls or drops (the session ends).</summary>
    private async Task<bool> ReplyAsync(Stream stream, SmtpReply reply)
    {
        if (reply.Stall)
        {
            Verbs.Enqueue("STALL");
            while (await ReadLineAsync(stream) is { } ahead)
            {
                Verbs.Enqueue(VerbOf(ahead));
            }

            return false;
        }

        if (reply.Drop)
        {
            Verbs.Enqueue("DROP");
            using var soon = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            soon.CancelAfter(TimeSpan.FromMilliseconds(200));
            try
            {
                while (await ReadLineAsync(stream, soon.Token) is { } ahead)
                {
                    Verbs.Enqueue(VerbOf(ahead));
                }
            }
            catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
            {
                // nothing more was sent ahead
            }

            return false;
        }

        await WriteAsync(stream, reply.Line!);
        return true;
    }

    private async Task WriteAsync(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text + "\r\n"), _stop.Token);
        await stream.FlushAsync(_stop.Token);
    }

    private static string VerbOf(string line) => line.Split(' ', 2)[0].ToUpperInvariant();

    private Task<string?> ReadLineAsync(Stream stream) => ReadLineAsync(stream, _stop.Token);

    /// <summary>Byte by byte, so nothing is buffered past a STARTTLS upgrade.</summary>
    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken token)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one, token) == 0)
            {
                return null;
            }

            if (one[0] == '\n')
            {
                return Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
            }

            line.Add(one[0]);
        }
    }
}

/// <summary>A throwaway certificate authority and a loopback server certificate it signed (tests only, in memory).</summary>
internal sealed class TestCertificateAuthority : IDisposable
{
    private TestCertificateAuthority(X509Certificate2 root, X509Certificate2 server, string rootPemPath)
    {
        Root = root;
        Server = server;
        RootPemPath = rootPemPath;
    }

    public X509Certificate2 Root { get; }

    /// <summary>For 127.0.0.1 and localhost, with its private key.</summary>
    public X509Certificate2 Server { get; }

    /// <summary>The root as a PEM file in a fresh temporary directory (the adapter's trust-anchor setting).</summary>
    public string RootPemPath { get; }

    public static TestCertificateAuthority Create(string commonName = "DocRelay test root")
    {
        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rootRequest = new CertificateRequest($"CN={commonName}", rootKey, HashAlgorithmName.SHA256);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        rootRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        using var rootWithKey = rootRequest.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));

        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var serverRequest = new CertificateRequest("CN=127.0.0.1", serverKey, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var serial = RandomNumberGenerator.GetBytes(12);
        using var signed = serverRequest.Create(rootWithKey, now.AddMinutes(-5), now.AddHours(12), serial);
        using var signedWithKey = signed.CopyWithPrivateKey(serverKey);
        // Re-imported from PKCS#12 so SslStream can use the key on every platform (an ephemeral key is not enough on macOS).
        var server = X509CertificateLoader.LoadPkcs12(signedWithKey.Export(X509ContentType.Pkcs12), null);

        var directory = Directory.CreateTempSubdirectory("docrelay-smtp-ca-");
        var path = Path.Combine(directory.FullName, "root.pem");
        File.WriteAllText(path, rootWithKey.ExportCertificatePem());
        return new TestCertificateAuthority(X509CertificateLoader.LoadCertificate(rootWithKey.RawData), server, path);
    }

    public void Dispose()
    {
        Root.Dispose();
        Server.Dispose();
        Directory.Delete(Path.GetDirectoryName(RootPemPath)!, recursive: true);
    }
}
