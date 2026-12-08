using System.Net;

namespace DocRelay.BuildingBlocks.Infrastructure.Email;

/// <summary>How the SMTP connection is secured.</summary>
public enum SmtpSecurity
{
    /// <summary>TLS from the first byte (port 465).</summary>
    SslOnConnect,

    /// <summary>STARTTLS required (port 587); a server without it is a failure, never a downgrade.</summary>
    StartTls,

    /// <summary>
    /// No encryption: only in Development or Testing, for a loopback IP address and only when explicitly allowed (local
    /// Mailpit; ADR-015 A7.5).
    /// </summary>
    None,
}

/// <summary>
/// SMTP submission settings (section <c>Email:Smtp</c>; ADR-015 Amendment A7). Credentials come from user secrets, the
/// environment or a secret store, never from committed files. An absent <see cref="Host"/> means "no sender".
/// </summary>
public sealed class SmtpOptions
{
    public const string SectionName = "Email:Smtp";

    public string? Host { get; set; }

    public int Port { get; set; } = 587;

    public SmtpSecurity Security { get; set; } = SmtpSecurity.StartTls;

    public string? UserName { get; set; }

    public string? Password { get; set; }

    public string? FromAddress { get; set; }

    public string FromName { get; set; } = "DocRelay";

    /// <summary>The domain part of the Message-ID (<c>&lt;correlation-id@domain&gt;</c>).</summary>
    public string? MessageIdDomain { get; set; }

    /// <summary>Per-operation timeout of the SMTP client (connect, each command).</summary>
    public int TimeoutSeconds { get; set; } = 15;

    public int MaxMessageBytes { get; set; } = 256 * 1024;

    /// <summary>Permits <see cref="SmtpSecurity.None"/> for a loopback IP address (local Mailpit).</summary>
    public bool AllowUnencryptedLoopback { get; set; }

    /// <summary>In the Development environment a non-loopback host also needs this, so a real mailbox is never used by mistake.</summary>
    public bool AllowExternalHost { get; set; }

    /// <summary>A PEM root certificate trusted in addition to nothing else (Development and Testing only; local TLS tests).</summary>
    public string? TrustedCertificateAuthorityPath { get; set; }

    public override string ToString() => $"{nameof(SmtpOptions)} {{ redacted }}";

    /// <summary>The trust anchor as a certificate (PEM, certificate only), or null when the file is missing or not one.</summary>
    internal static System.Security.Cryptography.X509Certificates.X509Certificate2? LoadTrustAnchor(string path)
    {
        try
        {
            return System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(File.ReadAllText(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException
                                          or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Development or Testing, compared as the host compares environment names (case-insensitive). Anything else, an
    /// unknown or empty name included, is treated as a non-development environment.
    /// </summary>
    public static bool IsLocalEnvironment(string? environmentName) =>
        IsEnvironment(environmentName, "Development") || IsEnvironment(environmentName, "Testing");

    private static bool IsEnvironment(string? environmentName, string expected) =>
        string.Equals(environmentName, expected, StringComparison.OrdinalIgnoreCase);

    private static bool IsReadableTrustAnchor(string path)
    {
        using var anchor = LoadTrustAnchor(path);
        return anchor is not null;
    }

    /// <summary>
    /// The names of the settings that make this configuration unusable (empty when it is valid). Never a value: the result
    /// is safe to log.
    /// </summary>
    public IReadOnlyList<string> Problems(string environmentName)
    {
        if (string.IsNullOrWhiteSpace(Host))
        {
            return [nameof(Host)];
        }

        var loopbackLiteral = IPAddress.TryParse(Host, out var address) && IPAddress.IsLoopback(address);
        var problems = new List<string>();
        AddConnectionProblems(problems, loopbackLiteral, environmentName);
        AddSenderProblems(problems);
        AddLimitProblems(problems);
        return problems;
    }

    private void AddConnectionProblems(List<string> problems, bool loopbackLiteral, string environmentName)
    {
        if (Port is < 1 or > 65535)
        {
            problems.Add(nameof(Port));
        }

        // Plaintext only for the approved local setup (owner disposition, ADR-015 A7.5): Development or Testing, a loopback IP
        // literal and the explicit switch. Every other environment, unknown and empty names included, needs TLS.
        if (!Enum.IsDefined(Security)
            || (Security == SmtpSecurity.None && !(AllowUnencryptedLoopback && loopbackLiteral && IsLocalEnvironment(environmentName))))
        {
            problems.Add(nameof(Security));
        }

        var hasUser = !string.IsNullOrEmpty(UserName);
        if (hasUser != !string.IsNullOrEmpty(Password) || (hasUser && Security == SmtpSecurity.None))
        {
            problems.Add(nameof(UserName));
        }

        // Environment names compare as the host does (IHostEnvironment.IsDevelopment is case-insensitive).
        if (IsEnvironment(environmentName, "Development") && !loopbackLiteral && !AllowExternalHost)
        {
            problems.Add(nameof(AllowExternalHost));
        }

        if (!string.IsNullOrEmpty(TrustedCertificateAuthorityPath)
            && (!IsLocalEnvironment(environmentName)
                || !Path.IsPathFullyQualified(TrustedCertificateAuthorityPath) || !IsReadableTrustAnchor(TrustedCertificateAuthorityPath)))
        {
            problems.Add(nameof(TrustedCertificateAuthorityPath));
        }
    }

    private void AddSenderProblems(List<string> problems)
    {
        if (!System.Net.Mail.MailAddress.TryCreate(FromAddress, out var from) || from.Address != FromAddress || from.DisplayName.Length != 0)
        {
            problems.Add(nameof(FromAddress));
        }

        if (string.IsNullOrWhiteSpace(FromName) || FromName.Length > 64 || FromName.Any(char.IsControl))
        {
            problems.Add(nameof(FromName));
        }

        if (string.IsNullOrWhiteSpace(MessageIdDomain) || Uri.CheckHostName(MessageIdDomain) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
        {
            problems.Add(nameof(MessageIdDomain));
        }
    }

    private void AddLimitProblems(List<string> problems)
    {
        if (TimeoutSeconds is < 1 or > 60)
        {
            problems.Add(nameof(TimeoutSeconds));
        }

        if (MaxMessageBytes is < 4 * 1024 or > 10 * 1024 * 1024)
        {
            problems.Add(nameof(MaxMessageBytes));
        }
    }
}
