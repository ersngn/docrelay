using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace DocRelay.BuildingBlocks.Infrastructure.Email;

/// <summary>
/// Provider-neutral SMTP submission with MailKit (ADR-015 §8, Amendment A7). One connection per message: connect (TLS
/// from the first byte, or STARTTLS required), authenticate when credentials are configured, send once, quit. No
/// connection reuse, no internal retry, no protocol logging. Certificates are validated by MailKit's default (only
/// <see cref="SslPolicyErrors.None"/>, revocation checked); a configured trust anchor (Development and Testing only) adds
/// one custom root and nothing else.
/// <para>The outcome follows the stage the failure happened in, not the exception type alone: before or during
/// connect, TLS and authentication nothing was submitted (<see cref="SendOutcome.ServerUnavailable"/>); during the send
/// a 4xx is transient, a 5xx for the recipient or the content is permanent, a rejected sender marks the server
/// unavailable, and anything else is an interrupted submission (transient). Once the
/// final 250 arrived the outcome is <see cref="EmailSendStatus.Accepted"/>, final; a failing disconnect only logs.</para>
/// <para>What cannot have been accepted is marked (<see cref="SendOutcome.DefinitelyNotAccepted"/>, Amendment A13): every failure before the send, a 4xx
/// answer, a rejected sender, and an interruption before the server accepted the recipient, because MailKit sends no content before that, with
/// PIPELINING and CHUNKING too. An interruption after it stays uncertain, unless the server gave a definite answer (<see cref="SendOutcome.Answer"/>).</para>
/// </summary>
public sealed partial class SmtpEmailSender : IEmailSender
{
    private readonly SmtpOptions _options;
    private readonly string _host;
    private readonly string _fromAddress;
    private readonly X509Certificate2? _trustedRoot;
    private readonly ILogger<SmtpEmailSender> _logger;

    /// <summary>How long a server may take to answer QUIT. The message is accepted by then: waiting longer would only hold the caller, whatever the
    /// configured operation timeout is.</summary>
    private static readonly TimeSpan QuitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Only for options whose <see cref="SmtpOptions.Problems"/> are empty (the registration checks).</summary>
    public SmtpEmailSender(SmtpOptions options, ILogger<SmtpEmailSender> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _logger = logger;
        _host = options.Host ?? throw new ArgumentException("The SMTP host is not configured.", nameof(options));
        _fromAddress = options.FromAddress ?? throw new ArgumentException("The sender address is not configured.", nameof(options));
        _trustedRoot = string.IsNullOrEmpty(options.TrustedCertificateAuthorityPath)
            ? null
            : SmtpOptions.LoadTrustAnchor(options.TrustedCertificateAuthorityPath)
              ?? throw new ArgumentException("The trust anchor is not a readable PEM certificate.", nameof(options));
    }

    /// <summary>No address without a domain (a local mailbox of the SMTP server).</summary>
    private static readonly ParserOptions StrictAddresses = new() { AllowAddressesWithoutDomain = false };

    public bool IsConfigured => true;

    /// <summary>
    /// Only a DNS host name with at least one dot: never a domain literal such as <c>[10.0.0.5]</c> (which would make the
    /// SMTP server deliver to an address the signup chose) or a single label.
    /// </summary>
    private static bool IsDnsDomain(string domain) =>
        domain.Contains('.', StringComparison.Ordinal) && !domain.StartsWith('[') && Uri.CheckHostName(domain) == UriHostNameType.Dns;

    public async Task<SendOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!MailboxAddress.TryParse(StrictAddresses, message.To, out var recipient) || recipient.Address != message.To || !IsDnsDomain(recipient.Domain))
        {
            return SendOutcome.Permanent("recipient_invalid");
        }

        MimeMessage mime;
        try
        {
            mime = Compose(message, recipient);
            if (await MeasureAsync(mime).ConfigureAwait(false) > _options.MaxMessageBytes)
            {
                return SendOutcome.Permanent("message_too_large");
            }
        }
#pragma warning disable CA1031 // nothing was sent: a message the library cannot render is a permanent, classified outcome
        catch (Exception error)
