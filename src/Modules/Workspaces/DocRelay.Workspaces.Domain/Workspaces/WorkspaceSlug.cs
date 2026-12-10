using System.Globalization;
using System.Text;

namespace DocRelay.Workspaces.Domain.Workspaces;

/// <summary>
/// The server-generated workspace slug (owner decision D-6): an ASCII prefix folded from the name (at most
/// <see cref="MaxPrefixLength"/> characters; <c>workspace</c> when nothing remains) and the <b>full</b> 128-bit workspace id
/// in lowercase Crockford base32 (26 characters, never truncated). The suffix is a bijective encoding of the id, and the id
/// is unique (the registry primary key and the reservation's <c>UNIQUE (created_workspace_id)</c>), so two workspaces never
/// share a slug; the database's <c>UNIQUE (slug)</c> still enforces it. The slug depends only on the name and the reserved
/// id, so it is identical on every retry of the same reservation. It is not part of any API response.
/// </summary>
public static class WorkspaceSlug
{
    public const int MaxPrefixLength = 60;

    public const string EmptyPrefix = "workspace";

    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    public static string Create(string name, Guid workspaceId)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (workspaceId == Guid.Empty)
        {
            throw new ArgumentException("A workspace id is required.", nameof(workspaceId));
        }

        return $"{Prefix(name)}-{EncodeId(workspaceId)}";
    }

    /// <summary>Turkish-aware folding to <c>[a-z0-9]</c> runs joined by single hyphens.</summary>
    public static string Prefix(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var folded = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            folded.Append(c switch
            {
                'İ' or 'I' or 'ı' => 'i',
                'Ş' or 'ş' => 's',
                'Ğ' or 'ğ' => 'g',
                'Ç' or 'ç' => 'c',
                'Ö' or 'ö' => 'o',
                'Ü' or 'ü' => 'u',
                _ => c,
            });
        }

        var decomposed = folded.ToString().Normalize(NormalizationForm.FormKD);
        var builder = new StringBuilder(MaxPrefixLength);
        var pendingHyphen = false;
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            var lower = char.ToLowerInvariant(c);
            if (lower is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                if (pendingHyphen && builder.Length > 0)
                {
                    if (builder.Length + 1 >= MaxPrefixLength)
                    {
                        break;
                    }

                    builder.Append('-');
                }

                pendingHyphen = false;
                if (builder.Length >= MaxPrefixLength)
                {
                    break;
                }

                builder.Append(lower);
            }
            else
            {
                pendingHyphen = true;
            }
        }

        return builder.Length == 0 ? EmptyPrefix : builder.ToString();
    }

    /// <summary>Crockford base32 of the 16 id bytes in RFC 9562 (big-endian) order: 26 characters.</summary>
    public static string EncodeId(Guid workspaceId)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!workspaceId.TryWriteBytes(bytes, bigEndian: true, out _))
        {
            throw new InvalidOperationException("The id could not be encoded.");
        }

        var result = new StringBuilder(26);
        var buffer = 0;
        var bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                result.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            result.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return result.ToString();
    }
}
