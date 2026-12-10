using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.Contacts.Application.Contacts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Contacts.Endpoints;

/// <summary>The <c>ContactView</c> representation (openapi.yaml): <c>version</c> is a decimal string; a cleared
/// <c>externalRef</c> is omitted, never <c>null</c> (CR-C01-01; the response property is not nullable).</summary>
public sealed record ContactView(
    Guid Id,
    string Type,
    string DisplayName,
    string Email,
    string Locale,
    bool Archived,
    string Version,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExternalRef)
{
    public override string ToString() => $"{nameof(ContactView)} {{ {Id} }}";
}

public sealed record ContactViewPage(IReadOnlyList<ContactView> Items, string? NextCursor);

/// <summary>
/// The six C01 Contacts routes under /api/v1 (design §5). All need the business session; the four mutations are CSRF-protected
/// (pipeline middleware); Create, Archive and Restore require <c>Idempotency-Key</c>; Update, Archive and Restore require
/// <c>If-Match</c> (428 before any replay). Workspace authority comes from the current membership, never from the route id.
/// Request bodies are parsed strictly here (shape only: a JSON object, known members, no duplicate names, strings, and null
/// only for <c>externalRef</c> in an update); field values are validated by the pipeline after authorization. Every response
/// is <c>no-store</c> (API pipeline).
/// </summary>
public sealed class ContactsEndpoints : IEndpointModule
{
    public const string RateLimitSection = "Contacts:RateLimits";

    private static readonly string[] Members = ["type", "displayName", "email", "locale", "externalRef"];

