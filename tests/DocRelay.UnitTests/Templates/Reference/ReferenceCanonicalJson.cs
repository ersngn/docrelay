// FROZEN REFERENCE COPY (T01-T03, architect review MAJOR-2) of CanonicalJson.cs at main 9e4f85c, used only by the differential
// tests DT-1/DT-2. Mechanical edits only (listed in docs/evidence/T01-T03.md §8.11): namespace, type names, the test-local
// outcome type, the removed port interface and stored-reader delegations. Retirement: deleted at T01 completion unless the
// owner decides otherwise (§8.11).
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using DocRelay.Templates.Contracts.RequirementFields;

namespace DocRelay.UnitTests.Templates.Reference;

/// <summary>
/// The internal canonical writer (T01 design §8): contract member order, absent optionals omitted, total and fixed
/// string escaping, numbers in the ADR-020 C-1 form. Byte-identical output for equal values.
/// </summary>
internal static class ReferenceCanonicalJson
{
    internal static string TypeWireValue(RequirementFieldType type) => type switch
    {
        RequirementFieldType.File => "file",
        RequirementFieldType.ShortText => "short_text",
        RequirementFieldType.LongText => "long_text",
        RequirementFieldType.Number => "number",
        RequirementFieldType.Date => "date",
        RequirementFieldType.SingleChoice => "single_choice",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    internal static string Config(RequirementFieldConfig config, string? minText = null, string? maxText = null)
    {
        var b = new StringBuilder("{\"schemaVersion\":1");
        switch (config)
        {
            case FileFieldConfig f:
                b.Append(",\"maxFiles\":").Append(f.MaxFiles.ToString(CultureInfo.InvariantCulture))
                    .Append(",\"maxBytes\":").Append(f.MaxBytes.ToString(CultureInfo.InvariantCulture))
                    .Append(",\"allowedMime\":[");
                for (var i = 0; i < f.AllowedMime.Length; i++)
                {
                    if (i > 0)
                    {
                        b.Append(',');
                    }

                    String(b, f.AllowedMime[i]);
                }

                b.Append(']');
                break;
            case ShortTextFieldConfig s:
                Lengths(b, s.MinLength, s.MaxLength);
                break;
            case LongTextFieldConfig l:
                Lengths(b, l.MinLength, l.MaxLength);
                break;
            case NumberFieldConfig n:
                if (n.Min is { } min)
                {
                    b.Append(",\"min\":").Append(minText ?? Decimal(min));
                }

                if (n.Max is { } max)
                {
                    b.Append(",\"max\":").Append(maxText ?? Decimal(max));
                }

                b.Append(",\"scale\":").Append(n.Scale.ToString(CultureInfo.InvariantCulture));
                break;
            case DateFieldConfig d:
                if (d.Min is { } dmin)
                {
                    b.Append(",\"min\":\"").Append(dmin.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('"');
                }

                if (d.Max is { } dmax)
                {
                    b.Append(",\"max\":\"").Append(dmax.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('"');
                }

                break;
            case SingleChoiceFieldConfig c:
                b.Append(",\"options\":[");
                for (var i = 0; i < c.Options.Length; i++)
                {
                    if (i > 0)
                    {
                        b.Append(',');
                    }

                    b.Append("{\"value\":");
                    String(b, c.Options[i].Value);
                    b.Append(",\"label\":");
                    String(b, c.Options[i].Label);
                    b.Append('}');
                }

                b.Append(']');
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(config));
        }

        return b.Append('}').ToString();
    }

    internal static string Field(RequirementField field, string canonicalConfig)
    {
        var b = new StringBuilder("{\"fieldKey\":");
        String(b, field.FieldKey);
        b.Append(",\"label\":");
        String(b, field.Label);
        if (field.HelpText is not null)
        {
            b.Append(",\"helpText\":");
            String(b, field.HelpText);
        }

        b.Append(",\"isRequired\":").Append(field.IsRequired ? "true" : "false")
            .Append(",\"position\":").Append(field.Position.ToString(CultureInfo.InvariantCulture))
            .Append(",\"type\":\"").Append(TypeWireValue(field.Config.Type)).Append("\",\"config\":")
            .Append(canonicalConfig).Append('}');
        return b.ToString();
    }

    internal static string FieldList(ImmutableArray<string> canonicalFields) => "[" + string.Join(',', canonicalFields) + "]";

    /// <summary>Plain decimal notation without exponent, sign only when negative, no redundant zeros.</summary>
    internal static string Decimal(decimal value)
    {
        var text = value.ToString("0.############################", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;
    }

    /// <summary>Total escaping: <c>"</c>, <c>\</c>, LF, TAB, CR named; every other control as lowercase \u00XX.</summary>
    internal static void String(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case < ' ':
                    builder.Append("\\u00").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        builder.Append('"');
    }

    private static void Lengths(StringBuilder b, int min, int max) =>
        b.Append(",\"minLength\":").Append(min.ToString(CultureInfo.InvariantCulture))
            .Append(",\"maxLength\":").Append(max.ToString(CultureInfo.InvariantCulture));
}
