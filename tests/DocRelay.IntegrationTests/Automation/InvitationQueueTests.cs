using DocRelay.Automation.Contracts;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.GeneratedSql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Automation;

/// <summary>
/// The handoff port (N01 design §4.2, INV-6; matrix T22, S4, T33): the notification and its jobs exist if and only if the caller's change committed, once per collection and link epoch,
/// and anything but <c>Queued</c> wrote nothing.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class InvitationQueueTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private InvitationKit _k = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(InvitationQueueTests));
        _k = await InvitationKit.CreateAsync(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_k, db);

    private async Task AssertRowsAsync(long notifications)
    {
        Assert.Equal((notifications, 2 * notifications, 2 * notifications),
            (await _k.RowsAsync("automation.notifications"), await _k.RowsAsync("messaging.jobs"), await _k.RowsAsync("messaging.dispatch_queue")));
        Assert.Equal(0L, await _k.RowsAsync("messaging.outbox_messages")); // no event, and so no place for a secret there
    }

    [Fact]
    public async Task A_queued_invitation_is_one_encrypted_row_a_send_job_now_and_an_expiry_job_after_72_hours()
    {
        var queued = await _k.QueueAsync();

        await AssertRowsAsync(1);
        Assert.Equal("queued/- payload", await _k.NotificationAsync(queued.Id));
        Assert.Equal(1L, await _k.H.AdminScalarAsync("""
            SELECT count(*) FROM automation.notifications n
            JOIN messaging.jobs s ON s.resource_id = n.id AND s.job_type = 'automation.send_invitation' JOIN messaging.dispatch_queue sq ON sq.job_id = s.id
            JOIN messaging.jobs e ON e.resource_id = n.id AND e.job_type = 'automation.expire_notification' JOIN messaging.dispatch_queue eq ON eq.job_id = e.id
            WHERE n.id = $1 AND n.workspace_id = $2 AND n.collection_id = $3 AND n.kind = 'invitation' AND n.delivery_address = $4 AND n.locale = 'en'
              AND n.dedup_key = 'invitation:' || replace($3::text, '-', '') || ':1'
              AND n.payload_expires_at BETWEEN n.created_at + interval '71 hours 59 minutes' AND n.created_at + interval '72 hours'
              AND sq.lane = 'email' AND sq.max_attempts = 8 AND sq.available_at <= now() AND eq.lane = 'default' AND eq.available_at = n.payload_expires_at
              AND s.payload = '{}' AND e.payload = '{}' AND s.workspace_id = $2 AND e.workspace_id = $2
            """, queued.Id, _k.Workspace, queued.Request.CollectionId, InvitationKit.Recipient));
        Assert.Equal(0L, await _k.H.AdminScalarAsync(
            "SELECT count(*) FROM automation.notifications WHERE position(convert_to($1, 'UTF8') IN protected_payload) > 0 OR position(convert_to($2, 'UTF8') IN protected_payload) > 0",
            InvitationKit.Token, InvitationKit.Business));
        _k.AssertNothingLeaked();
    }

    /// <summary>§4.4: the payload never outlives the link.</summary>
    [Fact]
    public async Task A_link_that_ends_earlier_ends_the_payload_earlier()
    {
        var ends = DateTimeOffset.UtcNow.AddHours(3);
        var queued = await _k.QueueAsync(InvitationKit.Request() with { LinkExpiresAt = ends });

        Assert.Equal(1L, await _k.H.AdminScalarAsync("SELECT count(*) FROM automation.notifications WHERE id = $1 AND payload_expires_at = date_trunc('microseconds', $2::timestamptz)",
            queued.Id, ends));
    }

    /// <summary>T22: the caller rolls back, by its own decision or by a failure after the port returned.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nothing_remains_when_the_callers_transaction_rolls_back(bool byException)
    {
        var call = _k.InWorkspaceAsync(async (services, ct) =>
        {
            var result = await services.GetRequiredService<IInvitationNotifications>().QueueAsync(InvitationKit.Request(), ct);
            Assert.Equal(InvitationQueueStatus.Queued, result.Status);
            return byException ? throw new InvalidOperationException("the caller's later step failed") : TransactionOutcome.Rollback(true);
        });
        if (byException)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => call);
        }
        else
        {
            Assert.True(await call);
        }

        await AssertRowsAsync(0);
    }

    /// <summary>T22: without a unit of work, or without a workspace, the port fails before it touches the database.</summary>
    [Fact]
    public async Task Without_a_unit_of_work_it_throws_before_any_data_access()
    {
        await using var scope = _k.H.Api.CreateAsyncScope();
        var port = scope.ServiceProvider.GetRequiredService<IInvitationNotifications>();
        _k.Commands.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => port.QueueAsync(InvitationKit.Request(), Ct));
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_k.Workspace);
        await Assert.ThrowsAsync<InvalidOperationException>(() => port.QueueAsync(InvitationKit.Request(), Ct));

        Assert.Empty(_k.Commands.Commands);
        await AssertRowsAsync(0);
    }

    /// <summary>T22, T33, F12: without a usable key ring the answer is Unavailable; nothing is written and no key appears.</summary>
    [Fact]
    public async Task Without_a_usable_key_ring_it_is_unavailable_and_writes_nothing()
    {
        Directory.Delete(_k.Keys, recursive: true);

        Assert.Equal(new InvitationQueueResult(InvitationQueueStatus.Unavailable, null), await _k.TryQueueAsync(InvitationKit.Request()));

        await AssertRowsAsync(0);
        Assert.False(Directory.Exists(_k.Keys));
        Assert.Equal("Automation:NotificationProtection:KeyDirectory (missing or not an existing absolute path)", Assert.Single(_k.Logs.Of(47001)).Fields["Reason"]);
        Directory.CreateDirectory(_k.Keys); // for the clean-up, and the proof that no restart is needed
        Assert.Equal(InvitationQueueStatus.Queued, (await _k.TryQueueAsync(InvitationKit.Request())).Status);
    }

    /// <summary>T22, F20: a repeated key is never a success, whatever became of the first invitation; the stored one is not touched.</summary>
    [Theory]
    [InlineData("queued")]
    [InlineData("sending")]
    [InlineData("sent")]
    [InlineData("bounced")]
    [InlineData("failed")]
    public async Task A_repeated_key_is_a_duplicate_in_every_state_and_writes_nothing(string status)
    {
        var first = await _k.QueueAsync();
        await _k.H.AdminExecAsync("""
            UPDATE automation.notifications SET status = $2, protected_payload = CASE WHEN $2 IN ('queued', 'sending') THEN protected_payload END,
              sent_at = CASE WHEN $2 = 'sent' THEN now() END, last_error_code = CASE WHEN $2 IN ('bounced', 'failed') THEN 'smtp_4xx' END WHERE id = $1
            """, first.Id, status);
        var before = await _k.NotificationAsync(first.Id);

        var repeated = first.Request with { Secret = new InvitationSecret(new string('b', 43)), RecipientEmail = "other@example.test" };
        Assert.Equal(new InvitationQueueResult(InvitationQueueStatus.Duplicate, null), await _k.TryQueueAsync(repeated));

        await AssertRowsAsync(1);
        Assert.Equal(before, await _k.NotificationAsync(first.Id));
        await _k.QueueAsync(first.Request with { LinkEpoch = 2 }); // a new link is a new invitation
        await AssertRowsAsync(2);
    }

    /// <summary>T22: two callers at once. Both see no row; the unique constraint lets one commit, and the other's whole change rolls back.</summary>
    [Fact]
    public async Task Of_two_concurrent_callers_one_commits_and_the_other_rolls_back_whole()
    {
        var request = InvitationKit.Request();
        using var ready = new Barrier(2);
        async Task<InvitationQueueResult> RaceAsync() => await _k.InWorkspaceAsync(async (services, ct) =>
        {
            var probe = services.GetRequiredService<ProbeDbContext>();
            await probe.ExecuteInTenantTransactionAsync(async c =>
            {
                probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _k.Workspace, Name = "the caller's own change" });
                await probe.SaveChangesAsync(c);
            }, ct);
            await Task.Run(() => ready.SignalAndWait(TimeSpan.FromSeconds(20)), ct);
            return TransactionOutcome.Commit(await services.GetRequiredService<IInvitationNotifications>().QueueAsync(request, ct));
        });

        async Task<(InvitationQueueStatus? Status, Exception? Error)> EndAsync()
        {
            try
            {
                return ((await Task.Run(RaceAsync, Ct)).Status, null);
            }
            catch (DbUpdateException error)
            {
                return (null, error);
            }
        }

        var ended = await Task.WhenAll(EndAsync(), EndAsync());

        Assert.Single(ended, static e => e.Status == InvitationQueueStatus.Queued);
        var loser = Assert.Single(ended, static e => e.Status != InvitationQueueStatus.Queued);
        if (loser.Error is { } error)
        {
            Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
            Assert.Equal(1L, await _k.RowsAsync("tenancy_probe.parents")); // the loser's business change is gone too
        }
        else
        {
            Assert.Equal(InvitationQueueStatus.Duplicate, loser.Status); // it came late enough to see the winner's row
        }

        await AssertRowsAsync(1);
        _k.AssertNothingLeaked();
    }

    /// <summary>The key is unique per workspace: another tenant's identical ids are its own.</summary>
    [Fact]
    public async Task The_same_key_in_another_workspace_is_another_invitation()
    {
        var other = Guid.CreateVersion7();
        await _k.H.SeedWorkspaceAsync(other);
        var first = await _k.QueueAsync();

        var second = await _k.QueueAsync(first.Request, other);

        Assert.NotEqual(first.Id, second.Id);
        await AssertRowsAsync(2);
    }

    public static TheoryData<string, string> InvalidFields => new()
    {
        { "CollectionId", "empty" }, { "LinkEpoch", "-1" }, { "RecipientEmail", "sentinel@localhost" }, { "RecipientEmail", "Sentinel <sentinel@example.test>" }, { "Locale", "de" },
        { "Locale", "EN" }, { "BusinessName", " " }, { "BusinessName", "long" }, { "TimeZoneId", "Mars/Olympus" }, { "TimeZoneId", "europe/istanbul" },
        { "TimeZoneId", "Turkey Standard Time" }, { "TimeZoneId", "Europe//Istanbul" }, { "TimeZoneId", "../zoneinfo/Europe/Istanbul" }, { "TimeZoneId", "/usr/share/zoneinfo/Europe/Istanbul" },
        { "LinkExpiresAt", "past" },
    };

    /// <summary>§4.2: input that can never be sent throws with the field's name, never its value, and writes nothing.</summary>
    [Theory]
    [MemberData(nameof(InvalidFields))]
    public async Task Invalid_input_names_the_field_and_never_the_value(string field, string value)
    {
        var request = InvitationKit.Request();
        request = field switch
        {
            "CollectionId" => request with { CollectionId = Guid.Empty },
            "LinkEpoch" => request with { LinkEpoch = -1 },
            "RecipientEmail" => request with { RecipientEmail = value },
            "Locale" => request with { Locale = value },
            "BusinessName" => request with { BusinessName = value == "long" ? new string('S', 161) : value },
            "TimeZoneId" => request with { TimeZoneId = value },
            _ => request with { LinkExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
        };

        var error = await Assert.ThrowsAsync<ArgumentException>(() => _k.TryQueueAsync(request));

        Assert.Equal(field, error.ParamName);
        Assert.DoesNotContain("sentinel", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Mars", error.ToString(), StringComparison.OrdinalIgnoreCase);
        await AssertRowsAsync(0);
    }

    [Fact]
    public async Task Epoch_zero_and_a_name_of_160_characters_are_valid()
    {
        await _k.QueueAsync(InvitationKit.Request() with { LinkEpoch = 0, BusinessName = string.Concat(Enumerable.Repeat("\U0001D54F", 160)), TimeZoneId = "UTC" });
        await AssertRowsAsync(1);
    }

    /// <summary>The write of the restricted table (standards §7): exactly the granted columns, as the real role.</summary>
    [Fact]
    public async Task The_insert_lists_exactly_the_granted_columns()
    {
        _k.Commands.Clear();
        await _k.QueueAsync();

        var insert = Single(_k.Commands.Commands, "INSERT INTO automation.notifications");
        Assert.Equal(
            ["collection_id", "dedup_key", "delivery_address", "id", "kind", "last_error_code", "locale", "payload_expires_at", "protected_payload", "status", "workspace_id"],
            Sorted(InsertColumns(insert)));
    }
}
