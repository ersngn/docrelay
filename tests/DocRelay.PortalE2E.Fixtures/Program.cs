using System.Globalization;
using System.Text.Json;
using DocRelay.Identity.Domain.Verification;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Verification;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

// I01-T02 end-to-end fixtures (see the project file). Usage, with the same configuration as the API under test
// (environment variables) plus ConnectionStrings__DocRelayE2EAdmin:
//   latest-token <email>    the token of the newest verification message queued for the address
//   message-count <email>   how many verification messages were queued for the address
//   expired-token <email>   replaces the pending account's token with a correctly signed one that expired an hour ago
//   account <email>         the account's activation state and consent records, as JSON
//   workspace-counts <email>   W01: rows of the account's workspaces (registry, memberships, settings, outbox events), as JSON
//   remove-memberships <email> W01: marks the account's memberships removed (a stand-in for W04's removal, test data only)
//   unprovision <email>     B01-T03: deletes every billing row of the workspaces the account owns (the state before the
//                           trial is provisioned; test data only)
//   drop-usage <email>      B01-T03: deletes only their usage accounts, reservations and ledger (an inconsistent state that
//                           the portal must show as unavailable, never as zero usage; test data only)
//   storage-over-limit <email>  B01-T03: sets their committed storage to the limit + 10 % (the existing-delivery bound;
//                           test data only)
//   end-trial <email>       B01-T03: ends the internal trial of every workspace the account owns (trial and period end one
//                           millisecond after the period start, so the effective status is expired; test data only)
//   add-member <email> <workspace-id> <admin|member|viewer>
//                           C01-T02: gives the account an active membership with that role in that workspace, or sets
//                           the role of its existing one (a stand-in for W04's invitations and role changes, test data only)
//   hold-membership <email> <workspace-id> <cap-seconds>
//                           C01-T03: holds that membership row FOR UPDATE in an open transaction (server-bounded by
//                           idle_in_transaction_session_timeout 20 s) and prints "locked"; waits until a session of this
//                           database is blocked by this transaction (pg_blocking_pids), prints "waiter", then holds until a
//                           "release" line arrives on stdin, at most <cap-seconds> (1-12), rolls back and prints "released"
//                           (or "released-by-cap"). Explicit synchronization for the in-progress e2e journey; it changes no
//                           data. Without a waiter within 15 s it prints "no-waiter" and fails. Longest hold: 15 s + cap (under the server bound).
// Every value printed is synthetic test data; a command fails with exit code 1 and a short reason.
var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
// It reads and rewrites verification tokens: only ever against the throwaway database of a test run, which the caller
// states explicitly.
if (configuration["DOCRELAY_E2E_THROWAWAY_DATABASE"] != "yes")
{
    return Fail("refused: set DOCRELAY_E2E_THROWAWAY_DATABASE=yes, and only for the throwaway database of a test run");
}

if (args is not ([not ("add-member" or "hold-membership"), _] or ["add-member" or "hold-membership", _, _, _]))
{
    return Fail("usage: <latest-token|message-count|expired-token|account|workspace-counts|remove-memberships|end-trial|unprovision|drop-usage|storage-over-limit> <email> | add-member <email> <workspace-id> <admin|member|viewer> | hold-membership <email> <workspace-id> <seconds>");
}

var command = args[0];
var email = args[1];

var admin = configuration.GetConnectionString("DocRelayE2EAdmin");
if (string.IsNullOrWhiteSpace(admin))
{
    return Fail("ConnectionStrings__DocRelayE2EAdmin is not set");
}

await using var connection = new NpgsqlConnection(admin);
await connection.OpenAsync();

