using System.Data;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// P1-C (T-3, T-3b, T-4; T-5 runs in the serial role-drift collection): the role check of the three role-verified data
/// sources, with the real roles. Each source accepts only its own role, refuses with exactly its own message, runs its
/// own check statement, and verifies synchronous opens too. The expected role names and messages are literals owned by
/// this test, not read from production code.
/// </summary>
public sealed class RoleVerificationTests(PostgresFixture db)
{
    internal const string RuntimeRefusal =
        "Runtime database credentials must belong to the non-owner role 'docrelay_app' without SUPERUSER, " +
        "BYPASSRLS, role memberships or a preset workspace setting; refusing to open tenant connections (fail closed).";

    internal const string ControlRefusal =
        "Control-plane database credentials must belong to the non-owner role 'docrelay_control' without SUPERUSER, " +
        "BYPASSRLS, role memberships or a preset app.workspace_id / app.user_id; refusing to open connections (fail closed).";

    internal const string SchedulerRefusal =
        "Scheduler credentials must belong to the restricted role 'docrelay_scheduler' without elevated attributes, " +
        "memberships, ownership or preset settings; refusing to open scheduler connections (fail closed).";

    /// <summary>One role-verified data source as a test sees it: the factory, and what this test expects of it.</summary>
    internal sealed record Source(
        string Name,
        string Role,
        string Refusal,
        bool RefusesPresetUser,
        Func<IDatabaseEndpoints, string> OwnCredentials,
        Func<string, (NpgsqlDataSource DataSource, IDisposable Owner)> Create);

    internal static readonly Source Runtime = new(
        "runtime", "docrelay_app", RuntimeRefusal, RefusesPresetUser: false,
        static d => d.RuntimeConnectionString,
        static connectionString =>
        {
            var source = RuntimeDataSource.Create(connectionString);
            return (source.DataSource, source);
        });

    internal static readonly Source Control = new(
        "control", "docrelay_control", ControlRefusal, RefusesPresetUser: true,
        static d => d.ControlConnectionString,
        static connectionString =>
        {
            var source = ControlPlaneDataSource.Create(connectionString);
            return (source.DataSource, source);
        });

    internal static readonly Source Scheduler = new(
        "scheduler", "docrelay_scheduler", SchedulerRefusal, RefusesPresetUser: true,
        static d => d.SchedulerConnectionString,
        static connectionString =>
        {
            var source = SchedulerDataSource.Create(connectionString);
            return (source.DataSource, source);
        });

