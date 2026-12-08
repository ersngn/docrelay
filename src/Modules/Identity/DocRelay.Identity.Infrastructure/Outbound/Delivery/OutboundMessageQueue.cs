using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;

namespace DocRelay.Identity.Infrastructure.Outbound.Delivery;

/// <summary>A row the relay claimed: the binding fields, the payload, its fence and the claim's database time.</summary>
public sealed record ClaimedOutboundMessage(
    Guid Id,
    string Kind,
    string RecipientEmail,
    string Locale,
    DateTimeOffset ExpiresAt,
    byte[] Payload,
    int KeyVersion,
    Guid LeaseToken,
    int AttemptCount,
    int MaxAttempts,
    DateTimeOffset ClaimedAt)
{
    public bool IsLastAttempt => AttemptCount >= MaxAttempts;

    public OutboundBinding Binding => new(Id, Kind, RecipientEmail, Locale, ExpiresAt);

    public override string ToString() => $"{nameof(ClaimedOutboundMessage)} {{ redacted }}";
}

/// <summary>
/// The relay's statements on <c>identity.outbound_messages</c> (ADR-015 §3 mailer lease protocol, Amendment A7), as
/// <c>docrelay_mailer</c> through <see cref="MailerDataSource"/>. Each method is <b>one autocommit statement</b> on its
/// own pooled connection: its outcome is confirmed when it returns and ambiguous when it throws; nothing retries it and no
/// transaction spans two statements or the SMTP call (the F04 scheduler pattern). Raw SQL, inventoried: the sweep and
/// the claim need a locking CTE with <c>FOR UPDATE SKIP LOCKED</c>; the mailer deliberately has no <c>DbContext</c>.
/// Finishes are fenced by id, lease token and status and return whether exactly one row changed; they need no RETURNING.
/// A finished row stays readable by the mailer until it expires (ADR-015 A7.6) but can never be updated again, so the
/// superseded check filters live statuses itself.
/// </summary>
public sealed class OutboundMessageQueue(MailerDataSource dataSource) : IOutboundMessageQueue
{
    // The reviewed statements (raw-SQL inventory RS-28..RS-31); internal so the ADR-015 §10 tests can run them inside an
    // open transaction (holding the claim's row lock).
    internal const string SweepSql = """
            WITH candidates AS (
              SELECT id FROM identity.outbound_messages
              WHERE status = 'sending' AND lease_until < now() AND attempt_count >= max_attempts
              ORDER BY lease_until, id LIMIT $1 FOR UPDATE SKIP LOCKED)
            UPDATE identity.outbound_messages o
            SET status = 'dead', lease_token = NULL, lease_until = NULL, last_error_code = 'attempts_exhausted'
            FROM candidates c WHERE o.id = c.id
            """;

    internal const string ClaimSql = """
            WITH candidate AS (
              SELECT id FROM identity.outbound_messages
              WHERE attempt_count < max_attempts AND kind = ANY($1)
                AND ((status = 'queued' AND available_at <= now()) OR (status = 'sending' AND lease_until < now()))
              ORDER BY available_at, id LIMIT 1 FOR UPDATE SKIP LOCKED)
            UPDATE identity.outbound_messages o
            SET status = 'sending', lease_token = gen_random_uuid(), lease_until = now() + $2, attempt_count = o.attempt_count + 1
            FROM candidate c WHERE o.id = c.id
            RETURNING o.id, o.kind, o.recipient_email, o.locale, o.expires_at, o.payload, o.key_version, o.lease_token,
                      o.attempt_count, o.max_attempts, now()
            """;

    internal const string HasNewerSql = """
            SELECT EXISTS (
              SELECT 1 FROM identity.outbound_messages
              WHERE kind = $2 AND recipient_email = $3 AND status IN ('queued', 'sending') AND id > $1 AND expires_at > $4)
            """;

    internal const string CompleteSql = """
            UPDATE identity.outbound_messages SET status = 'sent', sent_at = now(), lease_token = NULL, lease_until = NULL
            WHERE id = $1 AND lease_token = $2 AND status = 'sending'
            """;

    internal const string RetrySql = """
            UPDATE identity.outbound_messages
            SET status = 'queued', available_at = now() + $3, lease_token = NULL, lease_until = NULL, last_error_code = $4
            WHERE id = $1 AND lease_token = $2 AND status = 'sending' AND attempt_count < max_attempts
            """;

    internal const string DeadLetterSql = """
            UPDATE identity.outbound_messages SET status = 'dead', lease_token = NULL, lease_until = NULL, last_error_code = $3
            WHERE id = $1 AND lease_token = $2 AND status = 'sending'
            """;

    /// <summary>Moves exhausted rows whose lease expired to <c>dead</c>, at most <paramref name="batch"/>, skipping locked rows.</summary>
    public async Task<int> SweepExhaustedAsync(int batch, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(SweepSql, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = batch });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Claims the oldest eligible row of one of <paramref name="kinds"/> (the attempt cap is part of the candidate
    /// predicate, so an exhausted row never takes the slot), or returns null when there is none.
    /// </summary>
    public async Task<ClaimedOutboundMessage?> ClaimAsync(IReadOnlyList<string> kinds, TimeSpan lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(ClaimSql, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = kinds.ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = lease });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new ClaimedOutboundMessage(
            reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetFieldValue<DateTimeOffset>(4), reader.GetFieldValue<byte[]>(5), reader.GetInt32(6), reader.GetGuid(7),
            reader.GetInt32(8), reader.GetInt32(9), reader.GetFieldValue<DateTimeOffset>(10));
    }

    /// <summary>
    /// Whether a newer visible row (queued or sending, so unexpired) exists for the same kind and recipient — newer on
    /// both the UUIDv7 id and the expiry (owner decision D5). A plain read without locks.
    /// </summary>
    public async Task<bool> HasNewerAsync(ClaimedOutboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(HasNewerSql, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = message.Id });
        command.Parameters.Add(new NpgsqlParameter { Value = message.Kind });
        command.Parameters.Add(new NpgsqlParameter { Value = message.RecipientEmail });
        command.Parameters.Add(new NpgsqlParameter { Value = message.ExpiresAt });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    public Task<bool> CompleteAsync(ClaimedOutboundMessage message, CancellationToken cancellationToken) =>
        FinishAsync(CompleteSql, message, extra: [], cancellationToken);

    /// <summary>Back to <c>queued</c> after <paramref name="backoff"/>; refused (0 rows) on the last attempt.</summary>
    public Task<bool> RetryAsync(ClaimedOutboundMessage message, TimeSpan backoff, string code, CancellationToken cancellationToken) =>
        FinishAsync(RetrySql, message, [backoff, code], cancellationToken);

    public Task<bool> DeadLetterAsync(ClaimedOutboundMessage message, string code, CancellationToken cancellationToken) =>
        FinishAsync(DeadLetterSql, message, [code], cancellationToken);

    private async Task<bool> FinishAsync(string sql, ClaimedOutboundMessage message, object[] extra, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // one of this class's constant statements; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = message.Id });
        command.Parameters.Add(new NpgsqlParameter { Value = message.LeaseToken });
        foreach (var value in extra)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }
}