return command switch
{
    "latest-token" => await LatestTokenAsync(),
    "message-count" => Print((await ScalarAsync<long>("""
        SELECT count(*) FROM identity.outbound_messages o JOIN identity.users u ON u.id = o.user_id
        WHERE u.normalized_email = upper($1) AND o.kind = 'email_verification'
        """, email)).ToString(CultureInfo.InvariantCulture)),
    "expired-token" => await ExpiredTokenAsync(),
    "account" => await AccountAsync(),
    "workspace-counts" => await WorkspaceCountsAsync(),
    "add-member" => await AddMemberAsync(),
    "hold-membership" => await HoldMembershipAsync(),
    "remove-memberships" => Print((await ExecuteAsync("""
        UPDATE workspace.memberships SET status = 'removed', updated_at = now()
        WHERE user_id = (SELECT id FROM identity.users WHERE normalized_email = upper($1))
        """, email)).ToString(CultureInfo.InvariantCulture)),
    "end-trial" => Print((await ExecuteAsync("""
        UPDATE billing.subscriptions SET trial_end = period_start + interval '1 millisecond', period_end = period_start + interval '1 millisecond'
        WHERE provider = 'docrelay' AND workspace_id IN (
            SELECT m.workspace_id FROM workspace.memberships m JOIN identity.users u ON u.id = m.user_id
            WHERE u.normalized_email = upper($1) AND m.role = 'owner' AND m.status = 'active')
        """, email)).ToString(CultureInfo.InvariantCulture)),
    "unprovision" => Print((await ExecuteOwnedAsync("""
        DELETE FROM billing.usage_ledger WHERE workspace_id IN (SELECT id FROM owned);
        DELETE FROM billing.usage_reservations WHERE workspace_id IN (SELECT id FROM owned);
        DELETE FROM billing.usage_accounts WHERE workspace_id IN (SELECT id FROM owned);
        DELETE FROM billing.entitlements WHERE workspace_id IN (SELECT id FROM owned);
        DELETE FROM billing.subscriptions WHERE workspace_id IN (SELECT id FROM owned)
        """, email)).ToString(CultureInfo.InvariantCulture)),
    "drop-usage" => Print((await ExecuteOwnedAsync("""
        DELETE FROM billing.usage_ledger WHERE workspace_id IN (SELECT id FROM owned);
        DELETE FROM billing.usage_reservations WHERE workspace_id IN (SELECT id FROM owned);
        DELETE FROM billing.usage_accounts WHERE workspace_id IN (SELECT id FROM owned)
        """, email)).ToString(CultureInfo.InvariantCulture)),
    "storage-over-limit" => Print((await ExecuteOwnedAsync("""
        UPDATE billing.usage_accounts a SET committed = e.storage_limit_bytes + e.storage_limit_bytes / 10
        FROM billing.entitlements e WHERE e.workspace_id = a.workspace_id AND a.dimension = 'storage_bytes' AND a.workspace_id IN (SELECT id FROM owned)
        """, email)).ToString(CultureInfo.InvariantCulture)),
    _ => Fail($"unknown command {command}"),
};

async Task<int> AddMemberAsync()
{
    if (!Guid.TryParse(args[2], out var workspaceId) || args[3] is not ("admin" or "member" or "viewer"))
    {
        return Fail("add-member needs a workspace id and one of admin, member, viewer");
    }

    var changed = await ExecuteAsync("""
        INSERT INTO workspace.memberships (id, workspace_id, user_id, role, status)
        SELECT $4, $1, u.id, $3, 'active' FROM identity.users u WHERE u.normalized_email = upper($2)
        ON CONFLICT (workspace_id, user_id) DO UPDATE SET role = excluded.role, status = 'active', version = workspace.memberships.version + 1, updated_at = now()
        """, workspaceId, email, args[3], Guid.CreateVersion7());
    return changed == 1 ? Print("1") : Fail("no such account");
}

