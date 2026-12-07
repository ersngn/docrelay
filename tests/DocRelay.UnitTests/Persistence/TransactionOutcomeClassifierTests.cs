using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocRelay.UnitTests.Persistence;

/// <summary>
/// P1-D.2 (TB-01, TB-15): the outcome classification rules of both transaction executors, without a database. Each rule
/// is pinned by its inputs (the step, the kind of failure, whether the session survived); an input no rule matches is
/// the unknown class, never a success and never a "not committed" claim.
/// </summary>
public sealed class TransactionOutcomeClassifierTests
{
    private static PostgresException Server(string sqlState, string invariantSeverity = "ERROR", string severity = "ERROR") =>
        new("synthetic server message", severity, invariantSeverity, sqlState);

    private static NpgsqlException ProviderTimeout() => new("synthetic timeout", new TimeoutException());

    private static NpgsqlException Transport() => new("synthetic transport failure", new IOException("reset"));

    public static TheoryData<string, Exception, bool, bool, int> CommitFailures() => new()
    {
        // rule, error, open before the execute call, session open afterwards, expected class
        { "3: the probe found the transaction aborted", Server(PostgresErrorCodes.InFailedSqlTransaction), true, true, 3 },
        { "4: a server error at COMMIT, session intact", Server("P0001"), true, true, 4 },
        { "4: a constraint error at COMMIT, session intact", Server(PostgresErrorCodes.ForeignKeyViolation), true, true, 4 },
        { "4: a query cancelled by the server, session intact", Server(PostgresErrorCodes.QueryCanceled), true, true, 4 },
        { "4: the provider's timeout answered by the server", ProviderTimeout(), true, true, 4 },
        { "5: the connection was not open before the batch was sent", new InvalidOperationException("Connection is not open"), false, false, 5 },
        { "5: not open before, whatever the error says", Server("P0001"), false, true, 5 },
        { "6: the session ended by the server (FATAL)", Server(PostgresErrorCodes.AdminShutdown, "FATAL", "FATAL"), true, false, 6 },
        { "6: FATAL counts even while the connection object still reports open", Server(PostgresErrorCodes.AdminShutdown, "FATAL", "FATAL"), true, true, 6 },
        { "6: PANIC", Server("XX000", "PANIC", "PANIC"), true, true, 6 },
        { "6: the transaction timeout ended the session", Server("25P04", "FATAL", "FATAL"), true, false, 6 },
        { "6: a transport failure", Transport(), true, false, 6 },
        { "6: the provider's timeout without an answer (connection broken)", ProviderTimeout(), true, false, 6 },
        { "6: an aborted-transaction error on a lost session proves nothing", Server(PostgresErrorCodes.InFailedSqlTransaction), true, false, 6 },
        { "6: a server error on a lost session proves nothing", Server("P0001"), true, false, 6 },
        { "9: a refusal of the provider with the session intact", new InvalidOperationException("an operation is in progress"), true, true, 9 },
        { "9: a provider failure that is no timeout, session intact", new NpgsqlException("synthetic"), true, true, 9 },
        { "9: a server message of an unknown severity, session intact", Server("P0001", "WARNING", "WARNING"), true, true, 9 },
        { "9: an unrelated exception, session intact", new NotSupportedException("synthetic"), true, true, 9 },
    };

    /// <summary>TB-01: every rule of a failed commit step, and inputs no rule matches.</summary>
    [Theory]
    [MemberData(nameof(CommitFailures))]
    public void A_failed_commit_step_is_classified_by_its_rule(string rule, Exception error, bool openBefore, bool openAfter, int expected)
    {
        _ = rule;
        Assert.Equal((TransactionOutcomeClass)expected, TransactionOutcomeClassifier.CommitFailed(openBefore, error, openAfter, ownershipProbed: false));
    }

