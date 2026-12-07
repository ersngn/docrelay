using System.Data;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// How a transaction of one of the two executors ended (P1-D.2, ADR-015 A4.6). An internal value: it selects the
/// operational log event and chooses among behaviours that already exist. It is never returned to a caller.
/// Every class describes the executor's own transaction and its database effects only.
/// </summary>
internal enum TransactionOutcomeClass
{
    /// <summary>The commit batch returned: the server confirmed the commit.</summary>
    ConfirmedCommit = 1,

    /// <summary>A rollback outcome, or a failure before the commit, and the explicit rollback succeeded.</summary>
    ConfirmedRollback = 2,

    /// <summary>A command of the transaction failed, so PostgreSQL aborted it: not committed.</summary>
    AbortedRefusal = 3,

    /// <summary>The server answered the commit with an error (or the provider's cancel) and the session survived: not committed.</summary>
    ServerRejectedCommit = 4,

    /// <summary>The connection was lost before the commit was requested: not committed, the rollback is implicit.</summary>
    ConnectionLossBeforeCommit = 5,

    /// <summary>The commit was requested and its answer never arrived on a living session: the outcome is unknown.</summary>
    AmbiguousCommit = 6,

    /// <summary>The transaction was ended or replaced behind the executor: the effects of the earlier work are unknown.</summary>
    OwnershipViolation = 7,

    /// <summary>A protected cleanup step failed after the outcome was decided: the outcome stands.</summary>
    CleanupFailure = 8,

    /// <summary>No rule matched: handled like an ambiguous commit once the commit was requested, else like a lost connection.</summary>
    Unknown = 9,
}

/// <summary>
/// The classification rules. They use only facts that do not depend on which command of a batch an error is attributed
/// to: the step the executor was in, the kind of failure, and whether the session survived it. A rule that proves less
/// never overrides one that proves more, and anything no rule matches is <see cref="TransactionOutcomeClass.Unknown"/>.
/// </summary>
internal static class TransactionOutcomeClassifier
{
    /// <summary>The commit batch could not even be constructed (the provider refuses a transaction that is no longer active).</summary>
    internal static TransactionOutcomeClass CommitNotConstructed(bool sessionOpen) =>
        sessionOpen ? TransactionOutcomeClass.OwnershipViolation : TransactionOutcomeClass.ConnectionLossBeforeCommit;

    /// <summary>
    /// The commit batch was executed and failed. <paramref name="openBeforeExecution"/> is the connection's state read
    /// immediately before the execute call. "Not committed" is claimed only when the server reported an error (or
    /// answered the provider's cancel) <b>and</b> the session survived: the batch is one pipeline ended by one Sync, so the
    /// server then discarded or failed the COMMIT. A lost session, or a FATAL or PANIC error, proves nothing.
    /// <paramref name="ownershipProbed"/> says that the batch carried the ownership probe; its SQLSTATE then means the
    /// transaction was ended or replaced behind the executor.
    /// </summary>
    internal static TransactionOutcomeClass CommitFailed(bool openBeforeExecution, Exception error, bool sessionOpen, bool ownershipProbed)
    {
        if (!openBeforeExecution)
        {
            return TransactionOutcomeClass.ConnectionLossBeforeCommit; // the provider never sent the batch
        }

        var server = error as PostgresException;
        if (!sessionOpen || IsSessionEnding(server))
        {
            return TransactionOutcomeClass.AmbiguousCommit;
        }

        if (server is not null)
        {
            if (server.SqlState == PostgresErrorCodes.InFailedSqlTransaction)
            {
                return TransactionOutcomeClass.AbortedRefusal;
            }

            if (ownershipProbed && server.SqlState == TransactionOwnership.ViolationSqlState)
            {
                return TransactionOutcomeClass.OwnershipViolation;
            }

            return server.InvariantSeverity == "ERROR" ? TransactionOutcomeClass.ServerRejectedCommit : TransactionOutcomeClass.Unknown;
        }

        // The provider's timeout with the session intact: the server answered the provider's cancel request (57014).
        return error is NpgsqlException { InnerException: TimeoutException }
            ? TransactionOutcomeClass.ServerRejectedCommit
            : TransactionOutcomeClass.Unknown;
    }