async Task<int> HoldMembershipAsync()
{
    if (!Guid.TryParse(args[2], out var workspaceId) || !int.TryParse(args[3], CultureInfo.InvariantCulture, out var cap) || cap is < 1 or > 12)
    {
        return Fail("hold-membership needs a workspace id and a 1-12 second safety cap");
    }

    await using var transaction = await connection.BeginTransactionAsync();
    // Server-side bound: if this process stops without ending the transaction, the server ends the session (and the lock).
    await using (var bound = new NpgsqlCommand("SET LOCAL idle_in_transaction_session_timeout = '20s'", connection, transaction))
    {
        await bound.ExecuteNonQueryAsync();
    }

    int holder;
    await using (var hold = new NpgsqlCommand("""
        SELECT pg_backend_pid() FROM workspace.memberships m JOIN identity.users u ON u.id = m.user_id
        WHERE u.normalized_email = upper($1) AND m.workspace_id = $2 AND m.status = 'active'
        FOR UPDATE OF m
        """, connection, transaction))
    {
        hold.Parameters.Add(new NpgsqlParameter { Value = email });
        hold.Parameters.Add(new NpgsqlParameter { Value = workspaceId });
        if (await hold.ExecuteScalarAsync() is not int pid)
        {
            return Fail("no active membership");
        }

        holder = pid;
    }

    Console.Out.WriteLine("locked");
    await using var watcher = new NpgsqlConnection(admin);
    await watcher.OpenAsync();
    var deadline = DateTime.UtcNow.AddSeconds(15); // inside the 20 s server bound
    while (true)
    {
        // Only a session of this database that is blocked by THIS transaction counts (code and security review).
        await using var probe = new NpgsqlCommand("""
            SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND $1 = ANY(pg_blocking_pids(pid))
            """, watcher);
        probe.Parameters.Add(new NpgsqlParameter { Value = holder });
        if ((long)(await probe.ExecuteScalarAsync())! > 0)
        {
            break;
        }

        if (DateTime.UtcNow > deadline)
        {
            Console.Out.WriteLine("no-waiter");
            await transaction.RollbackAsync();
            return 1;
        }

        await Task.Delay(50);
    }

    Console.Out.WriteLine("waiter");
    // Held until the caller writes "release" (after it has observed what it waits for), at most <cap> seconds.
    var release = Task.Run(() => Console.In.ReadLine());
    var released = await Task.WhenAny(release, Task.Delay(TimeSpan.FromSeconds(cap))) == release;
    await transaction.RollbackAsync();
    Console.Out.WriteLine(released ? "released" : "released-by-cap");
    return 0;
}

async Task<int> LatestTokenAsync()
{
    await using var query = new NpgsqlCommand("""
        SELECT o.id, o.kind, o.recipient_email, o.locale, o.expires_at, o.payload
        FROM identity.outbound_messages o JOIN identity.users u ON u.id = o.user_id
        WHERE u.normalized_email = upper($1) AND o.kind = 'email_verification'
        ORDER BY o.created_at DESC, o.id DESC LIMIT 1
        """, connection);
    query.Parameters.Add(new NpgsqlParameter { Value = email });
    await using var reader = await query.ExecuteReaderAsync();
    if (!await reader.ReadAsync())
    {
        return Fail("no verification message is queued for this address");
    }

    var binding = new OutboundBinding(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4));
    var protector = new OutboundMessageProtector(Options.Create(Bind<OutboundProtectionOptions>(OutboundProtectionOptions.SectionName)));
    return Print(protector.Unprotect(binding, reader.GetFieldValue<byte[]>(5)).Token);
}

async Task<int> ExpiredTokenAsync()
{
    var accountId = await ScalarAsync<Guid?>("SELECT id FROM identity.users WHERE normalized_email = upper($1) AND NOT email_confirmed", email);
    if (accountId is not { } id)
    {
        return Fail("no pending account exists for this address");
    }

    // The database is the time authority (ADR-015 A2.4): the token expired an hour ago by its clock. Npgsql reads a
    // timestamptz as a UTC DateTime.
    var now = new DateTimeOffset(await ScalarAsync<DateTime>("SELECT clock_timestamp()"));
    var keyOptions = new VerificationTokenKeyOptions { ActiveKeyVersion = configuration.GetValue<int>($"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion") };
    foreach (var key in configuration.GetSection($"{VerificationTokenKeyOptions.SectionName}:Keys").GetChildren())
    {
        keyOptions.Keys[key.Key] = key.Value ?? "";
    }

    var issued = new VerificationTokenService(new VerificationTokenKeys(Options.Create(keyOptions)))
        .Issue(id, new IssuancePlan(now.AddHours(-2), now.AddHours(-1), [now.AddHours(-2)]));
    await using var update = new NpgsqlCommand("""
        UPDATE identity.user_tokens SET value = $2
        WHERE user_id = $1 AND login_provider = 'DocRelay' AND name = 'EmailVerification'
        """, connection);
    update.Parameters.Add(new NpgsqlParameter { Value = id });
    update.Parameters.Add(new NpgsqlParameter { Value = VerificationTokenStateCodec.Format(issued.State) });
    return await update.ExecuteNonQueryAsync() == 1 ? Print(issued.Token) : Fail("the account has no verification token row");
}