    /// <summary>The ownership probe's SQLSTATE is an ownership violation only when the batch carried that probe and the
    /// session survived; an aborted transaction is still the refusal, and without the probe the same SQLSTATE is an
    /// ordinary server rejection.</summary>
    [Fact]
    public void The_ownership_probes_error_is_an_ownership_violation_only_when_the_probe_was_sent()
    {
        var probe = Server(PostgresErrorCodes.DivisionByZero);

        Assert.Equal(TransactionOutcomeClass.OwnershipViolation, TransactionOutcomeClassifier.CommitFailed(true, probe, sessionOpen: true, ownershipProbed: true));
        Assert.Equal(TransactionOutcomeClass.ServerRejectedCommit, TransactionOutcomeClassifier.CommitFailed(true, probe, sessionOpen: true, ownershipProbed: false));
        Assert.Equal(TransactionOutcomeClass.AmbiguousCommit, TransactionOutcomeClassifier.CommitFailed(true, probe, sessionOpen: false, ownershipProbed: true));
        Assert.Equal(TransactionOutcomeClass.AbortedRefusal,
            TransactionOutcomeClassifier.CommitFailed(true, Server(PostgresErrorCodes.InFailedSqlTransaction), sessionOpen: true, ownershipProbed: true));
        Assert.Equal(TransactionOutcomeClass.ServerRejectedCommit, TransactionOutcomeClassifier.CommitFailed(true, Server("P0001"), sessionOpen: true, ownershipProbed: true));
    }

    /// <summary>TB-01: a commit batch the provider refused to construct is an ownership violation while the connection is
    /// open, and a lost connection otherwise.</summary>
    [Fact]
    public void A_commit_batch_that_could_not_be_constructed_is_an_ownership_violation_only_on_an_open_connection()
    {
        Assert.Equal(TransactionOutcomeClass.OwnershipViolation, TransactionOutcomeClassifier.CommitNotConstructed(sessionOpen: true));
        Assert.Equal(TransactionOutcomeClass.ConnectionLossBeforeCommit, TransactionOutcomeClassifier.CommitNotConstructed(sessionOpen: false));
    }

    /// <summary>A failed rollback is a lost connection when the session is gone. On an open connection, the provider
    /// refusing it client-side means the transaction was ended behind the executor, but only while no commit batch was
    /// started; every other failure is the unknown class. It is never a confirmed rollback.</summary>
    [Fact]
    public void A_failed_rollback_is_classified_by_the_session_the_refusal_and_whether_a_commit_was_started()
    {
        var refused = new InvalidOperationException("This NpgsqlTransaction has completed");

        Assert.Equal(TransactionOutcomeClass.ConnectionLossBeforeCommit, TransactionOutcomeClassifier.RollbackFailed(Transport(), sessionOpen: false, commitStarted: false));
        Assert.Equal(TransactionOutcomeClass.ConnectionLossBeforeCommit, TransactionOutcomeClassifier.RollbackFailed(refused, sessionOpen: false, commitStarted: false));
        Assert.Equal(TransactionOutcomeClass.ConnectionLossBeforeCommit,
            TransactionOutcomeClassifier.RollbackFailed(Server(PostgresErrorCodes.AdminShutdown, "FATAL", "FATAL"), sessionOpen: true, commitStarted: false));
        Assert.Equal(TransactionOutcomeClass.OwnershipViolation, TransactionOutcomeClassifier.RollbackFailed(refused, sessionOpen: true, commitStarted: false));
        // After a commit batch ran, the same refusal also follows a COMMIT the server rejected: it proves nothing.
        Assert.Equal(TransactionOutcomeClass.Unknown, TransactionOutcomeClassifier.RollbackFailed(refused, sessionOpen: true, commitStarted: true));
        // Only the provider's own client-side refusal counts, not a provider exception on an open connection.
        Assert.Equal(TransactionOutcomeClass.Unknown, TransactionOutcomeClassifier.RollbackFailed(ProviderTimeout(), sessionOpen: true, commitStarted: false));
        Assert.Equal(TransactionOutcomeClass.Unknown,
            TransactionOutcomeClassifier.RollbackFailed(new NpgsqlOperationInProgressException(new NpgsqlCommand("SELECT 1")), sessionOpen: true, commitStarted: false));
        Assert.Equal(TransactionOutcomeClass.Unknown, TransactionOutcomeClassifier.RollbackFailed(new ObjectDisposedException("transaction"), sessionOpen: true, commitStarted: false));
    }

