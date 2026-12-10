using System.Net;
using System.Text;
using System.Text.Json;
using DocRelay.BuildingBlocks.Endpoints.Pagination;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Migrator;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using static DocRelay.IntegrationTests.Contacts.ContactTestKit;

namespace DocRelay.IntegrationTests.Contacts;

/// <summary>
/// Rows added after the code and security reviews (code review M-1, M-2; security review M-1..M-4, N-3): malformed and
/// oversized bodies, control characters, preconditions on archive and restore, precedence, CSRF on every mutation, the cursor
/// payload, paging at scale, pool hygiene and the upgrade path. PostgreSQL 17.8, real roles, synthetic data.
/// </summary>
public sealed class ContactHardeningTests(PostgresFixture fixture) : IAsyncLifetime
{
    private ContactTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await ContactTestKit.CreateAsync(fixture, nameof(ContactHardeningTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static async Task AssertBodyRejectedAsync(HttpResponseMessage response, string field = "body")
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await JsonAsync(response);
        Assert.Equal("VALIDATION_FAILED", problem.GetProperty("code").GetString());
        Assert.Equal(field, Assert.Single(problem.GetProperty("errors").EnumerateArray()).GetProperty("field").GetString());
    }

    // ---------- code review M-1 / security review M-2: never a 500 for client input ----------

    [Theory]
    [InlineData("""{"type":"person","displayName":"\ud800","email":"s1@example.test","locale":"tr"}""")] // lone surrogate value
    [InlineData("""{"\ud800":"x"}""")] // lone surrogate member name
    [InlineData("""{"type":"person","displayName":"\udc00x","email":"s2@example.test","locale":"tr"}""")]
    [InlineData("""{"type":{"a":{"b":{"c":{"d":1}}}}}""")] // deeper than the parser allows
    public async Task BODY_01_invalid_utf16_escapes_and_deep_documents_are_400_never_500(string json)
    {
        using var response = await _kit.CreateAsync(_kit.Owner.Browser, new RawJson(json));
        await AssertBodyRejectedAsync(response);
        Assert.Equal((0L, 0L, 0L), await _kit.EffectsAsync());
    }

    [Fact]
    public async Task BODY_02_invalid_utf8_bytes_are_400()
    {
        var bytes = Encoding.UTF8.GetBytes("""{"type":"person","displayName":"A?","email":"u@example.test","locale":"tr"}""");
        bytes[Array.IndexOf(bytes, (byte)'?')] = 0xFF;
        using var response = await _kit.CreateAsync(_kit.Owner.Browser, new RawBytes(bytes));
        await AssertBodyRejectedAsync(response);
    }

    /// <summary>Security review M-3: a large body or many members cost one bounded 400, before any authorization work.</summary>
    [Fact]
    public async Task BODY_03_oversized_bodies_and_many_unknown_members_get_one_bounded_error()
    {
        var huge = new StringBuilder("{");
        for (var i = 0; i < 10_000; i++)
        {
            huge.Append(i == 0 ? "" : ",").Append("\"a").Append(i).Append("\":0");
        }

        var outsider = await _kit.Workspaces.SignedInUserAsync(_kit.Host);
        using (var tooLarge = await _kit.CreateAsync(outsider.Browser, new RawJson(huge.Append('}').ToString())))
        {
            await AssertBodyRejectedAsync(tooLarge);
            Assert.Equal("TOO_LONG", Assert.Single((await JsonAsync(tooLarge)).GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());
        }

        var many = new StringBuilder("{");
        for (var i = 0; i < 400; i++)
        {
            many.Append(i == 0 ? "" : ",").Append("\"m").Append(i).Append("\":0");
        }

        using var unknown = await _kit.CreateAsync(outsider.Browser, new RawJson(many.Append('}').ToString()));
        await AssertBodyRejectedAsync(unknown);
        var text = await unknown.Content.ReadAsStringAsync(Ct);
        Assert.True(text.Length < 1024, $"{text.Length} bytes");
        Assert.DoesNotContain("m399", text, StringComparison.Ordinal); // member names are not echoed
    }

    // ---------- security review M-1: NUL and control characters ----------

    [Fact]
    public async Task CTRL_01_control_characters_in_external_ref_and_search_are_400_never_500()
    {
        using (var create = await _kit.CreateAsync(_kit.Owner.Browser,
            new RawJson("""{"type":"person","displayName":"A","email":"nul@example.test","locale":"tr","externalRef":"a\u0000b"}""")))
        {
            await AssertBodyRejectedAsync(create, "externalRef");
        }

        var (id, etag) = await _kit.ContactAsync();
        foreach (var value in new[] { "a\\u0000", "line\\nbreak", "esc\\u001bx" })
        {
            using var patch = await _kit.PatchAsync(_kit.Owner.Browser, id, new RawJson($$"""{"externalRef":"{{value}}"}"""), etag);
            await AssertBodyRejectedAsync(patch, "externalRef");
        }

        using (var search = await _kit.ListAsync(_kit.Owner.Browser, "?search=a%00"))
        {
            await AssertBodyRejectedAsync(search, "search");
        }

        Assert.Equal(1L, await _kit.VersionAsync(id));
    }

    // ---------- CONC-01 for archive and restore; IDEM-08; API-HDR-01 precedence; CSRF on every mutation ----------

    [Fact]
    public async Task CONC_01_IDEM_08_stale_preconditions_on_archive_and_restore_and_retries_after_a_lost_answer()
    {
        var (id, etag) = await _kit.ContactAsync();
        using (var updated = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["locale"] = "en" }, etag))
        using (var retried = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["locale"] = "en" }, etag))
        {
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            Assert.Equal((HttpStatusCode)412, retried.StatusCode); // IDEM-08: an update retried after a lost answer is 412, never a second write
            etag = ETag(updated);
        }

        using (var staleArchive = await _kit.ArchiveAsync(_kit.Owner.Browser, id, "\"v1.stale\""))
        {
            Assert.Equal("VERSION_MISMATCH", await CodeAsync(staleArchive));
        }

        var key = NewKey();
        string archivedTag;
        using (var archived = await _kit.ArchiveAsync(_kit.Owner.Browser, id, etag, key))
        using (var lost = await _kit.ArchiveAsync(_kit.Owner.Browser, id, etag, key))
        {
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
            Assert.Equal(HttpStatusCode.OK, lost.StatusCode); // IDEM-08: a same-key retry replays
            archivedTag = ETag(archived);
        }

        using (var staleRestore = await _kit.RestoreAsync(_kit.Owner.Browser, id, etag))
        {
            Assert.Equal("VERSION_MISMATCH", await CodeAsync(staleRestore));
        }

        // API-HDR-01: a missing If-Match is 428 before any replay, even for a key with a receipt.
        using (var noIfMatch = await _kit.Owner.Browser.SendAsync(HttpMethod.Post, $"{_kit.Path()}/{id:D}/archive", null,
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = key }))
        {
            Assert.Equal((HttpStatusCode)428, noIfMatch.StatusCode);
        }

        Assert.Equal(["contact.created", "contact.updated", "contact.archived"], await _kit.AuditActionsAsync(id));
        Assert.NotEqual(archivedTag, etag);
    }

    [Fact]
    public async Task API_HDR_01_csrf_precedes_authentication_and_every_mutation_checks_csrf_and_origin()
    {
        var (id, etag) = await _kit.ContactAsync();
        var anonymous = await SessionBrowser.OpenAsync(_kit.Host);
        using (var noCsrf = await anonymous.SendAsync(HttpMethod.Post, _kit.Path(), Body(email: "anon@example.test"), withCsrf: false,
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() }))
        {
            Assert.Equal("CSRF_INVALID", await CodeAsync(noCsrf));
        }

        using (var withCsrf = await anonymous.SendAsync(HttpMethod.Post, _kit.Path(), Body(email: "anon@example.test"),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, withCsrf.StatusCode);
        }

        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Patch, $"{_kit.Path()}/{id:D}", new Dictionary<string, object?> { ["locale"] = "en" }),
            (HttpMethod.Post, $"{_kit.Path()}/{id:D}/archive", null),
            (HttpMethod.Post, $"{_kit.Path()}/{id:D}/restore", null),
        })
        {
            var headers = new Dictionary<string, string> { ["If-Match"] = etag, ["Idempotency-Key"] = NewKey() };
            using var noToken = await _kit.Owner.Browser.SendAsync(method, path, body, withCsrf: false, headers: headers);
            Assert.Equal("CSRF_INVALID", await CodeAsync(noToken));
            using var foreign = await _kit.Owner.Browser.SendAsync(method, path, body, origin: "https://evil.example.test", headers: headers);
            Assert.Equal("CSRF_INVALID", await CodeAsync(foreign));
        }

        Assert.Equal(1L, await _kit.VersionAsync(id));
    }

    // ---------- CUR-02 (no raw term in the decrypted cursor); CUR-03 at scale ----------

    [Fact]
    public async Task CUR_02_the_decrypted_cursor_carries_only_the_digest_and_no_term_name_or_email()
    {
        for (var i = 0; i < 3; i++)
        {
            await _kit.ContactAsync(email: $"sentinel-{i}@example.test", displayName: $"Zeynep Sentinelname {i}");
        }

        string cursor;
        using (var page = await _kit.ListAsync(_kit.Owner.Browser, "?limit=1&search=Sentinelname"))
        {
            cursor = (await JsonAsync(page)).GetProperty("nextCursor").GetString()!;
        }

        var protector = _kit.Host.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(DataProtectionCursorProtector.Purpose);
        var payload = protector.Unprotect(cursor);
        using var json = JsonDocument.Parse(payload);
        Assert.Matches("^[0-9a-f]{64}$", json.RootElement.GetProperty("F").GetString()!);
        foreach (var sentinel in new[] { "sentinel", "zeynep", "example.test" })
        {
            Assert.DoesNotContain(sentinel, payload, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task CUR_03_paging_three_workspaces_of_ten_thousand_rows_with_ties_is_exact()
    {
        var (_, other) = await _kit.OtherWorkspaceAsync();
        var (_, third) = await _kit.OtherWorkspaceAsync();
        foreach (var workspace in new[] { _kit.WorkspaceId, other, third })
        {
            // Synthetic rows; updated_at is bucketed so ties are frequent (the id breaks them). UUIDv7 ids from the
            // administrator fixture (PostgreSQL 17 has no uuidv7(): the version nibble is set explicitly).
            await Admin.ExecAsync(_kit.Db, """
                INSERT INTO contacts.contacts (id, workspace_id, type, display_name, search_key, email, email_normalized, locale, version, created_at, updated_at)
                SELECT overlay(overlay(gen_random_uuid()::text placing '7' from 15) placing '8' from 20)::uuid, $1, 'person', 'Bulk ' || g, 'bulk ' || g,
                       'bulk' || g || '@example.test', 'bulk' || g || '@example.test', 'en', 1, now(),
                       timestamptz '2026-12-10 00:00:00Z' + (g / 7) * interval '1 second'
                FROM generate_series(1, 10000) AS g
                """, workspace);
        }

        var expected = (await Admin.ColumnAsync<Guid>(_kit.Db, "SELECT id FROM contacts.contacts WHERE workspace_id = $1", _kit.WorkspaceId)).ToHashSet();
        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            using var page = await _kit.ListAsync(_kit.Owner.Browser, "?limit=100" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}"));
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var json = await JsonAsync(page);
            seen.AddRange(json.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetGuid()));
            cursor = json.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : json.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        Assert.Equal(10_000, seen.Count);
        Assert.Equal(10_000, seen.Distinct().Count()); // no duplicate
        Assert.True(expected.SetEquals(seen)); // no gap, no row of another workspace
    }

    // ---------- DB-RLS-02 (pool hygiene through the real host) and MIG-01 (upgrade = clean install) ----------

    [Fact]
    public async Task DB_RLS_02_after_contact_requests_no_pooled_runtime_connection_keeps_a_scope_or_a_transaction()
    {
        var (id, etag) = await _kit.ContactAsync();
        using (var updated = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["locale"] = "en" }, etag))
        using (var list = await _kit.ListAsync(_kit.Owner.Browser, "?search=ayse"))
        using (var failed = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["locale"] = "tr" }, etag))
        {
            Assert.Equal((HttpStatusCode)412, failed.StatusCode); // a rolled-back request too
        }

        // Open the whole pool at once: every connection the requests returned is among them.
        var source = _kit.Host.Services.GetRequiredService<RuntimeDataSource>().DataSource;
        var connections = new List<NpgsqlConnection>();
        try
        {
            for (var i = 0; i < 20; i++)
            {
                connections.Add(await source.OpenConnectionAsync(Ct));
            }

            foreach (var connection in connections)
            {
                await using var command = new NpgsqlCommand(
                    "SELECT coalesce(current_setting('app.workspace_id', true), '') || '|' || coalesce(pg_current_xact_id_if_assigned()::text, '')", connection);
                Assert.Equal("|", (string?)await command.ExecuteScalarAsync(Ct));
            }
        }
        finally
        {
            foreach (var connection in connections)
            {
                await connection.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task MIG_01_upgrading_from_the_previous_schema_gives_the_same_catalog_as_a_clean_install()
    {
        const string Catalog = """
            SELECT string_agg(item, E'\n' ORDER BY item) FROM (
              SELECT 'col ' || attname || ' ' || format_type(atttypid, atttypmod) || ' ' || attnotnull::text AS item
                FROM pg_attribute WHERE attrelid = 'contacts.contacts'::regclass AND attnum > 0 AND NOT attisdropped
              UNION ALL SELECT 'con ' || conname || ' ' || pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = 'contacts.contacts'::regclass
              UNION ALL SELECT 'idx ' || pg_get_indexdef(indexrelid) FROM pg_index WHERE indrelid = 'contacts.contacts'::regclass
              UNION ALL SELECT 'pol ' || policyname || ' ' || cmd || ' ' || roles::text || ' ' || qual || ' ' || with_check FROM pg_policies WHERE schemaname = 'contacts'
              UNION ALL SELECT 'rls ' || relrowsecurity::text || ' ' || relforcerowsecurity::text FROM pg_class WHERE oid = 'contacts.contacts'::regclass
              UNION ALL SELECT 'acl ' || coalesce(relacl::text, '') FROM pg_class WHERE oid = 'contacts.contacts'::regclass
              UNION ALL SELECT 'colacl ' || attname || ' ' || coalesce(attacl::text, '') FROM pg_attribute WHERE attrelid = 'contacts.contacts'::regclass AND attacl IS NOT NULL
            ) items
            """;
        var clean = await Admin.ScalarAsync<string>(_kit.Db, Catalog);
        Assert.Contains("uq_contacts_contacts_active_email", clean);

        await using (var contacts = MigrationRunner.Modules.Single(static m => m.Module == "Contacts").CreateContext(_kit.Db.MigratorConnectionString))
        {
            var migrator = contacts.GetService<IMigrator>();
            var initial = contacts.Database.GetMigrations().First();
            await migrator.MigrateAsync(initial, cancellationToken: Ct); // back to the pre-C01 schema (disposable database)
            Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM pg_class WHERE oid = to_regclass('contacts.contacts')"));
            await migrator.MigrateAsync(cancellationToken: Ct); // the upgrade path
        }

        Assert.Equal(clean, await Admin.ScalarAsync<string>(_kit.Db, Catalog));
    }
}