#pragma warning restore CA1031
        {
            var errorType = error.GetType().Name;
            LogComposeFailed(_logger, errorType);
            return SendOutcome.Permanent("message_invalid");
        }

        using var client = new SmtpClient { Timeout = (int)TimeSpan.FromSeconds(_options.TimeoutSeconds).TotalMilliseconds };
        if (_trustedRoot is not null)
        {
            client.ServerCertificateValidationCallback = ValidateWithTrustedRoot;
        }

        var stage = Stage.Connect;
        var request = new Submission(mime);
        try
        {
            await client.ConnectAsync(_host, _options.Port, SocketOptions(), cancellationToken).ConfigureAwait(false);
            stage = Stage.Authenticate;
            if (!string.IsNullOrEmpty(_options.UserName))
            {
                await client.AuthenticateAsync(_options.UserName, _options.Password ?? "", cancellationToken).ConfigureAwait(false);
            }

            stage = Stage.Send;
            await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // every transport failure becomes a classified outcome; nothing of the exception leaves
        catch (Exception error)
#pragma warning restore CA1031
        {
            return Classify(stage, error, request.RecipientAccepted);
        }

        try
        {
            using var quit = new CancellationTokenSource(QuitTimeout);
            await client.DisconnectAsync(quit: true, quit.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // the message is accepted; a failing QUIT changes nothing
        catch (Exception error)
#pragma warning restore CA1031
        {
            var errorType = error.GetType().Name;
            LogDisconnectFailed(_logger, errorType);
        }

        return SendOutcome.Accepted;
    }

    private MimeMessage Compose(EmailMessage message, MailboxAddress recipient)
    {
        var mime = new MimeMessage
        {
            Subject = message.Subject,
            MessageId = $"{message.CorrelationId:D}@{_options.MessageIdDomain}",
            Body = new BodyBuilder { TextBody = message.TextBody, HtmlBody = message.HtmlBody }.ToMessageBody(),
        };
        mime.From.Add(new MailboxAddress(_options.FromName, _fromAddress));
        mime.To.Add(recipient);
        return mime;
    }

    /// <summary>In memory and bounded by the composed message; not cancellable, so cancellation is always a classified
    /// outcome of the connect or send stage, never an exception.</summary>
    private static async Task<long> MeasureAsync(MimeMessage mime)
    {
        using var stream = new MimeKit.IO.MeasuringStream();
        await mime.WriteToAsync(stream, CancellationToken.None).ConfigureAwait(false);
        return stream.Length;
    }

    private SecureSocketOptions SocketOptions() => _options.Security switch
    {
        SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
        SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
        _ => SecureSocketOptions.None,
    };

    /// <summary>Only the configured root, the host name checked, no revocation lookup for this throwaway root.</summary>
    private bool ValidateWithTrustedRoot(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
        {
            return false;
        }

        using var custom = new X509Chain();
        custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        custom.ChainPolicy.CustomTrustStore.Add(_trustedRoot!);
        if (chain is not null)
        {
            foreach (var element in chain.ChainElements)
            {
                custom.ChainPolicy.ExtraStore.Add(element.Certificate); // intermediates the server sent; trust still ends at the root
            }
        }

        custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        using var leaf = new X509Certificate2(certificate);
        return custom.Build(leaf);
    }

    private static SendOutcome Classify(Stage stage, Exception error, bool recipientAccepted) => stage switch
    {
        Stage.Connect => error switch
        {
            SslHandshakeException or System.Security.Authentication.AuthenticationException or NotSupportedException => NothingSubmitted("tls_failed"),
            SmtpCommandException => NothingSubmitted("service_unavailable"),
            _ => NothingSubmitted("connection_failed"),
        },
        Stage.Authenticate => NothingSubmitted("auth_failed"),
        _ => error switch
        {
            // The answer 530 to any command: this server takes no message without a login.
            ServiceNotAuthenticatedException or SmtpCommandException { StatusCode: SmtpStatusCode.AuthenticationRequired } => SendOutcome.Interrupted(NothingSubmitted("auth_failed")),
            SmtpCommandException { ErrorCode: SmtpErrorCode.SenderNotAccepted } => NothingSubmitted("sender_rejected"),
            SmtpCommandException command when (int)command.StatusCode is >= 400 and < 500 => SendOutcome.Transient("smtp_4xx", definitelyNotAccepted: true),
            SmtpCommandException { ErrorCode: SmtpErrorCode.RecipientNotAccepted } => SendOutcome.Permanent("recipient_rejected"),
            SmtpCommandException { ErrorCode: SmtpErrorCode.MessageNotAccepted } => SendOutcome.Permanent("message_rejected"),
            SmtpCommandException command when (int)command.StatusCode is >= 500 and < 600 => SendOutcome.Interrupted(SendOutcome.Permanent("message_rejected")), // a refused DATA
            _ => SendOutcome.Transient("submission_interrupted", definitelyNotAccepted: !recipientAccepted),
        },
    };

    /// <summary>Every message would fail now, and no server has this one.</summary>
    private static SendOutcome NothingSubmitted(string code) => SendOutcome.Transient(code, serverUnavailable: true, definitelyNotAccepted: true);

    /// <summary>The submission of one message to one recipient. It notes when the server accepted the recipient: until then no content was sent.</summary>
    private sealed class Submission(MimeMessage message) : SmtpSendRequest(message)
    {
        public bool RecipientAccepted { get; private set; }

        public override void OnRecipientAccepted(MailboxAddress mailbox, SmtpResponse response)
        {
            RecipientAccepted = true;
            base.OnRecipientAccepted(mailbox, response);
        }
    }

    private enum Stage
    {
        Connect,
        Authenticate,
        Send,
    }

    [LoggerMessage(EventId = 43011, Level = LogLevel.Information,
        Message = "SMTP disconnect failed after the message was accepted ({ErrorType}); the outcome stays accepted")]
    private static partial void LogDisconnectFailed(ILogger logger, string errorType);

    [LoggerMessage(EventId = 43013, Level = LogLevel.Warning,
        Message = "The email could not be composed ({ErrorType}); nothing was sent and the outcome is permanent")]
    private static partial void LogComposeFailed(ILogger logger, string errorType);
}
