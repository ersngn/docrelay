using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DocRelay.Templates.Contracts.RequirementFields;

namespace DocRelay.Templates.Infrastructure.RequirementFields;

/// <summary>
/// The frozen version 1 readers (T01 design §9; ADR-020 Consequences). Own constants (the version 1 shape and bounds as
/// published in openapi.yaml on 2026-12-11) and own number, date and string decoding. They call nothing in
/// DocRelay.Templates.Domain (TM-77) and apply no write-only rule (C-1 envelope, NFC, controls, uniqueness), so a later
/// write-rule change never faults stored data. Storage safety is not a write rule: NUL and unpaired surrogates in any
/// stored text member fault the read as <c>Malformed</c>. Constants are duplicated on purpose, never referenced.
/// Stored data is never repaired; a fault carries no content. JSON reader exceptions become <c>Malformed</c>.
/// </summary>
internal static class RequirementFieldV1Format
{
    private const int ConfigMaxBytes = 1024 * 1024;
    private const int ConfigDepth = 4;
    private const int ListMaxBytes = 16 * 1024 * 1024;
    private const int ListDepth = 5;

    private static readonly string[] V1Types = ["file", "short_text", "long_text", "number", "date", "single_choice"];

    private static readonly string[] V1Mime =
    [
        "application/pdf", "image/jpeg", "image/png",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "text/csv",
    ];

    internal static StoredRequirementConfigOutcome ReadConfig(string typeWireValue, int configVersion, string configJson)
    {
        ArgumentNullException.ThrowIfNull(typeWireValue);
        ArgumentNullException.ThrowIfNull(configJson);
        var (fault, config) = Config(typeWireValue, configVersion, configJson);
        return fault == StoredConfigFault.None
            ? new StoredRequirementConfigOutcome(StoredConfigFault.None, config, CanonicalJson.Config(config!))
            : new StoredRequirementConfigOutcome(fault, null, null);
    }

    internal static StoredRequirementFieldOutcome ReadField(StoredRequirementFieldColumns row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return Field(row.FieldKey, row.Label, row.HelpText, row.IsRequired, row.Position, row.TypeWireValue, row.ConfigVersion, row.ConfigJson);
    }

    internal static StoredRequirementFieldListOutcome ReadFieldList(string canonicalFieldsArrayJson, int configVersion)
    {
        ArgumentNullException.ThrowIfNull(canonicalFieldsArrayJson);
        if (configVersion != 1)
        {
            return new StoredRequirementFieldListOutcome(StoredConfigFault.UnknownVersion, []);
        }

        if (Encoding.UTF8.GetByteCount(canonicalFieldsArrayJson) > ListMaxBytes)
        {
            return new StoredRequirementFieldListOutcome(StoredConfigFault.Malformed, []);
        }

        try
        {
            using var document = JsonDocument.Parse(canonicalFieldsArrayJson, Options(ListDepth));
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() > 100)
            {
                return new StoredRequirementFieldListOutcome(StoredConfigFault.Malformed, []);
            }

            var fields = ImmutableArray.CreateBuilder<StoredRequirementFieldOutcome>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                var outcome = ListElement(element, configVersion);
                if (outcome.Fault != StoredConfigFault.None)
                {
                    return new StoredRequirementFieldListOutcome(outcome.Fault, []);
                }

                fields.Add(outcome);
            }