    internal static Source Named(string name) => name switch
    {
        "runtime" => Runtime,
        "control" => Control,
        "scheduler" => Scheduler,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "unknown data source"),
    };

    /// <summary>T-3: the source opens with its own role only; every other credential is refused with its message.</summary>
    [Theory]
    [InlineData("runtime")]
    [InlineData("control")]
    [InlineData("scheduler")]
    public Task A_source_opens_only_with_its_own_role_and_refuses_every_other_credential(string name) =>
        AssertCredentialMatrixAsync(db, Named(name));

    /// <summary>
    /// T-3b: each source runs its own check statement. A preset workspace setting is refused by all three. A preset user
    /// setting is refused by the control-plane and scheduler sources; the runtime source does not check it (a
    /// characterization of today's behaviour, P1-C evidence §4: aligning it would be a deliberate change).
    /// </summary>
    [Theory]
    [InlineData("runtime")]
    [InlineData("control")]
    [InlineData("scheduler")]
    public Task A_source_refuses_the_preset_settings_its_own_check_covers(string name) =>
        AssertPresetMatrixAsync(db, Named(name));

    /// <summary>T-4: a synchronous open is verified as well.</summary>
    [Theory]
    [InlineData("runtime")]
    [InlineData("control")]
    [InlineData("scheduler")]
    public void A_synchronous_open_is_verified_too(string name) => AssertSynchronousOpenIsVerified(db, Named(name));

    /// <summary>
    /// T-7 (security review F-1): fail closed. A check that answers NULL, or returns no row, is refused like a false
    /// answer, and a check that fails is never swallowed, on the asynchronous and the synchronous path. The statements
    /// are owned by this test; the shared builder runs them with the runtime role's real credentials.
    /// </summary>
    [Fact]
    public Task A_check_that_answers_null_or_nothing_or_fails_never_opens_a_connection() =>
        AssertFailClosedAsync(db, static (connectionString, verification) => RoleVerifyingDataSource.Build(
            connectionString, verification, DataSourceLimits.Pinned(HostDatabaseLimits.Api.RuntimePoolSize)));

    /// <summary>
    /// The negative control of T-7, in the suite because it needs PostgreSQL: the same checks must FAIL for a builder
    /// that accepts everything but a false answer, and for one that swallows a failing check.
    /// </summary>
    [Fact]
    public async Task The_fail_closed_checks_detect_a_builder_that_fails_open()
    {
        await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => AssertFailClosedAsync(db, static (cs, v) => FaultyBuilder(cs, v, acceptUnlessFalse: true, swallowErrors: false)));
        await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => AssertFailClosedAsync(db, static (cs, v) => FaultyBuilder(cs, v, acceptUnlessFalse: false, swallowErrors: true)));
    }

    // ---- the checks (static, so the serial role-drift collection can run T-5 through the same code) -------------------

    internal static async Task AssertCredentialMatrixAsync(IDatabaseEndpoints db, Source source)
    {
        var (own, ownOwner) = source.Create(source.OwnCredentials(db));
        using (ownOwner)
        {
            await using var connection = await own.OpenConnectionAsync(Ct);
            await using var who = new NpgsqlCommand("SELECT session_user::text", connection);
            Assert.Equal(source.Role, (string?)await who.ExecuteScalarAsync(Ct));
        }

        var switched = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Options = $"-c role={source.Role}" };
        var others = new (string Label, string ConnectionString)[]
        {
            ("runtime", db.RuntimeConnectionString),
            ("control", db.ControlConnectionString),
            ("scheduler", db.SchedulerConnectionString),
            ("mailer", db.MailerConnectionString),
            ("migrator", db.MigratorConnectionString),
            ("superuser", db.AdminConnectionString),
            ("superuser switched to the role", switched.ConnectionString),
        };
        foreach (var (label, connectionString) in others.Where(o => o.Label != source.Name))
        {
            await AssertRefusedAsync(source, connectionString, $"{label} credentials");
        }
    }

    internal static async Task AssertPresetMatrixAsync(IDatabaseEndpoints db, Source source)
    {
        var workspace = new NpgsqlConnectionStringBuilder(source.OwnCredentials(db)) { Options = $"-c app.workspace_id={Guid.CreateVersion7():D}" };
        await AssertRefusedAsync(source, workspace.ConnectionString, "a preset app.workspace_id");

        var user = new NpgsqlConnectionStringBuilder(source.OwnCredentials(db)) { Options = $"-c app.user_id={Guid.CreateVersion7():D}" };
        if (source.RefusesPresetUser)
        {
            await AssertRefusedAsync(source, user.ConnectionString, "a preset app.user_id");
            return;
        }

        var (dataSource, owner) = source.Create(user.ConnectionString);
        using (owner)
        {
            await using var connection = await dataSource.OpenConnectionAsync(Ct);
            Assert.Equal(ConnectionState.Open, connection.State); // today's behaviour: this statement has no user-setting check
        }
    }

    internal static void AssertSynchronousOpenIsVerified(IDatabaseEndpoints db, Source source)
    {
        var (admin, adminOwner) = source.Create(db.AdminConnectionString);
        using (adminOwner)
        {
            var error = Record.Exception(() =>
            {
                using var connection = admin.OpenConnection();
            });
            AssertRefusal(source, error, "superuser credentials on a synchronous open");
        }

        var (own, ownOwner) = source.Create(source.OwnCredentials(db));
        using (ownOwner)
        {
            using var connection = own.OpenConnection();
            Assert.Equal(ConnectionState.Open, connection.State);
        }
    }

    /// <summary>
    /// T-5: the check runs for every new physical connection and its result is never remembered. One data source opens;
    /// an administrator then gives the role a session default; after the pool is cleared the same data source must refuse.
    /// It changes cluster-wide role state, so only the serial role-drift collection may call it.
    /// </summary>
    internal static async Task AssertEveryPhysicalConnectionIsVerifiedAsync(PostgresFixture db, Source source)
    {
        var (dataSource, owner) = source.Create(source.OwnCredentials(db));
        using (owner)
        {
            await using (var first = await dataSource.OpenConnectionAsync(Ct))
            {
                Assert.Equal(ConnectionState.Open, first.State);
            }

            await AdminAsync(db, $"ALTER ROLE {source.Role} SET app.workspace_id = '{Guid.CreateVersion7():D}'");
            try
            {
                dataSource.Clear(); // the next open needs a new physical connection
                var error = await Record.ExceptionAsync(async () =>
                {
                    await using var second = await dataSource.OpenConnectionAsync(Ct);
                });
                AssertRefusal(source, error, "a role default set after the first open");
            }
            finally
            {
                await AdminAsync(db, $"ALTER ROLE {source.Role} RESET ALL");
                await db.RunBootstrapAsync();
            }
        }
    }

    private const string TestRefusal = "refused by the fail-closed test";

    /// <summary>Statements owned by the test. Each uses the role parameter, as the real statements do.</summary>
    private const string AnswersNull = "SELECT NULL::boolean WHERE $1::text IS NOT NULL";
    private const string AnswersNothing = "SELECT true WHERE $1::text IS NULL";
    private const string Fails = "SELECT 1 / (length($1::text) - length($1::text)) = 1";

    internal static async Task AssertFailClosedAsync(
        IDatabaseEndpoints db, Func<string, RoleVerifyingDataSource.Verification, NpgsqlDataSource> build)
    {
        foreach (var (statement, what) in new[] { (AnswersNull, "a NULL answer"), (AnswersNothing, "no row") })
        {
            await using var dataSource = build(db.RuntimeConnectionString, new RoleVerifyingDataSource.Verification("docrelay_app", statement, TestRefusal));

            var asynchronous = await Record.ExceptionAsync(async () =>
            {
                await using var connection = await dataSource.OpenConnectionAsync(Ct);
            });
            AssertTestRefusal(asynchronous, $"{what} on an asynchronous open");

            var synchronous = Record.Exception(() =>
            {
                using var connection = dataSource.OpenConnection();
            });
            AssertTestRefusal(synchronous, $"{what} on a synchronous open");
        }

        await using var failing = build(db.RuntimeConnectionString, new RoleVerifyingDataSource.Verification("docrelay_app", Fails, TestRefusal));
        var failedAsync = await Record.ExceptionAsync(async () =>
        {
            await using var connection = await failing.OpenConnectionAsync(Ct);
        });
        AssertCheckError(failedAsync, "an asynchronous open");
        var failedSync = Record.Exception(() =>
        {
            using var connection = failing.OpenConnection();
        });
        AssertCheckError(failedSync, "a synchronous open");
    }

    private static void AssertTestRefusal(Exception? error, string what)
    {
        Assert.True(error is not null, $"a connection opened with {what}");
        Assert.True(error.GetType() == typeof(InvalidOperationException), $"{what} threw {error.GetType().Name}");
        Assert.Equal(TestRefusal, error.Message);
    }

    private static void AssertCheckError(Exception? error, string what)
    {
        Assert.True(error is not null, $"a connection opened although the check failed on {what}");
        var failure = Assert.IsType<PostgresException>(error); // the check's own error, not wrapped and not replaced
        Assert.Equal(PostgresErrorCodes.DivisionByZero, failure.SqlState);
    }

    /// <summary>A deliberately wrong copy of the mechanism, for the negative control only (never production code).</summary>
    private static NpgsqlDataSource FaultyBuilder(string connectionString, RoleVerifyingDataSource.Verification verification, bool acceptUnlessFalse, bool swallowErrors)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.UsePhysicalConnectionInitializer(
            connection => Check(() =>
            {
#pragma warning disable CA2100 // a statement owned by this test
                using var command = new NpgsqlCommand(verification.CheckSql, connection);
#pragma warning restore CA2100
                command.Parameters.Add(new NpgsqlParameter { Value = verification.Role });
                return command.ExecuteScalar();
            }),
            connection =>
            {
                Check(() =>
                {
#pragma warning disable CA2100 // a statement owned by this test
                    using var command = new NpgsqlCommand(verification.CheckSql, connection);
#pragma warning restore CA2100
                    command.Parameters.Add(new NpgsqlParameter { Value = verification.Role });
                    return command.ExecuteScalar();
                });
                return Task.CompletedTask;
            });
        return builder.Build();

        void Check(Func<object?> answer)
        {
            object? verified;
            try
            {
                verified = answer();
            }
            catch (PostgresException) when (swallowErrors)
            {
                return; // the defect: a failing check is accepted
            }

            if (acceptUnlessFalse ? verified is false : verified is not true)
            {
                throw new InvalidOperationException(verification.Refusal);
            }
        }
    }

    private static async Task AssertRefusedAsync(Source source, string connectionString, string what)
    {
        var (dataSource, owner) = source.Create(connectionString);
        using (owner)
        {
            var error = await Record.ExceptionAsync(async () =>
            {
                await using var connection = await dataSource.OpenConnectionAsync(Ct);
            });
            AssertRefusal(source, error, what);
        }
    }

    private static void AssertRefusal(Source source, Exception? error, string what)
    {
        Assert.True(error is not null, $"the {source.Name} data source opened with {what}");
        Assert.True(error.GetType() == typeof(InvalidOperationException), $"the {source.Name} data source with {what} threw {error.GetType().Name}");
        Assert.Equal(source.Refusal, error.Message);
    }

    private static async Task AdminAsync(PostgresFixture db, string sql)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only statement built from a fixed role name and a generated identifier
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
    }
}
