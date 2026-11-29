using System.Globalization;
using System.Text.Json;
using DocRelay.BuildingBlocks.Application.Concurrency;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Pagination;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace DocRelay.UnitTests.Http;

public sealed class ProblemCatalogTests
{
    private static readonly string Root = FindRoot();

    private static Dictionary<string, JsonElement> Catalog() =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(Path.Combine(Root, "docs/api/error_catalog.json")))!;

    [Fact]
    public void Error_codes_equal_the_public_catalog()
    {
        Assert.Equal(Catalog().Keys.Order(StringComparer.Ordinal), ErrorCodes.All.Order(StringComparer.Ordinal));
        Assert.Equal(ErrorCodes.All.Count, ErrorCodes.All.Distinct().Count());
    }

    [Fact]
    public void Statuses_equal_the_public_catalog()
    {
        foreach (var (code, entry) in Catalog())
        {
            Assert.Equal(entry.GetProperty("status").GetInt32(), ProblemCatalog.StatusOf(code));
        }

        Assert.Equal(Catalog().Count, ProblemCatalog.Statuses.Count);
    }

    [Fact]
    public void Localized_titles_equal_the_catalog_in_both_languages()
    {
        foreach (var (code, entry) in Catalog())
        {
            Assert.Equal(entry.GetProperty("en").GetString(), ProblemTexts.Title(code, ApiLanguage.English));
            Assert.Equal(entry.GetProperty("tr").GetString(), ProblemTexts.Title(code, ApiLanguage.Turkish));
        }
    }

    [Fact]
    public void Every_field_code_has_distinct_tr_and_en_text()
    {
        foreach (var code in FieldErrorCodes.All)
        {
            var en = ProblemTexts.Resources.GetString("FIELD_" + code, ApiLanguage.English);
            var tr = ProblemTexts.Resources.GetString("FIELD_" + code, ApiLanguage.Turkish);
            Assert.False(string.IsNullOrWhiteSpace(en), code);
            Assert.False(string.IsNullOrWhiteSpace(tr), code);
            Assert.NotEqual(en, tr);
        }
    }

    [Fact]
    public void Unknown_codes_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => ProblemCatalog.StatusOf("COLLECTION.MADE_UP"));
    }

    [Theory]
    [InlineData(400, 400, ErrorCodes.ValidationFailed)]
    [InlineData(401, 401, ErrorCodes.AuthRequired)]
    [InlineData(403, 403, ErrorCodes.Forbidden)]
    [InlineData(404, 404, ErrorCodes.NotFound)]
    [InlineData(405, 404, ErrorCodes.NotFound)]
    [InlineData(413, 413, ErrorCodes.PayloadTooLarge)]
    [InlineData(415, 415, ErrorCodes.UnsupportedMediaType)]
    [InlineData(418, 400, ErrorCodes.ValidationFailed)]
    [InlineData(500, 500, ErrorCodes.InternalError)]
    [InlineData(503, 503, ErrorCodes.ServiceUnavailable)]
    public void Framework_statuses_map_to_catalog_codes(int status, int expectedStatus, string expectedCode)
    {
        var (mappedStatus, code) = ProblemCatalog.ForFrameworkStatus(status);

        Assert.Equal(expectedStatus, mappedStatus);
        Assert.Equal(expectedCode, code);
        Assert.Equal(mappedStatus, ProblemCatalog.StatusOf(code));
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}

public sealed class ApiLanguageTests
{
    [Theory]
    [InlineData(null, "en")]
    [InlineData("", "en")]
    [InlineData("tr", "tr")]
    [InlineData("tr-TR", "tr")]
    [InlineData("en-GB", "en")]
    [InlineData("de", "en")]
    [InlineData("de, tr;q=0.5", "tr")]
    [InlineData("en;q=0.4, tr;q=0.9", "tr")]
    [InlineData("tr;q=0.4, en;q=0.9", "en")]
    [InlineData("trk", "en")]
    [InlineData(";;;=", "en")]
    public void Selects_explicit_tr_or_en_and_defaults_to_en(string? header, string expected)
    {
        var context = new DefaultHttpContext();
        if (header is not null)
        {
            context.Request.Headers.AcceptLanguage = header;
        }

        Assert.Equal(expected, ApiLanguage.Resolve(context.Request).Name);
    }
}

