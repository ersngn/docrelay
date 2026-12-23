using DocRelay.Automation.Application.Invitations;
using DocRelay.Automation.Application.Invitations.Delivery;
using DocRelay.Automation.Infrastructure.Protection;
using Microsoft.Extensions.Logging;

namespace DocRelay.UnitTests.Automation;

/// <summary>
/// The encrypted payload and its key ring (N01 design §4.4, INV-4; matrix T20, T33, S7): only the producer can create a key, and only where it may; a payload is readable for
/// its own row alone; nothing of it, and no path, reaches a log.
/// </summary>
public sealed class PayloadProtectionTests : IDisposable
{
    private const string Token = "Ab-_0123456789abcdefghijklmnopqrstuvwxyzABCDEF";

    private readonly NotificationRing _ring = new();
    private readonly NotificationBinding _binding = new(Guid.CreateVersion7(), Guid.CreateVersion7(), "invitation");
    private readonly InvitationContent _content = new(Token, "Acme Studio", new DateTimeOffset(2027, 1, 15, 17, 0, 0, TimeSpan.FromHours(3)), "Europe/Istanbul", "person@example.test", "tr",
        new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero).AddMicroseconds(123456));

    public void Dispose()
    {
        // INV-5 for both classes, at every level: no content and no directory in any event.
        Assert.All(_ring.Log.Events, static e =>
        {
            foreach (var secret in new[] { Token, "person@", "Acme", "docrelay-notification-ring" })
            {
                Assert.DoesNotContain(secret, e.Text, StringComparison.OrdinalIgnoreCase);
            }
        });
        _ring.Dispose();
    }

    private static string[] KeyFiles(string directory) => Directory.GetFiles(directory).Select(Path.GetFileName).ToArray()!;

    [Fact]
    public void A_payload_is_read_for_its_own_row_and_is_not_readable_without_the_ring()
    {
        var keys = _ring.Directory_("keys");
        var payload = _ring.Producer(keys).TryProtect(_binding, _content)!;

        var reading = _ring.Reader(keys).Read(NotificationRing.Stored(payload, _content, _binding));

        Assert.Equal((PayloadReadingStatus.Read, _content), (reading.Status, reading.Content));
        Assert.Equal(-1, payload.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(Token)));
        Assert.Equal(-1, payload.AsSpan().IndexOf("person@example.test"u8));
        Assert.Single(KeyFiles(keys)); // the designated instance created one key; the reader created none
        Assert.NotEqual(payload, _ring.Producer(keys).TryProtect(_binding, _content)); // never the same bytes twice
        Assert.Empty(_ring.Log.Events);
    }

    /// <summary>T20: whatever is changed in the row, or moved between rows, the payload is invalid and nothing is sent.</summary>
    [Fact]
    public void A_payload_of_another_row_or_an_altered_row_is_invalid()
    {
        var keys = _ring.Directory_("keys");
        var payload = _ring.Producer(keys).TryProtect(_binding, _content)!;
        var stored = NotificationRing.Stored(payload, _content, _binding);
        var reader = _ring.Reader(keys);
        var altered = new Dictionary<string, StoredInvitation>
        {
            ["workspace"] = stored with { Binding = _binding with { WorkspaceId = Guid.CreateVersion7() } },
            ["notification"] = stored with { Binding = _binding with { NotificationId = Guid.CreateVersion7() } },
            ["kind"] = stored with { Binding = _binding with { Kind = "reminder" } },
            ["address"] = stored with { RecipientEmail = "other@example.test" },
            ["address case"] = stored with { RecipientEmail = "Person@example.test" },
            ["locale"] = stored with { Locale = "en" },
            ["expiry"] = stored with { ExpiresAt = stored.ExpiresAt.AddMicroseconds(1) },
            ["one bit"] = stored with { ProtectedPayload = [.. payload[..^1], (byte)(payload[^1] ^ 1)] },
            ["cut"] = stored with { ProtectedPayload = payload[..^1] },
            ["empty"] = stored with { ProtectedPayload = [] },
            ["no payload"] = stored with { ProtectedPayload = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24] },
        };

        foreach (var (what, row) in altered)
        {
            var reading = reader.Read(row);
            Assert.True(reading is { Status: PayloadReadingStatus.Invalid, Content: null }, what);
        }

        Assert.Equal(PayloadReadingStatus.Read, reader.Read(stored).Status); // the control
        Assert.Equal(altered.Count, _ring.Log.Events.Count(static e => e is { Id: 47002, Level: LogLevel.Warning }));
    }

    /// <summary>F13: a payload whose key the ring does not hold is not invalid; it becomes readable as soon as the ring is corrected.</summary>
    [Fact]
    public void A_missing_key_is_looked_for_again_and_found_once_the_ring_holds_it()
    {
        var (right, wrong) = (_ring.Directory_("right"), _ring.Directory_("wrong"));
        var payload = _ring.Producer(right).TryProtect(_binding, _content)!;
        NotificationRing.AddKey(wrong, TimeSpan.FromDays(-1), TimeSpan.FromDays(30));
        var reader = _ring.Reader(wrong);
        var stored = NotificationRing.Stored(payload, _content, _binding);
        Assert.Null(reader.NotReadyReason()); // a readable ring does not prove that it is the right one

        Assert.Equal(PayloadReadingStatus.KeyUnavailable, reader.Read(stored).Status);
        File.Copy(Path.Combine(right, KeyFiles(right).Single()), Path.Combine(wrong, KeyFiles(right).Single()));

        Assert.Equal(PayloadReadingStatus.Read, reader.Read(stored).Status); // the second look, not the next minute
        Assert.Empty(_ring.Log.Events);
    }

    /// <summary>T33, S7: an instance that may not create a key never does, and becomes ready when the designated one has.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("yes")] // only "true" is yes
    public void An_instance_without_permission_never_creates_a_key(string? generateKeys)
    {
        var keys = _ring.Directory_("keys");
        var producer = _ring.Producer(keys, generateKeys);

        Assert.Null(producer.TryProtect(_binding, _content));
        Assert.Null(producer.TryProtect(_binding, _content));
        Assert.Empty(KeyFiles(keys));
        var reported = Assert.Single(_ring.Log.Events); // once, not per call
        Assert.Equal((47001, LogLevel.Error, "Invitation emails cannot be queued: Automation:NotificationProtection:KeyDirectory (no usable key)"), reported);

        Assert.NotNull(_ring.Producer(keys).TryProtect(_binding, _content)); // the designated instance
        Assert.NotNull(producer.TryProtect(_binding, _content));             // no restart needed
        Assert.Single(KeyFiles(keys));
    }

    /// <summary>ADR-015 A8.5: a key that has ended or was revoked does not count, on either side, also when an older one is left: the framework would fall back to that one, ended or not.</summary>
    [Theory]
    [InlineData("ended")]
    [InlineData("revoked")]
    [InlineData("ended, ended")]
    [InlineData("ended, revoked")]
    public void A_ring_without_a_current_key_is_not_usable(string ring)
    {
        var keys = _ring.Directory_("keys");
        var (days, step) = (-91 * ring.Split(',').Length, 90);
        foreach (var key in ring.Split(", "))
        {
            NotificationRing.AddKey(keys, TimeSpan.FromDays(days), TimeSpan.FromDays(key == "revoked" ? 30 : days + step), key == "revoked");
            days += step;
        }

        Assert.Null(_ring.Producer(keys, "false").TryProtect(_binding, _content));
        Assert.Equal(NotificationKeyDirectory.Unusable, _ring.Reader(keys).NotReadyReason());

        Assert.NotNull(_ring.Producer(keys).TryProtect(_binding, _content)); // the designated instance creates a current one
        Assert.Null(_ring.Reader(keys).NotReadyReason());
    }

    /// <summary>The API's host stamps a new key with its own clock. A Worker whose clock is a little behind can use the key at once: a comparison with its own clock would keep the email
    /// lane closed for no reason.</summary>
    [Fact]
    public void A_new_key_is_usable_although_the_workers_clock_is_behind()
    {
        var keys = _ring.Directory_("keys");
        var payload = _ring.Producer(keys).TryProtect(_binding, _content)!;
        _ring.Clock.Advance(TimeSpan.FromSeconds(-30));
        var reader = _ring.Reader(keys);

        Assert.Null(reader.NotReadyReason());
        Assert.Equal(PayloadReadingStatus.Read, reader.Read(NotificationRing.Stored(payload, _content, _binding)).Status);
    }

    /// <summary>T15, T33, F11, F12: one damaged file makes the whole ring unreadable for the framework. That closes the lane and makes the port unavailable at every look; the reader never answers
    /// "ready" without a ring, because the lane would then use up the attempts of every waiting invitation.</summary>
    [Theory]
    [InlineData("")] // an interrupted copy
    [InlineData("<?xml version='1.0'?><key id='x")]
    public void A_damaged_key_file_closes_both_sides_at_every_look_until_it_is_gone(string damage)
    {
        var keys = _ring.Directory_("keys");
        NotificationRing.AddKey(keys, TimeSpan.FromDays(-1), TimeSpan.FromDays(30));
        var damaged = Path.Combine(keys, "key-damaged.xml");
        File.WriteAllText(damaged, damage);
        var (reader, producer) = (_ring.Reader(keys), _ring.Producer(keys, "false"));
        for (var look = 1; look <= 3; look++)
        {
            Assert.Equal(NotificationKeyDirectory.Unusable, reader.NotReadyReason());
            Assert.Null(producer.TryProtect(_binding, _content));
        }

        File.Delete(damaged);
        _ring.Clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Null(reader.NotReadyReason());
        Assert.NotNull(producer.TryProtect(_binding, _content));
    }

    /// <summary>F13: when the ring cannot be read while a payload with an unknown key arrives, nothing is known about that payload. It waits like any payload without its key; it is neither invalid
    /// nor an error that uses up its attempts.</summary>
    [Fact]
    public void A_ring_that_is_damaged_while_in_use_says_nothing_about_a_payload()
    {
        var (right, wrong) = (_ring.Directory_("right"), _ring.Directory_("wrong"));
        var stored = NotificationRing.Stored(_ring.Producer(right).TryProtect(_binding, _content)!, _content, _binding);
        NotificationRing.AddKey(wrong, TimeSpan.FromDays(-1), TimeSpan.FromDays(30));
        var reader = _ring.Reader(wrong);
        Assert.Null(reader.NotReadyReason());
        File.WriteAllText(Path.Combine(wrong, "key-damaged.xml"), "");

        Assert.Equal(PayloadReadingStatus.KeyUnavailable, reader.Read(stored).Status);
        Assert.Equal(NotificationKeyDirectory.Unusable, reader.NotReadyReason()); // and the lane is closed from here on
        Assert.Empty(_ring.Log.Events);
    }

    /// <summary>The ring's only key ends while both sides hold it. For a moment the framework then fails for every payload, and afterwards goes on from memory. A failure of the ring says nothing
    /// about the payload, which must not be thrown away as invalid. Nothing new is encrypted with the ended key, and the designated instance creates the next one at its next invitation.</summary>
    [Fact]
    public async Task A_key_that_ends_while_it_is_in_use_loses_no_payload_and_protects_no_new_one()
    {
        var keys = _ring.Directory_("keys");
        var ends = TimeSpan.FromSeconds(3);
        NotificationRing.AddKey(keys, TimeSpan.FromDays(-90), ends);
        var ended = DateTimeOffset.UtcNow + ends;
        var (reader, other, designated) = (_ring.Reader(keys), _ring.Producer(keys, "false"), _ring.Producer(keys));
        var stored = NotificationRing.Stored(other.TryProtect(_binding, _content)!, _content, _binding);
        var seen = new HashSet<PayloadReadingStatus>();
        while (DateTimeOffset.UtcNow < ended.AddSeconds(1)) // the framework reads the real clock
        {
            seen.Add(reader.Read(stored).Status);
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.DoesNotContain(PayloadReadingStatus.Invalid, seen);
        Assert.Null(other.TryProtect(_binding, _content));
        _ring.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(NotificationKeyDirectory.Unusable, reader.NotReadyReason());

        Assert.NotNull(designated.TryProtect(_binding, _content));
        Assert.Equal(2, KeyFiles(keys).Length);
        Assert.Equal(PayloadReadingStatus.Read, reader.Read(stored).Status); // the old key stays needed, and is still there
        Assert.NotNull(other.TryProtect(_binding, _content));
    }

    /// <summary>The framework keeps its keys in memory for a day, and the API must not: a payload made with a key that has been revoked meanwhile could be read by nobody. A running API looks at the
    /// directory again after a minute, like the Worker.</summary>
    [Fact]
    public void A_running_producer_leaves_a_revoked_key_within_a_minute()
    {
        var keys = _ring.Directory_("keys");
        var producer = _ring.Producer(keys, "false");
        NotificationRing.AddKey(keys, TimeSpan.FromDays(-2), TimeSpan.FromDays(30));
        Assert.NotNull(producer.TryProtect(_binding, _content));
        NotificationRing.RevokeKeys(keys);
        _ring.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(producer.TryProtect(_binding, _content));

        NotificationRing.AddKey(keys, TimeSpan.FromDays(-1), TimeSpan.FromDays(30));

        var payload = producer.TryProtect(_binding, _content)!;
        Assert.Equal(PayloadReadingStatus.Read, _ring.Reader(keys).Read(NotificationRing.Stored(payload, _content, _binding)).Status);
    }

    /// <summary>The instance that may create keys goes on doing so after it has used its ring: when its key was revoked, the next invitation gets a new one without a restart. Only the files of
    /// a lost ring are never replaced.</summary>
    [Fact]
    public void A_running_designated_producer_creates_the_next_key()
    {
        var keys = _ring.Directory_("keys");
        var producer = _ring.Producer(keys);
        Assert.NotNull(producer.TryProtect(_binding, _content));
        NotificationRing.RevokeKeys(keys);
        _ring.Clock.Advance(TimeSpan.FromMinutes(1));

        var payload = producer.TryProtect(_binding, _content)!;

        Assert.Equal(PayloadReadingStatus.Read, _ring.Reader(keys).Read(NotificationRing.Stored(payload, _content, _binding)).Status);
        Assert.Empty(_ring.Log.Events);
    }

    /// <summary>The ring in memory never refuses an invitation alone: when its key is gone, the directory is looked at once more, and a newer key that is there is used at once.</summary>
    [Fact]
    public void A_newer_key_is_used_at_once_when_the_one_in_memory_is_gone()
    {
        var keys = _ring.Directory_("keys");
        NotificationRing.AddKey(keys, TimeSpan.FromDays(-2), TimeSpan.FromDays(30));
        var first = KeyFiles(keys).Single();
        var producer = _ring.Producer(keys, "false");
        Assert.NotNull(producer.TryProtect(_binding, _content));
        NotificationRing.AddKey(keys, TimeSpan.FromDays(-1), TimeSpan.FromDays(30));
        File.Delete(Path.Combine(keys, first));

        var payload = producer.TryProtect(_binding, _content)!; // within the same minute

        Assert.Equal(PayloadReadingStatus.Read, _ring.Reader(keys).Read(NotificationRing.Stored(payload, _content, _binding)).Status);
        Assert.Empty(_ring.Log.Events);
    }

    /// <summary>The directory is a path, not an address: nothing in its name has a special meaning.</summary>
    [Theory]
    [InlineData("/", "keys")] // "$HOME/keys" where HOME is "/"
    [InlineData("", "100% keys #1 ?a=b")]
    [InlineData("", "a%20b")]
    public void A_key_directory_may_have_any_name(string prefix, string name)
    {
        var keys = prefix + _ring.Directory_(name);

        var payload = _ring.Producer(keys).TryProtect(_binding, _content);

        Assert.NotNull(payload);
        Assert.Equal(PayloadReadingStatus.Read, _ring.Reader(keys).Read(NotificationRing.Stored(payload, _content, _binding)).Status);
    }

    /// <summary>The same for a file that is damaged while the API runs: the Worker's lane is closed by then, and the caller is told.</summary>
    [Fact]
    public void A_running_producer_notices_a_damaged_ring_within_a_minute()
    {
        var keys = _ring.Directory_("keys");
        var producer = _ring.Producer(keys);
        Assert.NotNull(producer.TryProtect(_binding, _content));
        File.WriteAllText(Path.Combine(keys, "key-damaged.xml"), "");
        Assert.NotNull(producer.TryProtect(_binding, _content)); // the key in use is still good
        _ring.Clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Null(producer.TryProtect(_binding, _content));

        File.Delete(Path.Combine(keys, "key-damaged.xml"));
        Assert.NotNull(producer.TryProtect(_binding, _content));
        Assert.Single(KeyFiles(keys));
    }

    /// <summary>F12: when the directory, or the key in it, is gone, the next invitations are refused, on the designated instance too: nobody else could read them, and a new key would start a ring
    /// that the Worker does not share. When the files are back, it goes on without a restart.</summary>
    [Theory]
    [InlineData(true, NotificationKeyDirectory.Missing)]
    [InlineData(false, NotificationKeyDirectory.Unusable)]
    public void A_key_that_is_no_longer_in_the_directory_protects_nothing(bool directoryToo, string reason)
    {
        var keys = _ring.Directory_("keys");
        var producer = _ring.Producer(keys);
        Assert.NotNull(producer.TryProtect(_binding, _content));
        var volume = _ring.Path_("volume");
        Directory.Move(keys, volume);
        if (!directoryToo)
        {
            Directory.CreateDirectory(keys); // an unmounted volume leaves an empty directory
        }

        for (var call = 1; call <= 3; call++)
        {
            Assert.Null(producer.TryProtect(_binding, _content));
            _ring.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal($"Invitation emails cannot be queued: {reason}", Assert.Single(_ring.Log.Events).Text);
        Assert.Equal(!directoryToo, Directory.Exists(keys));
        Assert.Empty(directoryToo ? [] : KeyFiles(keys));

        if (!directoryToo)
        {
            Directory.Delete(keys);
        }

        Directory.Move(volume, keys);
        Assert.NotNull(producer.TryProtect(_binding, _content));
        Assert.Single(KeyFiles(keys));
    }

    /// <summary>T33: the Worker's reader never creates a key, although its own configuration asks for it here.</summary>
    [Fact]
    public void The_reader_never_creates_a_key_and_notices_a_new_one_within_seconds()
    {
        var keys = _ring.Directory_("keys");
        var reader = _ring.Reader(keys);

        Assert.Equal(NotificationKeyDirectory.Unusable, reader.NotReadyReason());
        Assert.Equal(PayloadReadingStatus.KeyUnavailable, reader.Read(NotificationRing.Stored([1], _content, _binding)).Status);
        Assert.Empty(KeyFiles(keys));

        Assert.NotNull(_ring.Producer(keys).TryProtect(_binding, _content));
        Assert.Equal(NotificationKeyDirectory.Unusable, reader.NotReadyReason()); // looked at a moment ago
        _ring.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Null(reader.NotReadyReason());

        Directory.Delete(keys, recursive: true);
        _ring.Clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Null(reader.NotReadyReason()); // a ready ring is looked at once a minute
        _ring.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(NotificationKeyDirectory.Missing, reader.NotReadyReason());
        Assert.False(Directory.Exists(keys));
    }

    [Fact]
    public void A_missing_or_relative_directory_is_refused_and_never_created()
    {
        var missing = _ring.Path_("missing");
        foreach (var directory in new[] { null, "", "  ", "keys", missing })
        {
            Assert.Null(_ring.Producer(directory).TryProtect(_binding, _content));
            Assert.Equal(NotificationKeyDirectory.Missing, _ring.Reader(directory).NotReadyReason());
        }

        Assert.False(Directory.Exists(missing));
    }

    /// <summary>T33, §4.4: a directory that another ring uses is refused on both sides, under any of its names.</summary>
    [Fact]
    public void A_directory_of_another_ring_is_refused_under_any_name()
    {
        var other = _ring.Directory_("other");
        var link = Directory.CreateSymbolicLink(_ring.Path_("link"), other).FullName;
        var parentLink = Path.Combine(Directory.CreateSymbolicLink(_ring.Path_("parent"), Path.GetDirectoryName(other)!).FullName, "other");
        foreach (var name in new[] { other, other + Path.DirectorySeparatorChar, link, parentLink, Path.Combine(other, "..", "other"), other.ToUpperInvariant() }.Where(Directory.Exists))
        {
            Assert.Null(_ring.Producer(name, "true", null, "", other).TryProtect(_binding, _content));
            Assert.Equal(NotificationKeyDirectory.Shared, _ring.Reader(name, null, other).NotReadyReason());
        }

        // The other way round: the other ring is configured under a second name.
        Assert.Null(_ring.Producer(other, "true", link).TryProtect(_binding, _content));
        Assert.Empty(KeyFiles(other));
        Assert.All(_ring.Log.Events, static e => Assert.Equal("Invitation emails cannot be queued: Automation:NotificationProtection:KeyDirectory (also configured for another key ring)", e.Text));

        Assert.NotNull(_ring.Producer(_ring.Directory_("own"), "true", other).TryProtect(_binding, _content)); // the control
    }

    /// <summary>§4.4: the framework writes purposes to its Trace log, so they hold identifiers only.</summary>
    [Fact]
    public void The_purposes_are_the_two_ids_and_the_kind() =>
        Assert.Equal([_binding.WorkspaceId.ToString("N"), _binding.NotificationId.ToString("N"), "invitation"], InvitationPayloadFormat.Purposes(_binding));
}
