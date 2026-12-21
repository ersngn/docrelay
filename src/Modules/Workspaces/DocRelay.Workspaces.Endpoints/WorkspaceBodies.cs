using System.Text.Json;
using System.Text.Unicode;
using DocRelay.BuildingBlocks.Application.Results;
using Microsoft.AspNetCore.Http;

namespace DocRelay.Workspaces.Endpoints;

/// <summary>
/// Strict, bounded bodies of the two W02 PATCH routes (design W02 §2, §5.5; the C01 Contacts reader's rules): a JSON object of
/// at most <see cref="MaxBodyBytes"/>; only the operation's known members; at least one member (<c>minProperties: 1</c>); no
/// duplicate member names; every member a string, except that <c>defaultReminderPolicyId</c> may be <c>null</c> and must
/// otherwise be a UUID. Anything else (a non-JSON content type, invalid UTF-8, a lone surrogate escape, malformed JSON, nesting)
/// is 400 <c>VALIDATION_FAILED</c> with exactly one error and never a 500. It runs before workspace authorization, so it uses
/// only the request: the same input gets the same answer for any workspace id. Values are validated by the pipeline after
/// authorization.
/// </summary>
internal static class WorkspaceBodies
{
    /// <summary>The largest accepted body: a 160-character name with every code point escaped as a surrogate pair is under 4 KiB.</summary>
    public const int MaxBodyBytes = 8 * 1024;

    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 4 };

    internal static readonly string[] WorkspaceMembers = ["name", "locale", "timeZone"];

    internal static readonly string[] SettingsMembers = ["defaultAccessPolicy", "defaultReminderPolicyId"];

    /// <summary>The received members of a <c>WorkspaceUpdate</c>.</summary>
    internal sealed record WorkspaceBody(string? Name, string? Locale, string? TimeZone)
    {
        public override string ToString() => $"{nameof(WorkspaceBody)} {{ redacted }}";
    }

    /// <summary>The received members of a <c>SettingsUpdate</c>; the reminder default is three-state.</summary>
    internal sealed record SettingsBody(string? DefaultAccessPolicy, bool DefaultReminderPolicyPresent, Guid? DefaultReminderPolicyId);

    internal static async Task<Result<WorkspaceBody>> ReadWorkspaceAsync(HttpContext http, CancellationToken ct)
    {
        var members = await ReadAsync(http, WorkspaceMembers, nullable: null, ct).ConfigureAwait(false);
        if (!members.IsSuccess)
        {
            return members.Error;
        }

        var m = members.Value;
        return new WorkspaceBody(m.GetValueOrDefault("name"), m.GetValueOrDefault("locale"), m.GetValueOrDefault("timeZone"));
    }

    internal static async Task<Result<SettingsBody>> ReadSettingsAsync(HttpContext http, CancellationToken ct)
    {
        var members = await ReadAsync(http, SettingsMembers, nullable: "defaultReminderPolicyId", ct).ConfigureAwait(false);
        if (!members.IsSuccess)
        {
            return members.Error;
        }

        var m = members.Value;
        if (!m.TryGetValue("defaultReminderPolicyId", out var reminder))
        {
            return new SettingsBody(m.GetValueOrDefault("defaultAccessPolicy"), false, null);
        }

        if (reminder is null)
        {
            return new SettingsBody(m.GetValueOrDefault("defaultAccessPolicy"), true, null);
        }

        // Contract: format uuid. The canonical hyphenated form only; a non-UUID string is a shape error (400).
        return Guid.TryParseExact(reminder, "D", out var id)
            ? new SettingsBody(m.GetValueOrDefault("defaultAccessPolicy"), true, id)
            : Error.Validation([new FieldError("defaultReminderPolicyId", FieldErrorCodes.InvalidFormat)]);
    }

    /// <summary>
    /// The members present, by name; a value is null only for the one <paramref name="nullable"/> member sent as JSON null.
    /// Only <see cref="JsonException"/> is caught around the parser; cancellation, I/O failures and programming errors propagate.
    /// </summary>
    private static async Task<Result<Dictionary<string, string?>>> ReadAsync(HttpContext http, string[] known, string? nullable, CancellationToken ct)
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
            return BodyError(FieldErrorCodes.InvalidFormat);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes, ParseOptions);
        }
        catch (JsonException)
        {
            return BodyError(FieldErrorCodes.InvalidFormat);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return BodyError(FieldErrorCodes.InvalidFormat);
            }

            var members = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var member in root.EnumerateObject())
            {
                // The first shape error ends the parse: one error per response. Unknown member names are never echoed.
                if (!TryRead(() => member.Name, out var name))
                {
                    return BodyError(FieldErrorCodes.InvalidFormat);
                }

                if (Array.IndexOf(known, name) < 0)
                {
                    return BodyError(FieldErrorCodes.Invalid);
                }

                if (members.ContainsKey(name))
                {
                    return Error.Validation([new FieldError(name, FieldErrorCodes.Invalid)]); // duplicate member
                }

                var value = member.Value;
                if (value.ValueKind == JsonValueKind.Null && name == nullable)
                {
                    members[name] = null;
                    continue;
                }

                if (value.ValueKind != JsonValueKind.String)
                {
                    return Error.Validation([new FieldError(name, FieldErrorCodes.InvalidFormat)]); // includes an explicit null
                }

                if (!TryRead(() => value.GetString()!, out var text))
                {
                    return BodyError(FieldErrorCodes.InvalidFormat);
                }

                members[name] = text;
            }

            return members.Count == 0 ? BodyError(FieldErrorCodes.Required) : members;
        }
    }

    /// <summary>
    /// On a valid UTF-8 document, System.Text.Json throws <see cref="InvalidOperationException"/> here only for an escape that is
    /// not valid UTF-16 (a lone surrogate); that is the one exception mapped to <c>false</c>.
    /// </summary>
    private static bool TryRead(Func<string> read, out string text)
    {
        try
        {
            text = read();
            return true;
        }
        catch (InvalidOperationException error) when (error is not ObjectDisposedException)
        {
            text = "";
            return false;
        }
    }

    private static Error BodyError(string code) => Error.Validation([new FieldError("body", code)]);
}

/// <summary>
/// OpenAPI <c>AuditView</c> (CR-U01-01): identifiers and allow-listed codes only. <c>actorId</c> and <c>resourceId</c> are always
/// present (null allowed); <c>reasonCode</c> only when set.
/// </summary>
public sealed record AuditView(
    Guid Id,
    string ActorType,
    Guid? ActorId,
    string Action,
    string ResourceType,
    Guid? ResourceId,
    DateTimeOffset OccurredAt,
    string Outcome,
    Guid CorrelationId,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ReasonCode);

/// <summary>OpenAPI <c>AuditViewPage</c>.</summary>
public sealed record AuditViewPage(IReadOnlyList<AuditView> Items, string? NextCursor);