public sealed class EntityTagTests
{
    private static readonly Guid Resource = Guid.Parse("0193f000-0000-7000-8000-0000000000c1");

    [Fact]
    public void Tag_is_quoted_strong_and_deterministic()
    {
        var tag = EntityTag.For("collection", Resource, ActorAudience.Business, "detail", 3);

        Assert.StartsWith("\"v1.", tag, StringComparison.Ordinal);
        Assert.EndsWith("\"", tag, StringComparison.Ordinal);
        Assert.Equal(tag, EntityTag.For("collection", Resource, ActorAudience.Business, "detail", 3));
    }

    [Fact]
    public void Tag_is_bound_to_type_id_audience_variant_and_version()
    {
        var tag = EntityTag.For("collection", Resource, ActorAudience.Business, "detail", 3);

        Assert.NotEqual(tag, EntityTag.For("template", Resource, ActorAudience.Business, "detail", 3));
        Assert.NotEqual(tag, EntityTag.For("collection", Guid.CreateVersion7(), ActorAudience.Business, "detail", 3));
        Assert.NotEqual(tag, EntityTag.For("collection", Resource, ActorAudience.Recipient, "detail", 3));
        Assert.NotEqual(tag, EntityTag.For("collection", Resource, ActorAudience.Business, "summary", 3));
        Assert.NotEqual(tag, EntityTag.For("collection", Resource, ActorAudience.Business, "detail", 4));
    }

    [Fact]
    public void Only_the_exact_strong_tag_matches()
    {
        var tag = EntityTag.For("collection", Resource, ActorAudience.Business, "detail", 3);

        Assert.True(new Precondition(tag).Matches(tag));
        Assert.True(new Precondition($"  {tag} ").Matches(tag));
        Assert.False(new Precondition("W/" + tag).Matches(tag));
        Assert.False(new Precondition($"{tag}, \"other\"").Matches(tag));
        Assert.False(new Precondition(tag.Trim('"')).Matches(tag));
        Assert.False(new Precondition(EntityTag.For("collection", Resource, ActorAudience.Business, "detail", 2)).Matches(tag));
    }
}

public sealed class CursorTests
{
    private static readonly Guid WorkspaceA = Guid.Parse("0193f000-0000-7000-8000-00000000000a");
    private static readonly Guid WorkspaceB = Guid.Parse("0193f000-0000-7000-8000-00000000000b");

    private static readonly CursorBinding Binding =
        new(WorkspaceA, ActorAudience.Business, "user-1", "probe.items", FilterDigest.Compute([new("status", "active")]), "created_at:asc");

    private readonly DataProtectionCursorProtector _protector = new(new EphemeralDataProtectionProvider());

    [Fact]
    public void Round_trips_for_the_same_binding()
    {
        var position = new KeysetPosition(new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero), Guid.CreateVersion7());

        var cursor = _protector.Protect(Binding, position);

