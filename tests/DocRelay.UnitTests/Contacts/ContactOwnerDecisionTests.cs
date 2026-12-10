using System.Text;
using System.Text.Json;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Contacts.Domain.Contacts;
using DocRelay.Contacts.Endpoints;
using Microsoft.AspNetCore.Http;

namespace DocRelay.UnitTests.Contacts;

/// <summary>
/// Owner decisions of 2026-12-10. A: externalRef rejects Unicode control (Cc) and format (Cf) characters (D14 tightened).
/// B: body-shape validation before workspace authorization is bounded, uses only the request, and handles only the
/// expected parse and encoding failures.
/// </summary>
public sealed class ContactOwnerDecisionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---------- A: externalRef ----------

    [Theory]
    [InlineData("\u202E", "RIGHT-TO-LEFT OVERRIDE (bidi override)")]
    [InlineData("\u202D", "LEFT-TO-RIGHT OVERRIDE")]
    [InlineData("\u202A", "LEFT-TO-RIGHT EMBEDDING")]
    [InlineData("\u202C", "POP DIRECTIONAL FORMATTING")]
    [InlineData("\u2066", "LEFT-TO-RIGHT ISOLATE")]
    [InlineData("\u2067", "RIGHT-TO-LEFT ISOLATE")]
    [InlineData("\u2069", "POP DIRECTIONAL ISOLATE")]
    [InlineData("\u200E", "LEFT-TO-RIGHT MARK")]
    [InlineData("\u061C", "ARABIC LETTER MARK")]
    [InlineData("\u200B", "ZERO WIDTH SPACE")]
    [InlineData("\u200C", "ZERO WIDTH NON-JOINER")]
    [InlineData("\u200D", "ZERO WIDTH JOINER")]
    [InlineData("\u2060", "WORD JOINER")]
    [InlineData("\uFEFF", "ZERO WIDTH NO-BREAK SPACE (BOM)")]
    [InlineData("\u00AD", "SOFT HYPHEN")]
    [InlineData("\U000E0041", "TAG LATIN CAPITAL LETTER A (astral Cf)")]
    [InlineData("\u0000", "NUL (Cc)")]
    [InlineData("\u0007", "BELL (Cc)")]
    [InlineData("\u0085", "NEXT LINE (C1 Cc)")]
    [InlineData("\u009B", "CONTROL SEQUENCE INTRODUCER (C1 Cc)")]
    public void A_external_references_reject_control_and_format_characters_anywhere(string prohibited, string name)
    {
        foreach (var raw in new[] { "CRM" + prohibited + "42", prohibited + "CRM-42", "CRM-42" + prohibited, prohibited })
        {
            Assert.True(ContactRules.CheckExternalRef(raw, out var normalized) == ContactFieldProblem.Invalid, name);
            Assert.Equal("", normalized); // rejected, never silently stripped
        }
    }

    [Theory]
    [InlineData("MÜŞTERİ-ığüşöç-42")] // Turkish
    [InlineData("Kunde-Straße-ÄÖÜ")] // German
    [InlineData("клиент-42")] // Cyrillic
    [InlineData("عميل-٤٢")] // Arabic letters and Arabic-Indic digits
    [InlineData("לקוח-42")] // Hebrew
    [InlineData("顧客-42")] // CJK
    [InlineData("ग्राहक-४२")] // Devanagari with combining marks (Mn) and digits
    [InlineData("étudiant")] // decomposed accent (Mn), not Cf
    [InlineData("REF 42/2026 #7 (EU)")] // spaces and punctuation
    [InlineData("ref-\U0001F600")] // astral symbol (So)
    public void A_international_identifiers_stay_valid(string raw)
    {
        Assert.Equal(ContactFieldProblem.None, ContactRules.CheckExternalRef(raw, out var normalized));
        Assert.Equal(raw, normalized);
    }

    [Fact]
    public void A_the_rule_is_specific_to_external_references()
    {
        // displayName keeps its W01 rule (joiners allowed for scripts that need them); search keeps its Cc-only check.
        Assert.Equal(ContactFieldProblem.None, ContactRules.CheckDisplayName("می\u200Cخواهم", out _));
        Assert.False(ContactRules.HasControl("a\u200Bb"));
    }

    // ---------- B: body-shape validation ----------

    private static Result<ContactsEndpoints.ContactBody> Parse(string json, bool isUpdate)
    {
        using var document = JsonDocument.Parse(json);
        return ContactsEndpoints.Parse(document.RootElement, isUpdate);
    }

    [Fact]
    public void A_B_create_and_update_carry_the_external_reference_text_unchanged_to_validation()
    {
        var create = Parse("""{"externalRef":"a\u202Eb"}""", isUpdate: false);
        Assert.Equal("a\u202Eb", create.Value.ExternalRef);
        var update = Parse("""{"externalRef":"a\u200Bb"}""", isUpdate: true);
        Assert.True(update.Value.ExternalRefPresent);
        Assert.Equal("a\u200Bb", update.Value.ExternalRef);
        var cleared = Parse("""{"externalRef":null}""", isUpdate: true);
        Assert.True(cleared.Value.ExternalRefPresent);
        Assert.Null(cleared.Value.ExternalRef);
        var omitted = Parse("""{"locale":"en"}""", isUpdate: true);
        Assert.False(omitted.Value.ExternalRefPresent);
    }

    /// <summary>Resolving any service fails the test: the body check must not reach the database or the authorizer.</summary>
    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => throw new InvalidOperationException($"Body validation resolved {serviceType}.");
    }

    private static DefaultHttpContext Request(byte[] body, string contentType = "application/json", bool declareLength = true)
    {
        var http = new DefaultHttpContext { RequestServices = new NoServices() };
        http.Request.ContentType = contentType;
        http.Request.Body = new MemoryStream(body);
        if (declareLength)
        {
            http.Request.ContentLength = body.Length;
        }

        return http;
    }

    private static async Task<(string Field, string Code)> RejectedAsync(DefaultHttpContext http, bool isUpdate = false)
    {
        var result = await ContactsEndpoints.ReadAsync(http, isUpdate, Ct);
        Assert.False(result.IsSuccess);
        var error = Assert.Single(result.Error.FieldErrors);
        return (error.Field, error.Code);
    }

    private static byte[] Padded(int totalBytes)
    {
        const string prefix = """{"displayName":""";
        var json = prefix + "\"" + new string('a', totalBytes - prefix.Length - 3) + "\"}";
        var bytes = Encoding.UTF8.GetBytes(json);
        Assert.Equal(totalBytes, bytes.Length);
        return bytes;
    }

    [Fact]
    public async Task B_the_16_KiB_limit_is_inclusive_with_or_without_a_declared_length()
    {
        foreach (var declare in new[] { true, false })
        {
            var exact = await ContactsEndpoints.ReadAsync(Request(Padded(ContactsEndpoints.MaxBodyBytes), declareLength: declare), false, Ct);
            Assert.True(exact.IsSuccess);
            Assert.Equal(("body", "TOO_LONG"), await RejectedAsync(Request(Padded(ContactsEndpoints.MaxBodyBytes + 1), declareLength: declare)));
        }
    }

    [Fact]
    public async Task B_json_deeper_than_four_levels_is_rejected_before_the_shape_check()
    {
        // Depth 4 parses (then fails the shape check as a non-string member); depth 5 fails the parser itself.
        var four = await RejectedAsync(Request(Encoding.UTF8.GetBytes("""{"type":{"a":{"b":{"c":1}}}}""")));
        Assert.Equal(("type", "INVALID_FORMAT"), four);
        var five = await RejectedAsync(Request(Encoding.UTF8.GetBytes("""{"type":{"a":{"b":{"c":{"d":1}}}}}""")));
        Assert.Equal(("body", "INVALID_FORMAT"), five);
    }

    [Theory]
    [InlineData("""{"type":"person","displayName":"\ud800"}""")] // lone high surrogate value
    [InlineData("""{"type":"person","displayName":"\udc00x"}""")] // lone low surrogate value
    [InlineData("""{"\ud800":"x"}""")] // lone surrogate member name
    [InlineData("""{"type":""")] // truncated
    [InlineData("""not json""")]
    public async Task B_expected_encoding_and_syntax_failures_are_a_body_400(string json) =>
        Assert.Equal(("body", "INVALID_FORMAT"), await RejectedAsync(Request(Encoding.UTF8.GetBytes(json))));

    [Theory]
    [InlineData("""{"displayName":"A?"}""")] // in a value that is read
    [InlineData("""{"secretMember":"A?"}""")] // in a value that is never read (review R1: unknown member first)
    [InlineData("""{"type":"person","type":"A?"}""")] // after a duplicate member (review R1)
    [InlineData("""{"type":{"a":"A?"}}""")] // in a nested value (code review: non-string member first)
    public async Task B_invalid_utf8_anywhere_is_rejected_by_validation_not_by_an_exception(string template)
    {
        var bytes = Encoding.UTF8.GetBytes(template);
        bytes[Array.IndexOf(bytes, (byte)'?')] = 0xFF;
        Assert.Equal(("body", "INVALID_FORMAT"), await RejectedAsync(Request(bytes)));
    }

    [Fact]
    public async Task B_unknown_members_are_not_echoed_and_values_never_appear_in_the_error()
    {
        var (field, code) = await RejectedAsync(Request(Encoding.UTF8.GetBytes("""{"secretMember":"pii@example.test"}""")));
        Assert.Equal(("body", "INVALID"), (field, code));
    }

    [Fact]
    public async Task B_a_valid_body_is_read_without_resolving_any_service()
    {
        var result = await ContactsEndpoints.ReadAsync(
            Request(Encoding.UTF8.GetBytes("""{"type":"person","displayName":"Ayşe","email":"a@example.test","locale":"tr"}""")), false, Ct);
        Assert.True(result.IsSuccess);
        Assert.Equal("Ayşe", result.Value.DisplayName);
    }

    [Fact]
    public async Task B_cancellation_propagates_and_is_not_a_validation_error()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ContactsEndpoints.ReadAsync(Request(Encoding.UTF8.GetBytes("{}")), false, cancelled.Token));
    }

    private sealed class FailingStream(Exception failure) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(failure);
    }

    [Fact]
    public async Task B_transport_and_unexpected_failures_while_reading_propagate()
    {
        foreach (var failure in new Exception[] { new IOException("transport"), new InvalidOperationException("bug"), new ArgumentException("bug") })
        {
            var http = Request([]);
            http.Request.Body = new FailingStream(failure);
            var thrown = await Assert.ThrowsAnyAsync<Exception>(() => ContactsEndpoints.ReadAsync(http, false, Ct));
            Assert.Same(failure, thrown);
        }
    }

    [Fact]
    public void B_a_wrong_element_kind_is_a_programming_error_not_a_validation_error()
    {
        using var document = JsonDocument.Parse("""{"n":1}""");
        Assert.Throws<ArgumentException>(() => ContactsEndpoints.TryReadText(document.RootElement.GetProperty("n"), out _));
    }

    [Fact]
    public void B_reading_a_disposed_document_is_a_programming_error_not_a_validation_error()
    {
        var document = JsonDocument.Parse("""{"a":"text"}""");
        var element = document.RootElement.GetProperty("a");
        var member = document.RootElement.EnumerateObject().First();
        document.Dispose();
        Assert.Throws<ObjectDisposedException>(() => ContactsEndpoints.TryReadText(element, out _));
        Assert.Throws<ObjectDisposedException>(() => ContactsEndpoints.TryReadName(member, out _));
    }

    [Fact]
    public void B_only_an_invalid_utf16_escape_makes_a_text_read_fail()
    {
        using var document = JsonDocument.Parse("""{"ok":"text","bad":"\ud800"}""");
        Assert.True(ContactsEndpoints.TryReadText(document.RootElement.GetProperty("ok"), out var text));
        Assert.Equal("text", text);
        Assert.False(ContactsEndpoints.TryReadText(document.RootElement.GetProperty("bad"), out _));
    }
}
