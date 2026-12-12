using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocRelay.IntegrationTests.Database;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Infrastructure.RequirementFields;
using Npgsql;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T01-T03 disposable PostgreSQL storage proof (T01 design §1.1 criterion 1; TM-24, and the database parts of TM-12 and
/// TM-84). Each test gets its own isolated database (dropped afterwards). The test itself creates two tables that copy
/// only the storage-relevant columns and CHECKs of the reference schema: <c>template_fields</c> (type, config_version,
/// config jsonb with the object CHECK, the 80/160-character text columns) and <c>batches.template_snapshot</c>. They are
/// created and dropped by the test; there is no migration, production table, repository, RLS or tenant behaviour
/// here, and nothing here covers T02 or K01 persistence (O-T02-1, O-K05-1 stay open). Synthetic data only.
/// PostgreSQL normalizes jsonb (member order, whitespace, number text), so the proof is that the frozen version 1
/// readers turn what PostgreSQL returns back into exactly the canonical bytes the codec wrote.
/// </summary>
public sealed class RequirementFieldStorageProofTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly RequirementFieldCodec Codec = new();
    private IsolatedDatabase _db = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await IsolatedDatabase.CreateAsync(fixture, nameof(RequirementFieldStorageProofTests));
        await ExecuteAsync("""
            CREATE TABLE disposable_template_fields (
              id integer PRIMARY KEY,
              field_key varchar(80) NOT NULL,
              label varchar(160) NOT NULL,
              help_text text,
              type varchar(48) NOT NULL,
              is_required boolean NOT NULL DEFAULT true,
              position integer NOT NULL,
              config_version integer NOT NULL,
              config jsonb NOT NULL DEFAULT '{}'::jsonb,
              CHECK (type IN ('file', 'short_text', 'long_text', 'number', 'date', 'single_choice')),
              CHECK (position >= 0 AND jsonb_typeof(config) = 'object'));
            CREATE TABLE disposable_batches (
              id integer PRIMARY KEY,
              config_version integer NOT NULL,
              template_snapshot jsonb NOT NULL);
            """);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact] // TM-24: canonical configs of all six types, every valid shared fixture and the TM-18 numbers
    public async Task Canonical_fields_and_snapshots_round_trip_through_jsonb_unchanged()
    {
        var lists = ValidFixtureLists().Concat(Tm18NumberLists()).ToList();
        Assert.True(lists.Count >= 27 + 4, $"{lists.Count} lists");
        var types = new HashSet<string>(StringComparer.Ordinal);
        var id = 0;
        foreach (var (name, json) in lists)
        {
            var outcome = Codec.ParseList(Encoding.UTF8.GetBytes(json), "fields", 10);
            Assert.True(outcome.Succeeded, name);
            foreach (var field in outcome.Fields)
            {
                types.Add(field.TypeWireValue);
                await WriteFieldAsync(++id, field);
                var (columns, configText) = await ReadFieldAsync(id);

                var config = Codec.ReadStoredConfig(columns.TypeWireValue, columns.ConfigVersion, configText);
                Assert.True(config.Fault == StoredConfigFault.None, $"{name}: {config.Fault}");
                Assert.Equal(field.CanonicalConfigJson, config.CanonicalConfigJson);

                var read = Codec.ReadStoredField(columns);
                Assert.True(read.Fault == StoredConfigFault.None, $"{name}: {read.Fault}");
                Assert.Equal(field.CanonicalFieldJson, read.CanonicalFieldJson);
                Assert.True(await ScalarAsync<bool>("SELECT config = @c::jsonb FROM disposable_template_fields WHERE id = @id", ("c", field.CanonicalConfigJson), ("id", id)), name);
            }

            // batches.template_snapshot (K05 shape): the whole canonical FieldInput array and its version.
            var snapshot = "[" + string.Join(",", outcome.Fields.Select(static f => f.CanonicalFieldJson)) + "]";
            await ExecuteAsync("INSERT INTO disposable_batches (id, config_version, template_snapshot) VALUES (@id, 1, @s::jsonb)", ("id", id), ("s", snapshot));
            var stored = await ScalarAsync<string>("SELECT template_snapshot::text FROM disposable_batches WHERE id = @id", ("id", id));
            var list = Codec.ReadStoredFieldList(stored, 1);
            Assert.True(list.Fault == StoredConfigFault.None, $"{name}: {list.Fault}");
            Assert.Equal(outcome.Fields.Select(static f => f.CanonicalFieldJson), list.Fields.Select(static f => f.CanonicalFieldJson));
        }

        Assert.Equal(["date", "file", "long_text", "number", "short_text", "single_choice"], types.Order(StringComparer.Ordinal));
    }

    [Fact] // TM-24 (TM-18 precision): jsonb keeps every canonical decimal digit; nothing passes through binary floating point
    public async Task Number_bounds_keep_their_exact_decimal_text_in_jsonb()
    {
        var expected = new[] { ("0.1", "999999999.999999"), ("0.000001", null), ("0", "100"), ("1.5", "1.5") };
        var lists = Tm18NumberLists().ToList();
        for (var i = 0; i < lists.Count; i++)
        {
            var field = Codec.ParseList(Encoding.UTF8.GetBytes(lists[i].Json), "fields", 10).Fields.Single();
            await WriteFieldAsync(1000 + i, field);
            using var canonical = JsonDocument.Parse(field.CanonicalConfigJson);
            var root = canonical.RootElement;
            var min = await ScalarAsync<string>("SELECT config->>'min' FROM disposable_template_fields WHERE id = @id", ("id", 1000 + i));
            var max = await ScalarAsync<string?>("SELECT config->>'max' FROM disposable_template_fields WHERE id = @id", ("id", 1000 + i));

            // The codec's own lexeme is the plain decimal text, and PostgreSQL stores exactly that text (jsonb would
            // silently normalize an exponent or binary-float rendering, so both sides are checked).
            Assert.Equal(expected[i].Item1, root.GetProperty("min").GetRawText());
            Assert.Equal(expected[i].Item1, min);
            Assert.Equal(expected[i].Item2, root.TryGetProperty("max", out var m) ? m.GetRawText() : null);
            Assert.Equal(expected[i].Item2, max);
        }
    }

    [Fact] // TM-24: the CHECKs are real (a non-object config and an unknown type are refused by PostgreSQL)
    public async Task The_table_checks_refuse_a_non_object_config_and_an_unknown_type()
    {
        var notObject = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "INSERT INTO disposable_template_fields (id, field_key, label, type, position, config_version, config) VALUES (1, 'k', 'L', 'date', 0, 1, '[]')"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, notObject.SqlState);
        var unknownType = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "INSERT INTO disposable_template_fields (id, field_key, label, type, position, config_version, config) VALUES (2, 'k', 'L', 'text', 0, 1, '{\"schemaVersion\":1}')"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, unknownType.SqlState);
    }

    [Fact] // TM-12 (database part): only accepted values are written; rejected ones never produce anything to write
    public async Task Only_accepted_text_is_written_and_PostgreSQL_would_refuse_what_the_codec_rejects()
    {
        // Accepted characters next to the rejected ranges, in every text member, store and read back unchanged.
        var accepted = new[]
        {
            Field(label: "a b\u00A0c\u2027d\u202Ae\uFEFF\U0001F600", help: "line1\\nline2\\ttab", value: "v\u00A0x", optionLabel: "o\u2027\U0001F600"),
        };
        var id = 2000;
        foreach (var json in accepted)
        {
            var outcome = Codec.ParseList(Encoding.UTF8.GetBytes(json), "fields", 10);
            Assert.True(outcome.Succeeded, string.Join(", ", outcome.Problems.Select(static p => $"{p.Path} {p.Code}")));
            var field = outcome.Fields.Single();
            await WriteFieldAsync(++id, field);
            var (columns, _) = await ReadFieldAsync(id);
            Assert.Equal(field.CanonicalFieldJson, Codec.ReadStoredField(columns).CanonicalFieldJson);
        }

        // NUL, C0/C1 controls and lone surrogates in each text member: no successful outcome, so nothing reaches the table.
        var rejected = new[]
        {
            Field(label: "a\\u0000"), Field(label: "a\\u0001"), Field(label: "a\\u009F"), Field(label: "a\\ud800"),
            Field(help: "a\\u0000"), Field(help: "a\\u0007"), Field(help: "a\\udc00"),
            Field(value: "a\\u0000"), Field(value: "a\\u0085"), Field(value: "a\\ud800"),
            Field(optionLabel: "a\\u0000"), Field(optionLabel: "a\\u001B"), Field(optionLabel: "a\\udfff"),
            Field(key: "a\\u0000"),
        };
        foreach (var json in rejected)
        {
            var outcome = Codec.ParseList(Encoding.UTF8.GetBytes(json), "fields", 10);
            Assert.False(outcome.Succeeded, json);
            Assert.True(outcome.Fields.IsEmpty, json);
            Assert.All(outcome.Problems, static p => Assert.Equal(RequirementFieldProblemClass.InvalidRequest, p.Class)); // 400, never a database call
        }

        Assert.Equal(accepted.Length, await ScalarAsync<long>("SELECT count(*) FROM disposable_template_fields"));

        // Why the NUL check matters for storage: PostgreSQL cannot store U+0000 in jsonb or text (a 500 if it got there).
        var nul = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync<string>("SELECT ('\"a\\u0000\"'::jsonb)::text"));
        Assert.Equal(PostgresErrorCodes.UntranslatableCharacter, nul.SqlState);
    }

    [Fact] // TM-84 (database part): stored control characters are emitted escaped, and jsonb accepts the emitted text
    public async Task Stored_control_characters_are_emitted_escaped_and_accepted_by_jsonb()
    {
        const string Legacy = """{"schemaVersion":1,"options":[{"value":"a","label":"x\u0001\r"}]}""";
        var read = Codec.ReadStoredConfig("single_choice", 1, Legacy);
        Assert.Equal(StoredConfigFault.None, read.Fault);
        Assert.Equal("{\"schemaVersion\":1,\"options\":[{\"value\":\"a\",\"label\":\"x\\u0001\\r\"}]}", read.CanonicalConfigJson);

        await ExecuteAsync(
            "INSERT INTO disposable_template_fields (id, field_key, label, type, position, config_version, config) VALUES (3000, 'k', 'L', 'single_choice', 0, 1, @c::jsonb)",
            ("c", read.CanonicalConfigJson!));
        var stored = await ScalarAsync<string>("SELECT config::text FROM disposable_template_fields WHERE id = 3000");
        var again = Codec.ReadStoredConfig("single_choice", 1, stored);
        Assert.Equal(read.CanonicalConfigJson, again.CanonicalConfigJson);
        Assert.Equal("x\u0001\r", JsonDocument.Parse(again.CanonicalConfigJson!).RootElement.GetProperty("options")[0].GetProperty("label").GetString());
        Assert.Equal("x\u0001\r", await ScalarAsync<string>("SELECT config->'options'->0->>'label' FROM disposable_template_fields WHERE id = 3000"));

        // Why the escapes matter: PostgreSQL refuses a raw control character inside JSON text.
        var raw = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync<string>("SELECT (@j::jsonb)::text", ("j", "{\"label\":\"x\u0001\"}")));
        Assert.Equal(PostgresErrorCodes.InvalidTextRepresentation, raw.SqlState);
    }

    private static IEnumerable<(string Name, string Json)> ValidFixtureLists()
    {
        var corpus = JsonNode.Parse(File.ReadAllText(RequirementFieldProbeTests.CorpusPath()))!;
        foreach (var f in corpus["fixtures"]!.AsArray())
        {
            if (f!["expect"]!["outcome"]!.GetValueKind() == JsonValueKind.String && f["expect"]!["outcome"]!.GetValue<string>() == "valid")
            {
                var list = f["category"]!.GetValue<string>() == "L" ? f["raw"]!.GetValue<string>() : f["fields"]!.ToJsonString();
                yield return (f["id"]!.GetValue<string>(), list);
            }
        }
    }

    private static IEnumerable<(string Name, string Json)> Tm18NumberLists()
    {
        static string Number(string config) => $$"""[{"fieldKey":"n","label":"N","isRequired":true,"position":0,"type":"number","config":{{config}}}]""";
        yield return ("tm18-a", Number("""{"schemaVersion":1,"min":0.1,"max":999999999.999999,"scale":6}"""));
        yield return ("tm18-b", Number("""{"schemaVersion":1,"min":0.000001,"scale":6}"""));
        yield return ("tm18-c", Number("""{"schemaVersion":1,"min":-0,"max":1E2,"scale":0}"""));
        yield return ("tm18-d", Number("""{"schemaVersion":1,"min":1.50,"max":15e-1,"scale":1}"""));
    }

    private static string Field(string key = "k", string label = "L", string? help = null, string value = "v", string optionLabel = "O")
    {
        var helpMember = help is null ? "" : $",\"helpText\":\"{help}\"";
        return $$$"""[{"fieldKey":"{{{key}}}","label":"{{{label}}}"{{{helpMember}}},"isRequired":true,"position":0,"type":"single_choice","config":{"schemaVersion":1,"options":[{"value":"{{{value}}}","label":"{{{optionLabel}}}"}]}}]""";
    }

    private async Task WriteFieldAsync(int id, ValidatedRequirementField field) =>
        await ExecuteAsync(
            "INSERT INTO disposable_template_fields (id, field_key, label, help_text, type, is_required, position, config_version, config) "
            + "VALUES (@id, @k, @l, @h, @t, @r, @p, @v, @c::jsonb)",
            ("id", id), ("k", field.Field.FieldKey), ("l", field.Field.Label), ("h", (object?)field.Field.HelpText ?? DBNull.Value), ("t", field.TypeWireValue),
            ("r", field.Field.IsRequired), ("p", field.Field.Position), ("v", field.ConfigVersion), ("c", field.CanonicalConfigJson));

    private async Task<(StoredRequirementFieldColumns Columns, string ConfigText)> ReadFieldAsync(int id)
    {
        await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT field_key, label, help_text, is_required, position, type, config_version, config::text FROM disposable_template_fields WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        var configText = reader.GetString(7);
        return (new StoredRequirementFieldColumns(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3),
            reader.GetInt32(4), reader.GetString(5), reader.GetInt32(6), configText), configText);
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
#pragma warning disable CA2100 // fixed test SQL; values are parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
#pragma warning disable CA2100 // fixed test SQL; values are parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        return result is DBNull or null ? default! : (T)result;
    }
}
