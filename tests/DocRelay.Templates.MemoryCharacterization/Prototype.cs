using System.Globalization;
using System.Text;

namespace DocRelay.Templates.MemoryCharacterization;

/// <summary>
/// Design-phase PROTOTYPE (not production code): allocation-free equivalents of TrimW and the rune predicates, used only
/// to estimate the benefit of the proposed O-1/O-2 changes. Its results are checked against the production rules on the
/// same inputs (Prototype.Agrees).
/// </summary>
internal static class Prototype
{
    public static bool IsW(int c) => c is >= 0x09 and <= 0x0D or 0x20 or 0x85 or 0xA0 or 0x1680 or >= 0x2000 and <= 0x200A
        or 0x2028 or 0x2029 or 0x202F or 0x205F or 0x3000;

    public static string TrimW(string text)
    {
        var span = text.AsSpan();
        var start = 0;
        while (start < span.Length && Rune.DecodeFromUtf16(span[start..], out var r, out var n) == System.Buffers.OperationStatus.Done && IsW(r.Value))
        {
            start += n;
        }

        var end = span.Length;
        while (end > start && Rune.DecodeLastFromUtf16(span[start..end], out var r, out var n) == System.Buffers.OperationStatus.Done && IsW(r.Value))
        {
            end -= n;
        }

        return start == 0 && end == span.Length ? text : text[start..end];
    }

    public static bool AllW(string text)
    {
        foreach (var r in text.EnumerateRunes())
        {
            if (!IsW(r.Value))
            {
                return false;
            }
        }

        return true;
    }

    public static bool HasControl(string text)
    {
        foreach (var r in text.EnumerateRunes())
        {
            if (r.Value <= 0x1F || r.Value is >= 0x7F and <= 0x9F || r.Value is 0x2028 or 0x2029)
            {
                return true;
            }
        }

        return false;
    }
}
