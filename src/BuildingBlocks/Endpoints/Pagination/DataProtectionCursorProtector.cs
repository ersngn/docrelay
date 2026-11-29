using System.Security.Cryptography;
using System.Text.Json;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Security;
using Microsoft.AspNetCore.DataProtection;

namespace DocRelay.BuildingBlocks.Endpoints.Pagination;

/// <summary>
/// Opaque, authenticated-encrypted cursors (ASP.NET Core Data Protection, purpose <c>DocRelay.Cursor.v1</c>).
/// The binding travels inside the protected payload and must equal the current request's binding exactly;
/// otherwise the cursor is rejected (API-23). Key ring storage for production follows D-01.
/// </summary>
public sealed class DataProtectionCursorProtector(IDataProtectionProvider provider) : ICursorProtector
{
    public const string Purpose = "DocRelay.Cursor.v1";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public string Protect(CursorBinding binding, KeysetPosition position)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var payload = new CursorPayload(
            binding.WorkspaceId, binding.Audience, binding.SubjectId, binding.List, binding.FilterDigest, binding.Sort,
            position.Timestamp.ToUniversalTime().UtcTicks, position.Id);
        return _protector.Protect(JsonSerializer.Serialize(payload));
    }

    public bool TryUnprotect(string cursor, CursorBinding expected, out KeysetPosition position)
    {
        ArgumentNullException.ThrowIfNull(expected);
        position = default;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > PageRequest.MaxCursorLength)
        {
            return false;
        }

        CursorPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<CursorPayload>(_protector.Unprotect(cursor));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return false;
        }

        if (payload is null
            || payload.W != expected.WorkspaceId
            || payload.A != expected.Audience
            || !string.Equals(payload.S, expected.SubjectId, StringComparison.Ordinal)
            || !string.Equals(payload.L, expected.List, StringComparison.Ordinal)
            || !string.Equals(payload.F, expected.FilterDigest, StringComparison.Ordinal)
            || !string.Equals(payload.O, expected.Sort, StringComparison.Ordinal)
            || payload.T < DateTimeOffset.MinValue.UtcTicks || payload.T > DateTimeOffset.MaxValue.UtcTicks)
        {
            return false;
        }

        position = new KeysetPosition(new DateTimeOffset(payload.T, TimeSpan.Zero), payload.I);
        return true;
    }

    private sealed record CursorPayload(Guid W, ActorAudience A, string S, string L, string F, string O, long T, Guid I);
}