    /// <summary>
    /// Every statement that stores the ownership token stores it for the transaction only (the third argument of
    /// <c>set_config</c>): a token that outlived a COMMIT would let a replacement transaction pass the probe.
    /// </summary>
    [Theory]
    [InlineData(TransactionOwnership.EstablishSql, "set_config('app.transaction_owner', $1, true)")]
    [InlineData(TenantScopeInterceptor.SetScopeAndOwnerSql, "set_config('app.transaction_owner', $2, true)")]
    [InlineData(DocRelay.BuildingBlocks.Infrastructure.ControlPlane.ControlPlaneTransaction.SetUserAndOwnerSql, "set_config('app.transaction_owner', $2, true)")]
    public void The_ownership_token_is_always_stored_transaction_locally(string statement, string expected)
    {
        Assert.Contains(expected, statement, StringComparison.Ordinal);
        Assert.DoesNotContain("false", statement, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(";", statement, StringComparison.Ordinal); // one statement: no round trip of its own
    }

    /// <summary>TB-15: the severity is read from the field that is never localized. A FATAL error whose displayed severity
    /// is translated still counts as a lost session, and a translated ERROR is still a server rejection.</summary>
    [Fact]
    public void A_localized_severity_never_changes_the_class()
    {
        var fatal = Server(PostgresErrorCodes.AdminShutdown, invariantSeverity: "FATAL", severity: "ÖLÜMCÜL");
        Assert.Equal(TransactionOutcomeClass.AmbiguousCommit, TransactionOutcomeClassifier.CommitFailed(true, fatal, sessionOpen: true, ownershipProbed: false));
        Assert.Equal("FATAL", TransactionOutcomeReport.Create(TransactionOutcomeClass.AmbiguousCommit, "p", fatal, sessionOpen: true).Severity);

        var error = Server("P0001", invariantSeverity: "ERROR", severity: "HATA");
        Assert.Equal(TransactionOutcomeClass.ServerRejectedCommit, TransactionOutcomeClassifier.CommitFailed(true, error, sessionOpen: true, ownershipProbed: false));
        Assert.Equal("ERROR", TransactionOutcomeReport.Create(TransactionOutcomeClass.ServerRejectedCommit, "p", error, sessionOpen: true).Severity);
    }

    [Theory]
    [InlineData(TransactionOutcomeClass.OwnershipViolation, LogLevel.Critical)]
    [InlineData(TransactionOutcomeClass.AmbiguousCommit, LogLevel.Error)]
    [InlineData(TransactionOutcomeClass.Unknown, LogLevel.Error)]
    [InlineData(TransactionOutcomeClass.AbortedRefusal, LogLevel.Warning)]
    [InlineData(TransactionOutcomeClass.ConnectionLossBeforeCommit, LogLevel.Warning)]
    [InlineData(TransactionOutcomeClass.ServerRejectedCommit, LogLevel.Information)]
    [InlineData(TransactionOutcomeClass.ConfirmedCommit, LogLevel.None)]
    [InlineData(TransactionOutcomeClass.ConfirmedRollback, LogLevel.None)]
    [InlineData(TransactionOutcomeClass.CleanupFailure, LogLevel.None)]
    public void Each_class_has_its_approved_level(object outcome, LogLevel level) =>
        Assert.Equal(level, TransactionOutcomeClassifier.Level((TransactionOutcomeClass)outcome));

    /// <summary>The report carries only the listed fields: no message text of the error, and a SQLSTATE or severity only
    /// in its expected shape.</summary>
    [Fact]
    public void The_report_carries_no_message_text_and_only_well_formed_codes()
    {
        const string sentinel = "sentinel-user@example.test";
        var server = new PostgresException(sentinel, "ERROR", "ERROR", "23503", detail: sentinel, hint: sentinel, constraintName: sentinel);
        var report = TransactionOutcomeReport.Create(
            TransactionOutcomeClass.ServerRejectedCommit, TransactionOutcomeReport.Phases.CommitExecution, server, sessionOpen: true);

        Assert.Equal(
            new TransactionOutcomeReport(TransactionOutcomeClass.ServerRejectedCommit, "commit execution", "PostgresException", "23503", "ERROR", "open", "none"),
            report);
        Assert.DoesNotContain(sentinel, report.ToString(), StringComparison.Ordinal);

        var odd = TransactionOutcomeReport.Create(
            TransactionOutcomeClass.Unknown, "p", new PostgresException(sentinel, sentinel, sentinel, sentinel), sessionOpen: false,
            TransactionOutcomeReport.Rollbacks.Unconfirmed);
        Assert.Equal(new TransactionOutcomeReport(TransactionOutcomeClass.Unknown, "p", "PostgresException", "none", "none", "lost", "unconfirmed"), odd);

        var noError = TransactionOutcomeReport.Create(TransactionOutcomeClass.AbortedRefusal, "p", error: null, sessionOpen: true, "confirmed");
        Assert.Equal(new TransactionOutcomeReport(TransactionOutcomeClass.AbortedRefusal, "p", "none", "none", "none", "open", "confirmed"), noError);
    }
}
