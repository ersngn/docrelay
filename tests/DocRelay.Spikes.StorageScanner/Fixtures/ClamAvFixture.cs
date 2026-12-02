using DocRelay.Tests.Shared;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;

namespace DocRelay.Spikes.StorageScanner.Fixtures;

/// <summary>
/// Isolated malware-scanner sandbox: the official ClamAV image (GPL-2.0, run as a separate process; nothing
/// is linked), pinned by digest. It is a local test candidate, not a production engine choice (D-02).
/// <list type="bullet">
/// <item>Signature databases ship inside the image, and only clamd is started (never freshclam), so the sandbox makes no
/// update traffic. The signature state is recorded through <c>VERSION</c>.</item>
/// <item>Hardening: non-root user, read-only root filesystem, uid-owned tmpfs only, all capabilities
/// dropped, no-new-privileges, memory/CPU/pid limits, and no host mounts.</item>
/// <item>Network: the scanner has its own Docker network (not shared with storage). It is an ordinary bridge,
/// so egress is NOT blocked locally (published ports do not work on internal networks); production needs an
/// egress-deny policy. clamd is published on loopback only. Uploaded bytes are streamed to clamd (INSTREAM); they are
/// never written to disk by the spike and never executed.</item>
/// </list>
/// </summary>
public sealed class ClamAvFixture : IAsyncLifetime
{
    public const string Image = "clamav/clamav:1.5.5-debian@sha256:5d5e5c417136d53eb326985c8cb7b39427e8cd70f1d8d1ab039622d80322e7cf";
    public const int ClamdPort = 3310;
    public const long MemoryLimitBytes = 2L * 1024 * 1024 * 1024;
    public const int MaxRecursion = 8;
    public const int MaxFiles = 50;
    public static readonly TimeSpan MaxScanTime = TimeSpan.FromSeconds(60);
    /// <summary>
    /// Server-side bounds in addition to the client's own. Every limit must ALERT when hit: by default clamd
    /// stops scanning at a limit and still answers "stream: OK" (security review H1).
    /// </summary>
    public static readonly string ClamdConfig = string.Join('\n', [
        "Foreground yes",
        "TCPSocket 3310",
        "TCPAddr 0.0.0.0",
        "DatabaseDirectory /var/lib/clamav",
        "LogFile /var/log/clamav/clamd.log",
        "LogTime yes",
        "StreamMaxLength 30M",
        "MaxScanSize 30M",
        "MaxFileSize 26M",
        $"MaxRecursion {MaxRecursion}",
        $"MaxFiles {MaxFiles}",
        $"MaxScanTime {(int)MaxScanTime.TotalMilliseconds}",
        "AlertExceedsMax yes",
        "AlertEncrypted yes",
        "AlertEncryptedArchive yes",
        "AlertEncryptedDoc yes",
        "AlertBrokenExecutables yes",
    ]);

    private const string TmpfsOptions = "uid=1000,gid=1000,noexec,nosuid,nodev,size=64m";
    private const string ClamavUser = "1000:1000";

    private readonly INetwork _network = new NetworkBuilder().WithName($"d01-scanner-{Guid.NewGuid():N}").Build();
    private IContainer _container = null!;

    /// <summary>Builds a NEW container instance (a failed start is never reused; see tests/Shared).</summary>
    private IContainer BuildContainer() =>
        new ContainerBuilder(Image)
            .WithNetwork(_network)
            // The image's /init-unprivileged ignores CLAMD_CONF_* overrides and its default clamd.conf has no
            // limits or alerts, so the fixture owns the whole config: written to a uid-owned tmpfs, then clamd
            // is exec'd with it (non-root, read-only rootfs). freshclam never starts (no update traffic).
            .WithEnvironment("DOCRELAY_CLAMD_CONF", ClamdConfig)
            .WithEntrypoint("/bin/sh", "-c", "printf '%s\\n' \"$DOCRELAY_CLAMD_CONF\" > /tmp/clamd.conf && exec clamd --foreground --config-file=/tmp/clamd.conf")
            .WithPortBinding(ClamdPort, assignRandomHostPort: true)
            .WithCreateParameterModifier(parameters =>
            {
                parameters.User = ClamavUser;
                var host = parameters.HostConfig ?? throw new InvalidOperationException("Testcontainers did not provide a HostConfig.");
                host.ReadonlyRootfs = true;
                host.CapDrop = ["ALL"];
                host.SecurityOpt = ["no-new-privileges"];
                host.Memory = MemoryLimitBytes;
                host.NanoCPUs = 1_000_000_000;
                host.PidsLimit = 64;
                host.Tmpfs = new Dictionary<string, string>
                {
                    ["/tmp"] = TmpfsOptions,
                    ["/run/clamav"] = TmpfsOptions,
                    ["/var/log/clamav"] = TmpfsOptions,
                    ["/var/lock"] = TmpfsOptions,
                };
                foreach (var binding in host.PortBindings.Values.SelectMany(b => b))
                {
                    binding.HostIP = "127.0.0.1";
                }
            })
            // clamd binds its TCP socket only after the signature databases are loaded.
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(ClamdPort))
            .Build();

    public string Host => "127.0.0.1";

    public int Port => _container.GetMappedPublicPort(ClamdPort);

    public string ContainerId => _container.Id;

    public async ValueTask InitializeAsync()
    {
        await _network.CreateAsync();
        _container = await TransientPortPublicationRetry.StartAsync("ClamAV", BuildContainer, c => c.StartAsync());
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // Null when the container never started (the start error is what xUnit reports).
            if (_container is not null)
            {
                await _container.DisposeAsync();
            }
        }
        finally
        {
            await _network.DisposeAsync();
        }
    }
}
