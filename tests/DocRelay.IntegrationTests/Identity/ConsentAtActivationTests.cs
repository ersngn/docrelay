using System.Data.Common;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Application.Accounts.VerifyEmail;
using DocRelay.Identity.Infrastructure.Consent;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static DocRelay.IntegrationTests.Database.GeneratedSql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// ADR-015 Amendment A5 (I01-T02): terms acceptance and optional marketing consent at account activation, on real
/// PostgreSQL with the real <c>docrelay_control</c> role. Test names carry the rows of the approved test matrix
/// (evidence I01-T02 §3.9). The document versions are visibly synthetic configuration, never a legal text.
/// </summary>
public sealed class ConsentAtActivationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string PermissionDenied = "42501";
    private const string CheckViolation = "23514";
    private const string ForeignKeyViolation = "23503";
    private static readonly string Terms = $"terms|{IdentityHarness.TermsVersion}|accepted";
    private static readonly string Marketing = $"marketing|{IdentityHarness.MarketingVersion}|granted";

    private readonly CommandCapture _capture = new();
    private readonly ConsentInsertFault _fault = new();
    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(ConsentAtActivationTests));
        _h = IdentityHarness.Create(db, configure: services =>
        {
            services.ConfigureDbContext<IdentityModuleDbContext>(options => options.AddInterceptors(_capture, _fault));
            IdentityHarness.UnboundedAdmission(services); // the N-way activation race (T13)
        });
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private async Task<(string Email, string Token)> PendingAsync(IdentityHarness? harness = null)
    {
        harness ??= _h;
        var email = $"consent-{Guid.NewGuid():N}@example.test";
        Assert.True((await harness.RegisterAsync(email)).IsSuccess);
        return (email, Assert.Single(await harness.QueuedTokensAsync(email)));
    }

    /// <summary>Every record as <c>document|version|decision|locale</c>, read by the administrator.</summary>
    private Task<List<string>> RecordsAsync() => Admin.ColumnAsync<string>(db,
        "SELECT document || '|' || version || '|' || decision || '|' || locale FROM identity.consent_records ORDER BY document DESC, id");

    /// <summary>The account rows, the token rows and the number of records: equal before and after a refused request.</summary>
    private Task<string> SnapshotAsync() => Admin.ScalarAsync<string>(db, """
        SELECT coalesce((SELECT string_agg(u::text, ';' ORDER BY u.id) FROM identity.users u), '') || '#'
            || coalesce((SELECT string_agg(t.value, ';' ORDER BY t.user_id) FROM identity.user_tokens t), '') || '#'
            || (SELECT count(*) FROM identity.consent_records)
        """);

    private static void AssertRefused(Result<Acknowledgement> result, string field, string code)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCodes.ValidationFailed, result.Error.Code);
        Assert.Equal([new FieldError(field, code)], result.Error.FieldErrors);
    }

    // ---- T1, T2, T21: what an activation records ---------------------------------------------------------------------------

    [Fact]
    public async Task T1_T21_Activation_records_one_terms_acceptance_in_the_request_language_at_the_database_time()
    {
        var (_, token) = await PendingAsync();
        var before = await Admin.ScalarAsync<DateTime>(db, "SELECT clock_timestamp()");

        Assert.True((await _h.VerifyAsync(token, locale: "tr")).IsSuccess);

        var after = await Admin.ScalarAsync<DateTime>(db, "SELECT clock_timestamp()");
        Assert.Equal([Terms + "|tr"], await RecordsAsync());
        var recordedAt = await Admin.ScalarAsync<DateTime>(db, "SELECT recorded_at FROM identity.consent_records");
        Assert.InRange(recordedAt, before, after);
        Assert.True(await Admin.ScalarAsync<bool>(db,
            "SELECT r.user_id = u.id AND u.email_confirmed FROM identity.consent_records r CROSS JOIN identity.users u"));
    }

    [Fact]
    public async Task T2_Granted_marketing_consent_is_a_second_record_with_its_own_version()
    {
        var (_, token) = await PendingAsync();

        Assert.True((await _h.VerifyAsync(token, marketingConsent: true, marketingConsentVersion: IdentityHarness.MarketingVersion)).IsSuccess);

        Assert.Equal([Terms + "|en", Marketing + "|en"], await RecordsAsync());
    }

    [Fact]
    public async Task T1_Declined_marketing_consent_writes_no_marketing_record()
    {
        var (_, token) = await PendingAsync();

        Assert.True((await _h.VerifyAsync(token, marketingConsent: false, marketingConsentVersion: IdentityHarness.MarketingVersion)).IsSuccess);

        Assert.Equal([Terms + "|en"], await RecordsAsync());
    }

    // ---- T4, T7, T8: consent checks come before any token work and change nothing ----------------------------------------------

    [Theory]
    [InlineData("synthetic-terms-0", FieldErrorCodes.Invalid)]
    [InlineData("SYNTHETIC-TERMS-1", FieldErrorCodes.Invalid)]
    [InlineData("synthetic-terms-10", FieldErrorCodes.Invalid)]
    [InlineData("synthetic-terms-1 ", FieldErrorCodes.InvalidFormat)]
    public async Task T4_A_terms_version_other_than_the_published_one_is_refused_and_changes_nothing(string version, string code)
    {
        var (_, token) = await PendingAsync();
        var before = await SnapshotAsync();

        AssertRefused(await _h.VerifyAsync(token, termsVersion: version), "termsVersion", code);

        Assert.Equal(before, await SnapshotAsync());
        Assert.True((await _h.VerifyAsync(token)).IsSuccess); // the token was not consumed
    }

    [Fact]
    public async Task T7_A_consent_error_is_the_same_for_every_token_state_and_runs_no_identity_statement()
    {
        var (_, valid) = await PendingAsync();
        var (_, used) = await PendingAsync();
        Assert.True((await _h.VerifyAsync(used)).IsSuccess);
        string[] tokens = [valid, used, new string('A', 64), valid[..^4] + "AAAA"];
        var before = await SnapshotAsync();
        _capture.Clear();

        foreach (var token in tokens)
        {
            AssertRefused(await _h.VerifyAsync(token, termsVersion: "synthetic-terms-0"), "termsVersion", FieldErrorCodes.Invalid);
            AssertRefused(await _h.VerifyAsync(token, marketingConsent: true, marketingConsentVersion: "synthetic-marketing-0"),
                "marketingConsentVersion", FieldErrorCodes.Invalid);
        }

        Assert.Empty(_capture.Commands);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task T8_Valid_consent_with_an_invalid_token_records_nothing()
    {
        var (_, token) = await PendingAsync();
        var before = await SnapshotAsync();

        AssertRefused(await _h.VerifyAsync(token[..^4] + "AAAA", marketingConsent: true, marketingConsentVersion: IdentityHarness.MarketingVersion),
            "token", FieldErrorCodes.Invalid);

        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task T8_A_replayed_activation_adds_no_record()
    {
        var (_, token) = await PendingAsync();
        Assert.True((await _h.VerifyAsync(token)).IsSuccess);

        AssertRefused(await _h.VerifyAsync(token, marketingConsent: true, marketingConsentVersion: IdentityHarness.MarketingVersion),
            "token", FieldErrorCodes.Invalid);

        Assert.Equal([Terms + "|en"], await RecordsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task T3_The_use_case_itself_refuses_a_missing_acceptance_before_any_token_work(bool? acceptTerms)
    {
        // The request validator refuses this first; the use case must refuse it too, so that no other path (a missing
        // validator registration, another dispatcher) can confirm an account and record an acceptance that was not given.
        var (_, token) = await PendingAsync();
        var before = await SnapshotAsync();
        _capture.Clear();

        await using (var scope = _h.Services.CreateAsyncScope())
        {
            var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<VerifyEmailCommand, Acknowledgement>>();
            AssertRefused(await handler.HandleAsync(
                new VerifyEmailCommand(token, "Synthetic Owner", "owner chosen password", acceptTerms, IdentityHarness.TermsVersion, "en"), Ct),
                "acceptTerms", FieldErrorCodes.Required);
        }

        Assert.Empty(_capture.Commands);
        Assert.Equal(before, await SnapshotAsync());
        Assert.True((await _h.VerifyAsync(token)).IsSuccess); // the token was not consumed
    }

    [Fact]
    public async Task T29_A_refused_version_is_marked_by_one_value_free_warning_per_request()
    {
        var (_, token) = await PendingAsync();
        await using var closed = IdentityHarness.Create(db, settings: new Dictionary<string, string?> { [IdentityHarness.MarketingVersionSetting] = null });

        await _h.VerifyAsync(token, termsVersion: "synthetic-terms-0");
        await _h.VerifyAsync(token, marketingConsent: true, marketingConsentVersion: "synthetic-marketing-0");
        await closed.VerifyAsync(token, marketingConsent: true, marketingConsentVersion: IdentityHarness.MarketingVersion);

        var events = _h.Logs.Of(ConsentDriftLog.RefusedVersionEventId).Concat(closed.Logs.Of(ConsentDriftLog.RefusedVersionEventId)).ToList();
        Assert.Equal(["terms", "marketing", "marketing"], events.Select(static e => e.Fields["Document"]));
        Assert.All(events, e =>
        {
            Assert.Equal(LogLevel.Warning, e.Level);
            Assert.Null(e.Exception);
            Assert.Equal(["Document", "{OriginalFormat}"], e.Fields.Keys.Order(StringComparer.Ordinal));
            foreach (var value in new[] { "synthetic-terms-0", "synthetic-marketing-0", IdentityHarness.MarketingVersion, token })
            {
                Assert.DoesNotContain(value, e.Message, StringComparison.Ordinal);
            }
        });

        // A valid activation and a refused token are not version drift.
        Assert.True((await _h.VerifyAsync(token)).IsSuccess);
        AssertRefused(await _h.VerifyAsync(token), "token", FieldErrorCodes.Invalid);
        Assert.Single(_h.Logs.Of(ConsentDriftLog.RefusedVersionEventId), static e => e.Fields["Document"] == "terms");
        Assert.Equal(2, _h.Logs.Of(ConsentDriftLog.RefusedVersionEventId).Count());
    }

    // ---- T5, T22: default closed -------------------------------------------------------------------------------------------

    [Fact]
    public async Task T5_Without_a_published_terms_version_activation_is_unavailable_whatever_the_token()
    {
        var (_, token) = await PendingAsync();
        var capture = new CommandCapture();
        await using var closed = IdentityHarness.Create(db,
            settings: new Dictionary<string, string?> { [IdentityHarness.TermsVersionSetting] = null },
            configure: services => services.ConfigureDbContext<IdentityModuleDbContext>(options => options.AddInterceptors(capture)));
        var before = await SnapshotAsync();

        foreach (var candidate in new[] { token, new string('A', 64), token[..^4] + "AAAA" })
        {
            var result = await closed.VerifyAsync(candidate);
            Assert.False(result.IsSuccess);
            Assert.Equal(ErrorCodes.ServiceUnavailable, result.Error.Code);
        }

        Assert.Empty(capture.Commands);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task T22_Marketing_consent_is_refused_while_no_marketing_version_is_published_and_never_dropped_silently()
    {
        await using var closed = IdentityHarness.Create(db, settings: new Dictionary<string, string?> { [IdentityHarness.MarketingVersionSetting] = null });
        var (_, token) = await PendingAsync(closed);
        var before = await SnapshotAsync();

        AssertRefused(await closed.VerifyAsync(token, marketingConsent: true, marketingConsentVersion: IdentityHarness.MarketingVersion),
            "marketingConsent", FieldErrorCodes.Invalid);
        Assert.Equal(before, await SnapshotAsync());

        Assert.True((await closed.VerifyAsync(token, marketingConsent: false)).IsSuccess);
        Assert.Equal([Terms + "|en"], await RecordsAsync());
    }

    // ---- T10, T13, T15: the records exist exactly when the activation committed ----------------------------------------------------

    [Fact]
    public async Task T10_A_failing_consent_insert_rolls_the_whole_activation_back_and_the_token_stays_usable()
    {
        var (_, token) = await PendingAsync();
        var before = await SnapshotAsync();

        _fault.IsActive = true;
        await Assert.ThrowsAnyAsync<Exception>(() => _h.VerifyAsync(token));
        _fault.IsActive = false;

        Assert.Equal(before, await SnapshotAsync());
        Assert.True((await _h.VerifyAsync(token)).IsSuccess);
        Assert.Equal([Terms + "|en"], await RecordsAsync());
    }

    [Fact]
    public async Task T13_Concurrent_activations_of_one_account_record_exactly_one_acceptance()
    {
        var (_, token) = await PendingAsync();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Odd requests grant marketing consent, even ones decline it; all are released together.
        var requests = Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
        {
            await start.Task;
            return i % 2 == 0
                ? await _h.VerifyAsync(token)
                : await _h.VerifyAsync(token, marketingConsent: true, marketingConsentVersion: IdentityHarness.MarketingVersion);
        }, Ct)).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(requests);

        var winner = Assert.Single(Enumerable.Range(0, results.Length), i => results[i].IsSuccess);
        Assert.All(results.Where(static r => !r.IsSuccess), static r => Assert.Equal([new FieldError("token", FieldErrorCodes.Invalid)], r.Error.FieldErrors));
        // Exactly the winner's own choice: a marketing record only when the winning request granted it.
        Assert.Equal(winner % 2 == 0 ? [Terms + "|en"] : [Terms + "|en", Marketing + "|en"], await RecordsAsync());
    }

    [Fact]
    public async Task T15_Every_confirmed_account_has_a_terms_record_and_no_pending_account_has_any()
    {
        var (_, first) = await PendingAsync();
        var (_, second) = await PendingAsync();
        await PendingAsync(); // stays pending
        Assert.True((await _h.VerifyAsync(first)).IsSuccess);
        Assert.True((await _h.VerifyAsync(second, marketingConsent: true, marketingConsentVersion: IdentityHarness.MarketingVersion)).IsSuccess);
        AssertRefused(await _h.VerifyAsync(first), "token", FieldErrorCodes.Invalid);

        Assert.Equal(0L, await Admin.ScalarAsync<long>(db, """
            SELECT count(*) FROM identity.users u
            WHERE u.email_confirmed <> EXISTS (SELECT 1 FROM identity.consent_records r WHERE r.user_id = u.id AND r.document = 'terms')
            """));
        Assert.Equal(3L, await Admin.CountAsync(db, "identity.consent_records"));
    }

    // ---- T20: the statement ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task T20_The_consent_insert_lists_exactly_its_granted_columns_returns_nothing_and_follows_the_activation()
    {
        var (_, token) = await PendingAsync();
        _capture.Clear();

        Assert.True((await _h.VerifyAsync(token, marketingConsent: true, marketingConsentVersion: IdentityHarness.MarketingVersion)).IsSuccess);

        var statements = Statements(_capture.Commands).ToList();
        var inserts = statements.Where(static s => s.StartsWith("INSERT INTO identity.consent_records", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, inserts.Count);
        Assert.All(inserts, static insert =>
        {
            Assert.Equal(["decision", "document", "id", "locale", "user_id", "version"], Sorted(InsertColumns(insert)));
            Assert.DoesNotContain("RETURNING", insert, StringComparison.OrdinalIgnoreCase);
        });
        var activation = statements.FindIndex(static s => s.StartsWith("UPDATE identity.users", StringComparison.Ordinal));
        Assert.True(activation >= 0 && statements.IndexOf(inserts[0]) > activation, "the records are written after the activation statement");
    }

    // ---- T17, T18, T19: the database boundary ------------------------------------------------------------------------------------

    private static async Task<string?> SqlStateAsync(string login, string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(login);
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        try
        {
            await command.ExecuteNonQueryAsync(Ct);
            return null;
        }
        catch (PostgresException e)
        {
            return e.SqlState;
        }
    }

    private const string InsertRecord = """
        INSERT INTO identity.consent_records (id, user_id, document, version, decision, locale)
        VALUES ($1, (SELECT id FROM identity.users LIMIT 1), $2, $3, $4, $5)
        """;

    [Fact]
    public async Task T17_T19_The_control_role_can_only_insert_records_and_can_never_set_read_change_or_remove_them()
    {
        await PendingAsync();
        var control = db.ControlConnectionString;

        Assert.Equal(PermissionDenied, await SqlStateAsync(control, "SELECT count(*) FROM identity.consent_records"));
        Assert.Equal(PermissionDenied, await SqlStateAsync(control, "UPDATE identity.consent_records SET decision = 'withdrawn'"));
        Assert.Equal(PermissionDenied, await SqlStateAsync(control, "DELETE FROM identity.consent_records"));
        Assert.Equal(PermissionDenied, await SqlStateAsync(control, "TRUNCATE identity.consent_records"));
        Assert.Equal(PermissionDenied, await SqlStateAsync(control, InsertRecord + " RETURNING id", Guid.CreateVersion7(), "terms", "v1", "accepted", "en"));
        Assert.Equal(PermissionDenied, await SqlStateAsync(control,
            InsertRecord + " ON CONFLICT (id) DO UPDATE SET decision = 'withdrawn'", Guid.CreateVersion7(), "terms", "v1", "accepted", "en"));
        Assert.Equal(PermissionDenied, await SqlStateAsync(control, """
            INSERT INTO identity.consent_records (id, user_id, document, version, decision, locale, recorded_at)
            VALUES ($1, (SELECT id FROM identity.users LIMIT 1), 'terms', 'v1', 'accepted', 'en', '2000-01-01T00:00:00Z')
            """, Guid.CreateVersion7()));
        foreach (var other in new[] { db.RuntimeConnectionString, db.MailerConnectionString, db.SchedulerConnectionString })
        {
            Assert.Equal(PermissionDenied, await SqlStateAsync(other, InsertRecord, Guid.CreateVersion7(), "terms", "v1", "accepted", "en"));
        }

        // The one thing the role may do, so the refusals above are not a broken statement.
        Assert.Null(await SqlStateAsync(control, InsertRecord, Guid.CreateVersion7(), "terms", "v1", "accepted", "en"));
        Assert.True(await Admin.ScalarAsync<bool>(db, "SELECT recorded_at > now() - interval '1 minute' FROM identity.consent_records"));
    }

    [Theory]
    [InlineData("privacy", "v1", "accepted", "en", CheckViolation)]
    [InlineData("terms", "v1", "granted", "en", CheckViolation)]
    [InlineData("marketing", "v1", "accepted", "en", CheckViolation)]
    [InlineData("terms", "v1", "accepted", "de", CheckViolation)]
    [InlineData("terms", "", "accepted", "en", CheckViolation)]
    [InlineData("terms", "v 1", "accepted", "en", CheckViolation)]
    public async Task T18_The_table_refuses_malformed_records(string document, string version, string decision, string locale, string expected)
    {
        await PendingAsync();

        Assert.Equal(expected, await SqlStateAsync(db.AdminConnectionString, InsertRecord, Guid.CreateVersion7(), document, version, decision, locale));
    }

    [Fact]
    public async Task T18_The_table_refuses_an_id_that_is_not_a_version_7_uuid_and_an_unknown_account()
    {
        await PendingAsync();

        Assert.Equal(CheckViolation, await SqlStateAsync(db.AdminConnectionString, InsertRecord, Guid.NewGuid(), "terms", "v1", "accepted", "en"));
        Assert.Equal(ForeignKeyViolation, await SqlStateAsync(db.AdminConnectionString, """
            INSERT INTO identity.consent_records (id, user_id, document, version, decision, locale) VALUES ($1, $2, 'terms', 'v1', 'accepted', 'en')
            """, Guid.CreateVersion7(), Guid.CreateVersion7()));
        Assert.Null(await SqlStateAsync(db.AdminConnectionString, InsertRecord, Guid.CreateVersion7(), "marketing", "v1", "withdrawn", "tr"));
    }

    /// <summary>Fails the consent INSERT on demand (T10); every other statement runs unchanged.</summary>
    private sealed class ConsentInsertFault : DbCommandInterceptor
    {
        public bool IsActive { get; set; }

        private void ThrowIfTargeted(DbCommand command)
        {
            if (IsActive && command.CommandText.Contains("consent_records", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("synthetic consent insert failure");
            }
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ThrowIfTargeted(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            ThrowIfTargeted(command);
            return ValueTask.FromResult(result);
        }
    }
}
