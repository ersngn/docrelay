using DocRelay.Automation.Contracts;
using DocRelay.Automation.Domain.Invitations;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocRelay.UnitTests.Automation;

/// <summary>The fixed rules of invitations (N01 design §4.2, §4.4) and the contract types.</summary>
public sealed class InvitationRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<string> Addresses =>
    [
        "a@example.test", "A.b+tag@Example.Test", "\"a.b\"@example.test", "a..b@example.test", ".a@example.test", "a.@example.test", "a@example..test", "a@-example.test",
        "a@example-.test", "a@example.test.", "a@.example.test", "a@exa_mple.test", "a(comment)@example.test", "<a@example.test>", "Name <a@example.test>", "a@[127.0.0.1]",
        "a@[IPv6:::1]", "a@localhost", "a@127.0.0.1", "a@xn--mnchen-3ya.test", "a@m\u00FCnchen.test", "a,b@example.test", "a;b@example.test", "a:b@example.test", "a\\b@example.test",
        "!#$%&'*+-/=?^_`{|}~@example.test", "a@b.c", "a@1.2.3", "a@example.test ", " a@example.test", "a\r\nb@example.test", "a@example.test\r\nBcc: b@example.test", "@example.test",
        "a@", "a@@example.test", "a@b@example.test", "postmaster", "group:a@example.test;", "",
    ];

    /// <summary>What the port accepts, the email sender accepts too: an invitation is never queued for an address that is refused at its send. (The sender needs no server for
    /// that decision; the port here has none, so an accepted address ends as a failed connection.)</summary>
    [Theory]
    [MemberData(nameof(Addresses))]
    public async Task An_accepted_address_is_never_refused_by_the_sender(string address)
    {
        var sender = new SmtpEmailSender(new SmtpOptions
        {
            Host = "127.0.0.1", Port = 1, Security = SmtpSecurity.None, AllowUnencryptedLoopback = true, FromAddress = "no-reply@docrelay.example.test",
            MessageIdDomain = "docrelay.example.test", TimeoutSeconds = 2,
        }, NullLogger<SmtpEmailSender>.Instance);
        var outcome = await sender.SendAsync(new EmailMessage(address, "s", "t", "<p>t</p>", Guid.CreateVersion7()), TestContext.Current.CancellationToken);

        if (InvitationRules.IsSendableAddress(address))
        {
            Assert.Equal("connection_failed", outcome.Code);
        }
        else
        {
            Assert.True(outcome.Code == "recipient_invalid" || address.Any(static c => c > 0x7E), address); // stricter only for addresses outside ASCII, as Contacts is
        }
    }

    [Theory]
    [InlineData("a@example.test", true)]
    [InlineData("A.b+tag@Example.Test", true)]
    [InlineData("a@xn--mnchen-3ya.test", true)]
    [InlineData("a@localhost", false)]
    [InlineData("a@[127.0.0.1]", false)]
    [InlineData("a@example.test.", false)]
    [InlineData("a.@example.test", false)]
    [InlineData("Name <a@example.test>", false)]
    [InlineData("a@example.test\n", false)]
    [InlineData(null, false)]
    public void An_address_is_one_plain_address_with_a_dns_domain(string? address, bool sendable) => Assert.Equal(sendable, InvitationRules.IsSendableAddress(address));

    [Fact]
    public void An_address_has_at_most_254_characters()
    {
        var domain = string.Join('.', Enumerable.Repeat(new string('b', 60), 3)) + ".test"; // 187 characters
        Assert.True(InvitationRules.IsSendableAddress(new string('a', 254 - 188) + "@" + domain));
        Assert.False(InvitationRules.IsSendableAddress(new string('a', 255 - 188) + "@" + domain));
    }

    /// <summary>§4.4: the earlier of the link's end and 72 hours, to the microsecond PostgreSQL stores.</summary>
    [Fact]
    public void The_payload_ends_with_the_link_or_after_72_hours()
    {
        Assert.Equal(Now.AddHours(72), InvitationRules.PayloadExpiresAt(Now, Now.AddDays(30)));
        Assert.Equal(Now.AddHours(1), InvitationRules.PayloadExpiresAt(Now, Now.AddHours(1).ToOffset(TimeSpan.FromHours(3))));
        Assert.Equal(Now.AddHours(1), InvitationRules.PayloadExpiresAt(Now, Now.AddHours(1).AddTicks(9)));
        Assert.Equal(TimeSpan.Zero, InvitationRules.PayloadExpiresAt(Now, Now.AddHours(1).ToOffset(TimeSpan.FromHours(3))).Offset);
    }

    [Fact]
    public void Less_than_five_minutes_is_too_late_to_send()
    {
        Assert.True(InvitationRules.MaySend(Now, Now.AddMinutes(5)));
        Assert.False(InvitationRules.MaySend(Now, Now.AddMinutes(5).AddTicks(-1)));
        Assert.False(InvitationRules.MaySend(Now, Now.AddMinutes(-1)));
    }

    [Fact]
    public void The_business_key_names_the_collection_and_the_link_epoch()
    {
        var collection = Guid.Parse("0197a000-0000-7000-8000-00000000000a");
        Assert.Equal("invitation:0197a00000007000800000000000000a:3", InvitationRules.BusinessKey(collection, 3));
        Assert.NotEqual(InvitationRules.BusinessKey(collection, 3), InvitationRules.BusinessKey(collection, 4));
    }

    [Theory]
    [InlineData(42, false)]
    [InlineData(43, true)]
    [InlineData(512, true)]
    [InlineData(513, false)]
    public void A_secret_has_43_to_512_url_safe_characters(int length, bool valid)
    {
        var token = string.Concat(Enumerable.Repeat("Ab-_9", 103))[..length];
        if (valid)
        {
            Assert.Equal("InvitationSecret { redacted }", new InvitationSecret(token).ToString());
        }
        else
        {
            Assert.DoesNotContain(token, Assert.Throws<ArgumentException>(() => new InvitationSecret(token)).ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("/")]
    [InlineData("=")]
    [InlineData(".")]
    [InlineData(" ")]
    [InlineData("\u0131")] // a letter, but not an ASCII one
    [InlineData("\n")]
    public void A_secret_holds_no_other_character(string bad) =>
        Assert.Throws<ArgumentException>(() => new InvitationSecret(new string('a', 43) + bad));

    /// <summary>Only <c>Queued</c> is success, and an answer nobody set is none.</summary>
    [Fact]
    public void No_queue_status_is_the_default_value() => Assert.DoesNotContain(default, Enum.GetValues<InvitationQueueStatus>());
}