async Task<int> AccountAsync()
{
    await using var query = new NpgsqlCommand("""
        SELECT u.email_confirmed, u.password_hash IS NOT NULL, u.display_name,
               coalesce((SELECT array_agg(r.document || '|' || r.version || '|' || r.decision || '|' || r.locale ORDER BY r.document DESC)
                         FROM identity.consent_records r WHERE r.user_id = u.id), '{}')
        FROM identity.users u WHERE u.normalized_email = upper($1)
        """, connection);
    query.Parameters.Add(new NpgsqlParameter { Value = email });
    await using var reader = await query.ExecuteReaderAsync();
    if (!await reader.ReadAsync())
    {
        return Print(JsonSerializer.Serialize(new { exists = false }));
    }

    return Print(JsonSerializer.Serialize(new
    {
        exists = true,
        confirmed = reader.GetBoolean(0),
        hasPassword = reader.GetBoolean(1),
        displayName = reader.IsDBNull(2) ? null : reader.GetString(2),
        consents = reader.GetFieldValue<string[]>(3),
    }));
}

async Task<int> WorkspaceCountsAsync()
{
    await using var query = new NpgsqlCommand("""
        WITH mine AS (
            SELECT m.workspace_id FROM workspace.memberships m JOIN identity.users u ON u.id = m.user_id
            WHERE u.normalized_email = upper($1))
        SELECT (SELECT count(*) FROM workspace.workspaces WHERE id IN (SELECT workspace_id FROM mine)),
               (SELECT count(*) FROM workspace.memberships WHERE workspace_id IN (SELECT workspace_id FROM mine)),
               (SELECT count(*) FROM workspace.settings WHERE workspace_id IN (SELECT workspace_id FROM mine)),
               (SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id IN (SELECT workspace_id FROM mine)),
               (SELECT count(*) FROM workspace.creation_requests r JOIN identity.users u ON u.id = r.user_id WHERE u.normalized_email = upper($1))
        """, connection);
    query.Parameters.Add(new NpgsqlParameter { Value = email });
    await using var reader = await query.ExecuteReaderAsync();
    await reader.ReadAsync();
    return Print(JsonSerializer.Serialize(new
    {
        workspaces = reader.GetInt64(0), memberships = reader.GetInt64(1), settings = reader.GetInt64(2), events = reader.GetInt64(3), reservations = reader.GetInt64(4),
    }));
}

// Runs each statement (";"-separated) with the CTE "owned" (the account's active owner memberships, $1) in front; returns
// the rows changed by the last one. B01-T03 billing states, test data only.
async Task<int> ExecuteOwnedAsync(string statements, string address)
{
    var changed = 0;
    foreach (var statement in statements.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        changed = await ExecuteAsync($"""
            WITH owned AS (SELECT m.workspace_id AS id FROM workspace.memberships m JOIN identity.users u ON u.id = m.user_id
                           WHERE u.normalized_email = upper($1) AND m.role = 'owner' AND m.status = 'active')
            {statement}
            """, address);
    }

    return changed;
}

async Task<int> ExecuteAsync(string sql, params object[] values)
{
#pragma warning disable CA2100 // constant statements of this tool; values are bind parameters
    await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
    foreach (var value in values)
    {
        command.Parameters.Add(new NpgsqlParameter { Value = value });
    }

    return await command.ExecuteNonQueryAsync();
}

async Task<T> ScalarAsync<T>(string sql, params object[] values)
{
#pragma warning disable CA2100 // constant statements of this tool; values are bind parameters
    await using var query = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
    foreach (var value in values)
    {
        query.Parameters.Add(new NpgsqlParameter { Value = value });
    }

    var result = await query.ExecuteScalarAsync();
    return result is null or DBNull ? default! : (T)result;
}

T Bind<T>(string section)
    where T : new() => configuration.GetSection(section).Get<T>() ?? new T();

static int Print(string value)
{
    Console.Out.WriteLine(value);
    return 0;
}

static int Fail(string reason)
{
    Console.Error.WriteLine(reason);
    return 1;
}