        Assert.True(_protector.TryUnprotect(cursor, Binding, out var decoded));
        Assert.Equal(position, decoded);
        Assert.DoesNotContain(WorkspaceA.ToString(), cursor, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<string> Substitutions => ["workspace", "audience", "subject", "list", "filter", "sort"];

    [Theory]
    [MemberData(nameof(Substitutions))]
    public void Is_rejected_for_any_other_binding(string dimension)
    {
        var cursor = _protector.Protect(Binding, new KeysetPosition(DateTimeOffset.UnixEpoch, Guid.CreateVersion7()));
        var other = dimension switch
        {
            "workspace" => Binding with { WorkspaceId = WorkspaceB },
            "audience" => Binding with { Audience = ActorAudience.Recipient },
            "subject" => Binding with { SubjectId = "user-2" },
            "list" => Binding with { List = "probe.other" },
            "filter" => Binding with { FilterDigest = FilterDigest.Compute([new("status", "archived")]) },
            _ => Binding with { Sort = "created_at:desc" },
        };

        Assert.False(_protector.TryUnprotect(cursor, other, out _));
    }

    [Fact]
    public void Tampered_or_foreign_cursors_are_rejected()
    {
        var cursor = _protector.Protect(Binding, new KeysetPosition(DateTimeOffset.UnixEpoch, Guid.CreateVersion7()));
        var foreign = new DataProtectionCursorProtector(new EphemeralDataProtectionProvider()).Protect(Binding, default);

        Assert.False(_protector.TryUnprotect(cursor[..^2] + (cursor[^2] == 'A' ? "B" : "A") + cursor[^1], Binding, out _));
        Assert.False(_protector.TryUnprotect("not-a-cursor", Binding, out _));
        Assert.False(_protector.TryUnprotect(foreign, Binding, out _));
        Assert.False(_protector.TryUnprotect(new string('a', PageRequest.MaxCursorLength + 1), Binding, out _));
    }

    [Fact]
    public void Filter_digest_is_order_independent_and_value_sensitive()
    {
        Assert.Equal(
            FilterDigest.Compute([new("status", "active"), new("q", "x")]),
            FilterDigest.Compute([new("q", "x"), new("status", "active")]));
        Assert.NotEqual(FilterDigest.Compute([new("q", "x")]), FilterDigest.Compute([new("q", "y")]));
        Assert.Equal(FilterDigest.None, FilterDigest.Compute([new("q", null)]));
        Assert.NotEqual(FilterDigest.Compute([new("a", "b=c")]), FilterDigest.Compute([new("a=b", "c")]));
    }

    [Fact]
    public void Paging_emits_a_cursor_only_when_more_rows_exist()
    {
        var rows = Enumerable.Range(0, 3).Select(i => new KeysetPosition(DateTimeOffset.UnixEpoch.AddMinutes(i), Guid.CreateVersion7())).ToList();

        var last = CursorPaging.ToPage(rows, 3, r => r, _protector, Binding);
        var more = CursorPaging.ToPage(rows, 2, r => r, _protector, Binding);

        Assert.Null(last.NextCursor);
        Assert.Equal(2, more.Items.Count);
        Assert.True(_protector.TryUnprotect(more.NextCursor!, Binding, out var position));
        Assert.Equal(rows[1], position);
    }

    [Theory]
    [InlineData(null, null, 25, null)]
    [InlineData("1", null, 1, null)]
    [InlineData("100", null, 100, null)]
    [InlineData("0", null, null, ErrorCodes.ValidationFailed)]
    [InlineData("101", null, null, ErrorCodes.ValidationFailed)]
    [InlineData("-1", null, null, ErrorCodes.ValidationFailed)]
    [InlineData("1e2", null, null, ErrorCodes.ValidationFailed)]
    [InlineData(null, "", null, ErrorCodes.InvalidCursor)]
    public void Page_query_enforces_contract_limits(string? limit, string? cursor, int? expectedLimit, string? expectedError)
    {
        var result = PageQuery.Parse(limit, cursor);

        if (expectedError is null)
        {
            Assert.Equal(expectedLimit, result.Value.Limit);
        }
        else
        {
            Assert.Equal(expectedError, result.Error.Code);
        }
    }
}

public sealed class ApiJsonTests
{
    public enum SampleStatus { ReadyForReview, EmailOtp }

    public sealed record Sample(SampleStatus Status, [property: System.Text.Json.Serialization.JsonConverter(typeof(Int64AsStringConverter))] long Version);

    [Fact]
    public void Enums_are_snake_case_and_int64_versions_are_decimal_strings()
    {
        var json = JsonSerializer.Serialize(new Sample(SampleStatus.ReadyForReview, 9_007_199_254_740_993), ApiJson.Options);

        Assert.Equal("{\"status\":\"ready_for_review\",\"version\":\"9007199254740993\"}", json);
        Assert.Equal(new Sample(SampleStatus.EmailOtp, long.MaxValue),
            JsonSerializer.Deserialize<Sample>($"{{\"status\":\"email_otp\",\"version\":\"{long.MaxValue.ToString(CultureInfo.InvariantCulture)}\"}}", ApiJson.Options));
    }

    [Theory]
    [InlineData("{\"status\":\"email_otp\",\"version\":\"1\",\"extra\":1}")]
    [InlineData("{\"status\":\"email_otp\",\"version\":1}")]
    [InlineData("{\"status\":1,\"version\":\"1\"}")]
    [InlineData("{\"status\":\"EmailOtp\",\"version\":\"1\"}")]
    [InlineData("{\"status\":\"email_otp\",\"version\":\"1.5\"}")]
    public void Unknown_members_numeric_enums_and_number_versions_are_rejected(string json)
    {
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<Sample>(json, ApiJson.Options));
    }
}