    /// <summary>
    /// The largest accepted body (security review M-3). A valid contact needs far less, even with every character escaped:
    /// 160 + 254 + 120 code points as 12-byte surrogate-pair escapes are about 6.5 KiB.
    /// </summary>
    public const int MaxBodyBytes = 16 * 1024;

    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 4 };

    public string Name => "Contacts";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var configuration = api.ServiceProvider.GetRequiredService<IConfiguration>();
        ClientRateLimit Limit(string operation, int permits) =>
            ClientRateLimit.From(configuration, $"{RateLimitSection}:{operation}", permits, TimeSpan.FromMinutes(1));

        var contacts = api.MapGroup("/workspaces/{workspaceId:guid}/contacts");
        contacts.MapGet("", ListAsync).RequireClientRateLimit("ListContacts", Limit("ListContacts", 240));
        contacts.MapPost("", CreateAsync).RequireIdempotencyKey().RequireClientRateLimit("CreateContact", Limit("CreateContact", 60));
        contacts.MapGet("/{contactId:guid}", GetAsync).RequireClientRateLimit("GetContact", Limit("GetContact", 240));
        contacts.MapPatch("/{contactId:guid}", UpdateAsync).RequireIfMatch().RequireClientRateLimit("UpdateContact", Limit("UpdateContact", 60));
        contacts.MapPost("/{contactId:guid}/archive", ArchiveAsync).RequireIfMatch().RequireIdempotencyKey()
            .RequireClientRateLimit("ArchiveContact", Limit("ArchiveContact", 60));
        contacts.MapPost("/{contactId:guid}/restore", RestoreAsync).RequireIfMatch().RequireIdempotencyKey()
            .RequireClientRateLimit("RestoreContact", Limit("RestoreContact", 60));
    }

    /// <summary>The concrete resource URI of a contact (never a template).</summary>
    public static string Location(Guid workspaceId, Guid contactId) => $"/api/v1/workspaces/{workspaceId:D}/contacts/{contactId:D}";

    public static ContactView View(ContactDetails contact)
    {
        ArgumentNullException.ThrowIfNull(contact);
        return new ContactView(contact.Id, contact.Type, contact.DisplayName, contact.Email, contact.Locale, contact.Archived,
            contact.Version.ToString(CultureInfo.InvariantCulture), contact.CreatedAt, contact.ExternalRef);
    }

    private static async Task<IResult> ListAsync(
        Guid workspaceId, string? limit, string? cursor, string? search, string? archived, string? groupId, IDispatcher dispatcher, CancellationToken ct)
    {
        var page = PageQuery.Parse(limit, cursor);
        if (!page.IsSuccess)
        {
            return ApiProblem.Result(page.Error);
        }

        var result = await dispatcher.QueryAsync(new ListContactsQuery(workspaceId, page.Value, search, archived, groupId), ct).ConfigureAwait(false);
        return result.ToHttpResult(static p => TypedResults.Ok(new ContactViewPage(p.Items.Select(View).ToList(), p.NextCursor)));
    }

    private static async Task<IResult> CreateAsync(Guid workspaceId, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        var body = await ReadAsync(http, isUpdate: false, ct).ConfigureAwait(false);
        if (!body.IsSuccess)
        {
            return ApiProblem.Result(body.Error);
        }

        var b = body.Value;
        var input = new ContactInput(b.Type, b.DisplayName, b.Email, b.Locale, b.ExternalRef);
        var idempotency = IdempotencyKeys.Create(http, "CreateContact", workspaceId.ToString("D"), b);
        var result = await dispatcher.SendAsync(new CreateContactCommand(workspaceId, input, idempotency), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return ApiProblem.Result(result.Error);
        }

        Preconditions.SetEntityTag(http.Response, result.Value.EntityTag);
        return TypedResults.Created(Location(workspaceId, result.Value.Id), View(result.Value));
    }

    private static async Task<IResult> GetAsync(Guid workspaceId, Guid contactId, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        var result = await dispatcher.QueryAsync(new GetContactQuery(workspaceId, contactId), ct).ConfigureAwait(false);
        return Single(http, result);
    }

    private static async Task<IResult> UpdateAsync(Guid workspaceId, Guid contactId, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        var body = await ReadAsync(http, isUpdate: true, ct).ConfigureAwait(false);
        if (!body.IsSuccess)
        {
            return ApiProblem.Result(body.Error);
        }

        var b = body.Value;
        var input = new ContactPatchInput(b.Type, b.DisplayName, b.Email, b.Locale, b.ExternalRefPresent, b.ExternalRef);
        var result = await dispatcher.SendAsync(new UpdateContactCommand(workspaceId, contactId, Preconditions.Get(http), input), ct)
            .ConfigureAwait(false);
        return Single(http, result);
    }

    private static async Task<IResult> ArchiveAsync(Guid workspaceId, Guid contactId, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        var idempotency = IdempotencyKeys.Create(http, "ArchiveContact", $"{workspaceId:D}/{contactId:D}", EmptyBody.Instance);
        var result = await dispatcher.SendAsync(new ArchiveContactCommand(workspaceId, contactId, Preconditions.Get(http), idempotency), ct)
            .ConfigureAwait(false);
        return Single(http, result);
    }

    private static async Task<IResult> RestoreAsync(Guid workspaceId, Guid contactId, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        var idempotency = IdempotencyKeys.Create(http, "RestoreContact", $"{workspaceId:D}/{contactId:D}", EmptyBody.Instance);
        var result = await dispatcher.SendAsync(new RestoreContactCommand(workspaceId, contactId, Preconditions.Get(http), idempotency), ct)
            .ConfigureAwait(false);
        return Single(http, result);
    }

    private static IResult Single(HttpContext http, Result<ContactDetails> result)
    {
        if (!result.IsSuccess)
        {
            return ApiProblem.Result(result.Error);
        }

        Preconditions.SetEntityTag(http.Response, result.Value.EntityTag);
        return TypedResults.Ok(View(result.Value));
    }

    /// <summary>
    /// Strict body shape (CR-C01-01 binding rules, architect m-7): a JSON object of at most <see cref="MaxBodyBytes"/>; only the
    /// five known members; no duplicate member names (one parse yields both the values and their presence); every member a
    /// string, except that an update may set <c>externalRef</c> to <c>null</c>. Anything else, including a non-JSON content
    /// type, invalid UTF-8 and escapes that are not valid UTF-16 (a lone surrogate), is 400 <c>VALIDATION_FAILED</c> with one
    /// error (no response amplification, security review M-3) and never a 500 (code review M-1).
    /// <para>
    /// Owner decision B (2026-12-10): this runs before workspace authorization, so it uses only the request: no service, no
    /// database, nothing workspace-specific, and the same input gets the same answer for any workspace id. Expected input
    /// failures are handled narrowly. Invalid UTF-8 is rejected by validation, not by an exception. Only
    /// <see cref="JsonException"/> is caught around the parser (malformed JSON, depth over 4). The two text reads go through
    /// <see cref="TryReadText"/>. Cancellation, I/O failures and programming errors propagate.
    /// </para>
    /// </summary>
    internal static async Task<Result<ContactBody>> ReadAsync(HttpContext http, bool isUpdate, CancellationToken ct)
    {
        if (!http.Request.HasJsonContentType())
        {
            return BodyError(FieldErrorCodes.InvalidFormat);
        }

        if (http.Request.ContentLength > MaxBodyBytes)
        {
            return BodyError(FieldErrorCodes.TooLong);
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await http.Request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return BodyError(FieldErrorCodes.TooLong);
            }

            buffer.Write(chunk, 0, read);
        }

        var bytes = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        if (!Utf8.IsValid(bytes.Span))
        {
            return BodyError(FieldErrorCodes.InvalidFormat); // invalid UTF-8 anywhere in the body
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes, ParseOptions);
        }
        catch (JsonException)
        {
            return BodyError(FieldErrorCodes.InvalidFormat); // malformed JSON, or nested deeper than MaxDepth
        }

        using (document)
        {
            return Parse(document.RootElement, isUpdate);
        }
    }

    /// <summary>
    /// Reads a member name or a string value. On a valid UTF-8 document, System.Text.Json throws
    /// <see cref="InvalidOperationException"/> here only for an escape that is not valid UTF-16 (a lone surrogate), so that
    /// is the one exception mapped to <c>false</c>. A wrong element kind is a programming error and throws before the read; a
    /// disposed document (<see cref="ObjectDisposedException"/>, also an <see cref="InvalidOperationException"/>) propagates.
    /// </summary>
    internal static bool TryReadText(JsonElement value, out string text)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"Expected a JSON string, got {value.ValueKind}.", nameof(value));
        }

        try
        {
            text = value.GetString()!;
            return true;
        }
        catch (InvalidOperationException error) when (error is not ObjectDisposedException)
        {
            text = "";
            return false;
        }
    }

    /// <inheritdoc cref="TryReadText(JsonElement, out string)"/>
    internal static bool TryReadName(JsonProperty member, out string name)
    {
        try
        {
            name = member.Name;
            return true;
        }
        catch (InvalidOperationException error) when (error is not ObjectDisposedException)
        {
            name = "";
            return false;
        }
    }

    private static Error BodyError(string code) => Error.Validation([new FieldError("body", code)]);

    internal static Result<ContactBody> Parse(JsonElement root, bool isUpdate)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return Error.Validation([new FieldError("body", FieldErrorCodes.InvalidFormat)]);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var body = new ContactBody();
        foreach (var member in root.EnumerateObject())
        {
            // The first shape error ends the parse: one error per response. Unknown member names are never echoed.
            if (!TryReadName(member, out var name))
            {
                return BodyError(FieldErrorCodes.InvalidFormat); // a member name that is not valid UTF-16
            }

            if (Array.IndexOf(Members, name) < 0)
            {
                return BodyError(FieldErrorCodes.Invalid);
            }

            if (!seen.Add(name))
            {
                return Error.Validation([new FieldError(name, FieldErrorCodes.Invalid)]); // duplicate member
            }

            var value = member.Value;
            if (value.ValueKind == JsonValueKind.Null && isUpdate && name == "externalRef")
            {
                body = body with { ExternalRefPresent = true, ExternalRef = null };
                continue;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                return Error.Validation([new FieldError(name, FieldErrorCodes.InvalidFormat)]);
            }

            if (!TryReadText(value, out var text))
            {
                return BodyError(FieldErrorCodes.InvalidFormat); // a value escape that is not valid UTF-16
            }

            body = name switch
            {
                "type" => body with { Type = text },
                "displayName" => body with { DisplayName = text },
                "email" => body with { Email = text },
                "locale" => body with { Locale = text },
                _ => body with { ExternalRefPresent = true, ExternalRef = text },
            };
        }

        return body;
    }

    /// <summary>The received members; also the canonical idempotency payload (fixed member order, ApiJson).</summary>
    internal sealed record ContactBody(
        string? Type = null, string? DisplayName = null, string? Email = null, string? Locale = null, bool ExternalRefPresent = false,
        string? ExternalRef = null)
    {
        public override string ToString() => $"{nameof(ContactBody)} {{ redacted }}";
    }

    private sealed record EmptyBody
    {
        public static EmptyBody Instance { get; } = new();
    }
}