            return new StoredRequirementFieldListOutcome(StoredConfigFault.None, fields.ToImmutable());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // Invalid surrogates in names or values surface on decode (security review m-1); never propagated.
            return new StoredRequirementFieldListOutcome(StoredConfigFault.Malformed, []);
        }
    }

    private static StoredRequirementFieldOutcome ListElement(JsonElement element, int configVersion)
    {
        if (element.ValueKind != JsonValueKind.Object || !Exact(element, ["fieldKey", "label", "helpText", "isRequired", "position", "type", "config"], ["helpText"]))
        {
            return Faulted(StoredConfigFault.Malformed);
        }

        var config = element.GetProperty("config");
        if (config.ValueKind == JsonValueKind.Object && config.TryGetProperty("schemaVersion", out var sv)
            && sv.ValueKind == JsonValueKind.Number && (!ExactDecimal(sv, out var listVersion) || listVersion != configVersion))
        {
            return Faulted(StoredConfigFault.UnknownVersion);
        }

        var key = element.GetProperty("fieldKey");
        var label = element.GetProperty("label");
        var help = element.TryGetProperty("helpText", out var h) ? h : default;
        var isRequired = element.GetProperty("isRequired");
        var position = element.GetProperty("position");
        var type = element.GetProperty("type");
        if (key.ValueKind != JsonValueKind.String || label.ValueKind != JsonValueKind.String
            || (help.ValueKind != JsonValueKind.Undefined && help.ValueKind != JsonValueKind.String)
            || isRequired.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || position.ValueKind != JsonValueKind.Number || !ExactDecimal(position, out var posValue) || posValue != decimal.Truncate(posValue) || posValue is < 0 or > 99
            || type.ValueKind != JsonValueKind.String || config.ValueKind != JsonValueKind.Object)
        {
            return Faulted(StoredConfigFault.Malformed);
        }

        return Field(Decode(key), Decode(label), help.ValueKind == JsonValueKind.String ? Decode(help) : null,
            isRequired.GetBoolean(), (int)posValue, Decode(type), configVersion, config.GetRawText());
    }

    private static StoredRequirementFieldOutcome Field(string fieldKey, string label, string? helpText, bool isRequired, int position, string typeWireValue, int configVersion, string configJson)
    {
        // Precedence 1–3 and 5 come from Config; precedence 4 (column bounds) sits between Empty and the config check.
        var (fault, config) = Config(typeWireValue, configVersion, configJson, columnsValid: () =>
            FieldKey(fieldKey) && Length(label, 1, 160) && (helpText is null || Length(helpText, 0, 2000)) && position is >= 0 and <= 99);
        if (fault != StoredConfigFault.None)
        {
            return Faulted(fault);
        }

        var field = new RequirementField(fieldKey, label, helpText, isRequired, position, config!);
        return new StoredRequirementFieldOutcome(StoredConfigFault.None, field, CanonicalJson.Field(field, CanonicalJson.Config(config!)));
    }

    private static (StoredConfigFault Fault, RequirementFieldConfig? Config) Config(string typeWireValue, int configVersion, string configJson, Func<bool>? columnsValid = null)
    {
        if (configVersion != 1)
        {
            return (StoredConfigFault.UnknownVersion, null);
        }

        if (Encoding.UTF8.GetByteCount(configJson) > ConfigMaxBytes)
        {
            return (ResolveAfterVersion(typeWireValue) ?? StoredConfigFault.Malformed, null);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(configJson, Options(ConfigDepth));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return (ResolveAfterVersion(typeWireValue) ?? StoredConfigFault.Malformed, null);
        }

        try
        {
            return Evaluate(document, typeWireValue, columnsValid);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return (StoredConfigFault.Malformed, null);
        }
        finally
        {
            document.Dispose();
        }
    }

    private static (StoredConfigFault Fault, RequirementFieldConfig? Config) Evaluate(JsonDocument document, string typeWireValue, Func<bool>? columnsValid)
    {
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("schemaVersion", out var sv)
                && sv.ValueKind == JsonValueKind.Number && (!ExactDecimal(sv, out var version) || version != 1))
            {
                return (StoredConfigFault.UnknownVersion, null);
            }

            if (Array.IndexOf(V1Types, typeWireValue) < 0)
            {
                return (StoredConfigFault.UnknownType, null);
            }

            if (root.ValueKind == JsonValueKind.Object && !root.EnumerateObject().Any())
            {
                return (StoredConfigFault.Empty, null);
            }

            if (columnsValid is not null && !columnsValid())
            {
                return (StoredConfigFault.Malformed, null);
            }

            var config = TryConfig(typeWireValue, root);
            if (config is not null)
            {
                return (StoredConfigFault.None, config);
            }

            var others = V1Types.Count(t => t != typeWireValue && TryConfig(t, root) is not null);
            return (others == 1 ? StoredConfigFault.TypeMismatch : StoredConfigFault.Malformed, null);
        }
    }

    private static StoredConfigFault? ResolveAfterVersion(string typeWireValue) =>
        Array.IndexOf(V1Types, typeWireValue) < 0 ? StoredConfigFault.UnknownType : null;

    private static RequirementFieldConfig? TryConfig(string type, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return type switch
        {
            "file" => FileV1(root),
            "short_text" or "long_text" => TextV1(type, root),
            "number" => NumberV1(root),
            "date" => DateConfigV1(root),
            "single_choice" => ChoiceV1(root),
            _ => null,
        };
    }

    private static FileFieldConfig? FileV1(JsonElement root)
    {
            if (!Exact(root, ["schemaVersion", "maxFiles", "maxBytes", "allowedMime"], [])
                || !Version(root) || !Int(root, "maxFiles", 1, 10, out var maxFiles) || !Int(root, "maxBytes", 1, 25_000_000, out var maxBytes))
            {
                return null;
            }

            var mime = root.GetProperty("allowedMime");
            if (mime.ValueKind != JsonValueKind.Array || mime.GetArrayLength() is < 1 or > 6)
            {
                return null;
            }

            var values = new List<string>();
            foreach (var item in mime.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || Array.IndexOf(V1Mime, item.GetString()) < 0)
                {
                    return null;
                }

                values.Add(item.GetString()!);
            }

            return new FileFieldConfig(maxFiles, maxBytes, [.. values]);
    }

    private static RequirementFieldConfig? TextV1(string type, JsonElement root)
    {
            var max = type == "short_text" ? 200 : 5000;
            if (!Exact(root, ["schemaVersion", "minLength", "maxLength"], []) || !Version(root)
                || !Int(root, "minLength", 0, max, out var minLength) || !Int(root, "maxLength", 1, max, out var maxLength))
            {
                return null;
            }

            return type == "short_text" ? new ShortTextFieldConfig(minLength, maxLength) : new LongTextFieldConfig(minLength, maxLength);
    }

    private static NumberFieldConfig? NumberV1(JsonElement root)
    {
            if (!Exact(root, ["schemaVersion", "min", "max", "scale"], ["min", "max"]) || !Version(root) || !Int(root, "scale", 0, 6, out var scale))
            {
                return null;
            }

            decimal? nmin = null, nmax = null;
            if (root.TryGetProperty("min", out var a))
            {
                if (!ExactDecimal(a, out var v))
                {
                    return null;
                }

                nmin = v;
            }

            if (root.TryGetProperty("max", out var b))
            {
                if (!ExactDecimal(b, out var v))
                {
                    return null;
                }

                nmax = v;
            }

            return new NumberFieldConfig(nmin, nmax, scale);
    }

    private static DateFieldConfig? DateConfigV1(JsonElement root)
    {
            if (!Exact(root, ["schemaVersion", "min", "max"], ["min", "max"]) || !Version(root))
            {
                return null;
            }

            DateOnly? dmin = null, dmax = null;
            if (root.TryGetProperty("min", out var dm))
            {
                if (!DateV1(dm, out var d))
                {
                    return null;
                }

                dmin = d;
            }

            if (root.TryGetProperty("max", out var dx))
            {
                if (!DateV1(dx, out var d))
                {
                    return null;
                }

                dmax = d;
            }

            return new DateFieldConfig(dmin, dmax);
    }

    private static SingleChoiceFieldConfig? ChoiceV1(JsonElement root)
    {
            if (!Exact(root, ["schemaVersion", "options"], []) || !Version(root))
            {
                return null;
            }

            var options = root.GetProperty("options");
            if (options.ValueKind != JsonValueKind.Array || options.GetArrayLength() is < 1 or > 100)
            {
                return null;
            }

            var list = new List<ChoiceOption>();
            foreach (var option in options.EnumerateArray())
            {
                if (option.ValueKind != JsonValueKind.Object || !Exact(option, ["value", "label"], []))
                {
                    return null;
                }

                var value = option.GetProperty("value");
                var label = option.GetProperty("label");
                if (value.ValueKind != JsonValueKind.String || label.ValueKind != JsonValueKind.String
                    || !Length(value.GetString()!, 1, 80) || !Length(label.GetString()!, 1, 160))
                {
                    return null;
                }

                list.Add(new ChoiceOption(value.GetString()!, label.GetString()!));
            }

            return new SingleChoiceFieldConfig([.. list]);
    }

    private static JsonDocumentOptions Options(int depth) => new() { MaxDepth = depth, AllowDuplicateProperties = false };

    /// <summary>Exactly the named members (each at most once), the optional ones possibly absent.</summary>
    private static bool Exact(JsonElement element, string[] members, string[] optional)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (Array.IndexOf(members, property.Name) < 0 || !seen.Add(property.Name))
            {
                return false;
            }
        }

        return members.All(m => seen.Contains(m) || Array.IndexOf(optional, m) >= 0);
    }

    private static bool Version(JsonElement root) => Int(root, "schemaVersion", 1, 1, out _);

    /// <summary>An integral value in [min, max]; plain and exponent lexemes accepted (decided exactly).</summary>
    private static bool Int(JsonElement root, string name, int min, int max, out int value)
    {
        value = 0;
        var element = root.GetProperty(name);
        if (element.ValueKind != JsonValueKind.Number || !ExactDecimal(element, out var d) || d != decimal.Truncate(d) || d < min || d > max)
        {
            return false;
        }

        value = (int)d;
        return true;
    }

    /// <summary>The token's value exactly as a decimal, or false (never rounded).</summary>
    private static bool ExactDecimal(JsonElement element, out decimal value)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        var token = element.GetRawText();
        var (digits, power, negative) = Normalize(token);
        if (digits.Length == 0)
        {
            return true;
        }

        if (digits.Length > 28 || power > 28 || power < -28 || digits.Length + power > 28)
        {
            return false;
        }

        var text = power >= 0
            ? digits + new string('0', (int)power)
            : (-power >= digits.Length ? "0." + new string('0', (int)-power - digits.Length) + digits : digits[..^(int)-power] + "." + digits[^(int)-power..]);
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        value = negative ? -value : value;
        return true;
    }

    private static (string Digits, long Power, bool Negative) Normalize(string token)
    {
        var negative = token.StartsWith('-');
        var body = negative ? token[1..] : token;
        var e = body.IndexOfAny(['e', 'E']);
        long exponent = 0;
        if (e >= 0)
        {
            var exp = body[(e + 1)..];
            var sign = exp.StartsWith('-') ? -1 : 1;
            exp = exp.TrimStart('+', '-').TrimStart('0');
            exponent = exp.Length > 9 ? sign * 1_000_000_000L : sign * (exp.Length == 0 ? 0 : long.Parse(exp, CultureInfo.InvariantCulture));
            body = body[..e];
        }

        var dot = body.IndexOf('.', StringComparison.Ordinal);
        var fraction = dot >= 0 ? body[(dot + 1)..] : "";
        var all = (dot >= 0 ? body[..dot] : body) + fraction;
        var power = exponent - fraction.Length;
        var trimmedStart = all.TrimStart('0');
        var trimmed = trimmedStart.TrimEnd('0');
        power += trimmedStart.Length - trimmed.Length;
        return (trimmed, power, negative && trimmed.Length > 0);
    }

    private static bool DateV1(JsonElement element, out DateOnly date)
    {
        date = default;
        return element.ValueKind == JsonValueKind.String
            && DateOnly.TryParseExact(element.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool FieldKey(string key)
    {
        if (!Length(key, 1, 80) || key[0] is < 'a' or > 'z')
        {
            return false;
        }

        return key.All(static c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
    }

    /// <summary>
    /// Every stored text member passes here. NUL and unpaired UTF-16 surrogates are storage-incompatible (ADR-020, never
    /// subject to fallback) and fault the read as <c>Malformed</c>; no other character rule is applied (historical
    /// version 1 data with controls, NFD text or duplicates stays readable).
    /// </summary>
    private static bool Length(string text, int min, int max)
    {
        if (!StorageSafe(text))
        {
            return false;
        }

        var count = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            count++;
        }

        return count >= min && count <= max;
    }

    /// <summary>
    /// Decodes a list-element string; an escaped unpaired surrogate becomes a lone surrogate that
    /// <see cref="StorageSafe"/> rejects at its precedence step, so NUL and surrogates fault in the same §6 order.
    /// </summary>
    private static string Decode(JsonElement element)
    {
        try
        {
            return element.GetString()!;
        }
        catch (InvalidOperationException)
        {
            return "\uD800";
        }
    }

    private static bool StorageSafe(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\0' || char.IsLowSurrogate(c))
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return false;
                }

                i++;
            }
        }

        return true;
    }

    private static StoredRequirementFieldOutcome Faulted(StoredConfigFault fault) => new(fault, null, null);
}
