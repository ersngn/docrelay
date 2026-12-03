using System.Globalization;
using DocRelay.Identity.Domain.Verification;

namespace DocRelay.Identity.Infrastructure.Verification;

/// <summary>
/// The persisted v2 representation of <see cref="VerificationTokenState"/> in <c>identity.user_tokens.value</c>
/// (ADR-015 Amendment A3, unchanged):
/// <c>v2.{keyVersion}.{issuedUnixMs}.{expiresUnixMs}.{a|c}.{digest base64url}.{issuedUnixMs-…}</c>, the last field
/// listing the issuances inside the window, oldest first. Anything else is <see cref="StoredTokenStatus.Unreadable"/>
/// (fail closed): earlier formats, missing or extra fields, signs, whitespace, an empty digest or history.
/// </summary>
public static class VerificationTokenStateCodec
{
    private const string Version = "v2";

    public static string Format(VerificationTokenState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return string.Create(CultureInfo.InvariantCulture,
            $"{Version}.{state.Credential.KeyVersion}.{state.IssuedAt.ToUnixTimeMilliseconds()}.{state.ExpiresAt.ToUnixTimeMilliseconds()}." +
            $"{(state.Consumed ? 'c' : 'a')}.{state.Credential.Digest}.{string.Join('-', state.Issuances.Select(static i => i.ToUnixTimeMilliseconds()))}");
    }

    /// <summary>Reads a stored value (never null: a stored row exists).</summary>
    public static StoredVerificationToken Parse(string? value)
    {
        var parts = value?.Split('.');
        if (parts is not [Version, var kv, var issued, var expires, var status, var digest, var history]
            || !int.TryParse(kv, NumberStyles.None, CultureInfo.InvariantCulture, out var keyVersion)
            || !long.TryParse(issued, NumberStyles.None, CultureInfo.InvariantCulture, out var issuedAt)
            || !long.TryParse(expires, NumberStyles.None, CultureInfo.InvariantCulture, out var expiresAt)
            || status is not ("a" or "c") || digest.Length == 0)
        {
            return StoredVerificationToken.Unreadable;
        }

        var issuances = new List<DateTimeOffset>();
        foreach (var item in history.Split('-'))
        {
            if (!long.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var at))
            {
                return StoredVerificationToken.Unreadable;
            }

            issuances.Add(DateTimeOffset.FromUnixTimeMilliseconds(at));
        }

        return StoredVerificationToken.Of(new VerificationTokenState(
            new VerificationCredential(keyVersion, digest),
            DateTimeOffset.FromUnixTimeMilliseconds(issuedAt),
            DateTimeOffset.FromUnixTimeMilliseconds(expiresAt),
            status == "c",
            issuances));
    }
}