    /// <summary>
    /// The executor's explicit rollback failed. With the session lost, the commit was never requested or was refused, so
    /// nothing was committed by the executor. On an open connection, the provider refusing the rollback itself (an
    /// <see cref="InvalidOperationException"/>, before any I/O) means the transaction is no longer active: it was ended
    /// behind the executor. That holds only while no commit batch was started for it; afterwards the same refusal also
    /// follows a COMMIT the server rejected, so it proves nothing and stays unknown.
    /// </summary>
    internal static TransactionOutcomeClass RollbackFailed(Exception error, bool sessionOpen, bool commitStarted)
    {
        if (!sessionOpen || IsSessionEnding(error as PostgresException))
        {
            return TransactionOutcomeClass.ConnectionLossBeforeCommit;
        }

        return !commitStarted && error.GetType() == typeof(InvalidOperationException) && !Mutation.Is("refused-rollback-ignored")
            ? TransactionOutcomeClass.OwnershipViolation
            : TransactionOutcomeClass.Unknown;
    }

    /// <summary>The level of the outcome event. Classes 1, 2 and 8 have no outcome event.</summary>
    internal static LogLevel Level(TransactionOutcomeClass outcome) => outcome switch
    {
        TransactionOutcomeClass.OwnershipViolation => LogLevel.Critical,
        TransactionOutcomeClass.AmbiguousCommit or TransactionOutcomeClass.Unknown => LogLevel.Error,
        TransactionOutcomeClass.AbortedRefusal or TransactionOutcomeClass.ConnectionLossBeforeCommit => LogLevel.Warning,
        TransactionOutcomeClass.ServerRejectedCommit => LogLevel.Information,
        _ => LogLevel.None,
    };

    /// <summary>Open, and not broken: the session survived. A connection that is executing or fetching is open.</summary>
    internal static bool IsOpen(NpgsqlConnection connection) => (connection.FullState & ConnectionState.Open) != 0;

    // The severity is read from the field that is never localized: a FATAL or PANIC error ends the session whatever the
    // connection object reports at that moment.
    private static bool IsSessionEnding(PostgresException? server) => server?.InvariantSeverity is "FATAL" or "PANIC";
}

/// <summary>
/// The fields of an outcome event, all non-sensitive: the class, the step, the exception's type name, the five-character
/// SQLSTATE, the severity, whether the session survived, and the state of the rollback where one was attempted. A server
/// error's message, SQL text, parameters and identifiers are never part of it, and the exception object is never logged.
/// </summary>
internal readonly record struct TransactionOutcomeReport(
    TransactionOutcomeClass Outcome, string Phase, string ErrorType, string SqlState, string Severity, string Session, string Rollback)
{
    internal const string None = "none";

    internal static class Phases
    {
        public const string BeforeCommit = "before commit";
        public const string CommitConstruction = "commit construction";
        public const string CommitExecution = "commit execution";
    }

    internal static class Rollbacks
    {
        public const string Confirmed = "confirmed";
        public const string Pending = "pending";
        public const string Unconfirmed = "unconfirmed";
    }

    internal LogLevel Level => TransactionOutcomeClassifier.Level(Outcome);

    internal static TransactionOutcomeReport Create(
        TransactionOutcomeClass outcome, string phase, Exception? error, bool sessionOpen, string rollback = None)
    {
        var server = error as PostgresException;
        return new TransactionOutcomeReport(
            outcome,
            phase,
            error?.GetType().Name ?? None,
            IsSqlState(server?.SqlState) ? server!.SqlState : None,
            server?.InvariantSeverity is "ERROR" or "FATAL" or "PANIC" ? server.InvariantSeverity : None,
            sessionOpen ? "open" : "lost",
            rollback);
    }

    // Exactly five ASCII letters or digits, so nothing else a server could put there reaches a log.
    private static bool IsSqlState(string? value) => value is { Length: 5 } && value.All(static c => char.IsAsciiLetterOrDigit(c));
}
