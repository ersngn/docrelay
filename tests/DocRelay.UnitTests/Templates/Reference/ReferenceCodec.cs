// FROZEN REFERENCE COPY (T01-T03, architect review MAJOR-2) of RequirementFieldCodec.cs at main 9e4f85c, used only by the differential
// tests DT-1/DT-2. Mechanical edits only (listed in docs/evidence/T01-T03.md §8.11): namespace, type names, the test-local
// outcome type, the removed port interface and stored-reader delegations. Retirement: deleted at T01 completion unless the
// owner decides otherwise (§8.11).
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using DocRelay.Templates.Contracts.RequirementFields;

namespace DocRelay.UnitTests.Templates.Reference;

/// <summary>
/// The one authoritative requirement-field codec (T01; ADR-020). Stateless and pure: token parser, calls into
/// <see cref="RequirementFieldRules"/>, the internal canonical writer; stored reads delegate to the frozen version 1
/// readers (RequirementFieldV1Format, not copied).
/// </summary>
public sealed class ReferenceCodec
{
    private const int ListDepth = 5; // array → field → config → options → option
    private const string Required = "REQUIRED";
    private const string TooShort = "TOO_SHORT";
    private const string TooLong = "TOO_LONG";
    private const string OutOfRange = "OUT_OF_RANGE";
    private const string InvalidFormat = "INVALID_FORMAT";
    private const string Invalid = "INVALID";

    private static readonly string[] FieldMembers = ["fieldKey", "label", "helpText", "isRequired", "position", "type", "config"];

    public ReferenceOutcome ParseList(ReadOnlyMemory<byte> utf8FieldsArrayJson, string pathPrefix, int maxProblems)
    {
        ArgumentNullException.ThrowIfNull(pathPrefix);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxProblems, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxProblems, 100);

        // JsonDocument validates UTF-8 inside strings only when they are read; the whole input is checked first so
        // invalid UTF-8 always yields the single well-formedness problem (C-6 step 1, row 1a).
        if (!System.Text.Unicode.Utf8.IsValid(utf8FieldsArrayJson.Span))
        {
            return Fail([new(RequirementFieldProblemClass.InvalidRequest, pathPrefix, InvalidFormat)], false);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8FieldsArrayJson, new JsonDocumentOptions { MaxDepth = ListDepth });
        }
        catch (JsonException)
        {
            return Fail([new(RequirementFieldProblemClass.InvalidRequest, pathPrefix, InvalidFormat)], false);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
            {
                return Fail([new(RequirementFieldProblemClass.InvalidRequest, pathPrefix, Invalid)], false);
            }

            var count = root.GetArrayLength();
            if (count > ReferenceRules.MaxFields)
            {
                return Fail([new(RequirementFieldProblemClass.InvalidRequest, pathPrefix, OutOfRange)], false);
            }

            // Stage 1 (400) over the whole input; whole fields only; stop at a field boundary once the cap is reached.
            var parsed = new List<ParsedField>(count);
            var problems = new List<RequirementFieldProblem>();
            var index = 0;
            foreach (var element in root.EnumerateArray())
            {
                if (problems.Count >= maxProblems)
                {
                    break;
                }

                var fieldProblems = new List<RequirementFieldProblem>();
                var field = ParseField(element, $"{pathPrefix}[{index}]", fieldProblems);
                problems.AddRange(fieldProblems);
                parsed.Add(field);
                index++;
            }

            if (problems.Count > 0)
            {
                return Fail(problems, index < count || problems.Count > maxProblems, maxProblems);
            }

            // Stage 2 (422) only when the whole input passed stage 1.
            for (var i = 0; i < parsed.Count && problems.Count < maxProblems; i++)
            {
                problems.AddRange(Relations(parsed[i], $"{pathPrefix}[{i}]"));
                if (problems.Count >= maxProblems && i < parsed.Count - 1)
                {
                    return Fail(problems, true, maxProblems);
                }
            }

            if (problems.Count > 0)
            {
                return Fail(problems, problems.Count > maxProblems, maxProblems);
            }

            var fields = parsed.Select(Emit).ToImmutableArray();
            return new ReferenceOutcome(fields, [], false);
        }
    }




    private static ReferenceOutcome Fail(List<RequirementFieldProblem> problems, bool truncated, int cap = 100) =>
        new([], [.. problems.Take(cap)], truncated);

    private sealed class ParsedField
    {
        public string FieldKey { get; set; } = "";
        public string Label { get; set; } = "";
        public string? HelpText { get; set; }
        public bool IsRequired { get; set; }
        public int Position { get; set; }
        public RequirementFieldType Type { get; set; }
        public int MaxFiles { get; set; }
        public int MaxBytes { get; set; }
        public List<string> Mime { get; } = [];
        public int MinLength { get; set; }
        public int MaxLength { get; set; }
        public RefNumberToken? NumMin { get; set; }
        public RefNumberToken? NumMax { get; set; }
        public int Scale { get; set; }
        public DateOnly? DateMin { get; set; }
        public DateOnly? DateMax { get; set; }
        public List<(string Value, string Label)> Options { get; } = [];
    }

    /// <summary>Stage 1 for one field. Problems are appended in contract member order, independent of input order.</summary>
    private static ParsedField ParseField(JsonElement element, string path, List<RequirementFieldProblem> problems)
    {
        var field = new ParsedField();
        if (element.ValueKind != JsonValueKind.Object)
        {
            Add(problems, path, Invalid);
            return field;
        }

        var members = Members(element, FieldMembers, out var structural);
        if (structural)
        {
            Add(problems, path, Invalid);
        }

        // type first decides the config variant, but its problem is reported in member order.
        RequirementFieldType? type = null;
        string? typeCode = null;
        if (!members.TryGetValue("type", out var typeElement))
        {
            typeCode = Required;
        }
        else if (typeElement.ValueKind != JsonValueKind.String)
        {
            typeCode = Invalid;
        }
        else if (!TryString(typeElement, out var wire))
        {
            typeCode = InvalidFormat; // unpaired surrogate escape (security review M-1)
        }
        else if (!TryType(wire, out var t))
        {
            typeCode = Invalid;
        }
        else
        {
            type = t;
        }

        field.FieldKey = Text(members, "fieldKey", RefTextMember.FieldKey, path, problems, optional: false) ?? "";
        field.Label = Text(members, "label", RefTextMember.Label, path, problems, optional: false) ?? "";
        field.HelpText = Text(members, "helpText", RefTextMember.HelpText, path, problems, optional: true);

        if (!members.TryGetValue("isRequired", out var isRequired))
        {
            Add(problems, $"{path}.isRequired", Required);
        }
        else if (isRequired.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            field.IsRequired = isRequired.GetBoolean();
        }
        else
        {
            Add(problems, $"{path}.isRequired", Invalid);
        }

        field.Position = Integer(members, "position", 0, 99, path, problems) ?? 0;

        if (typeCode is not null)
        {
            Add(problems, $"{path}.type", typeCode);
        }

        if (!members.TryGetValue("config", out var config))
        {
            Add(problems, $"{path}.config", Required);
        }
        else if (type is { } fieldType)
        {
            field.Type = fieldType;
            ParseConfig(config, fieldType, $"{path}.config", field, problems);
        }

        return field;
    }

    private static void ParseConfig(JsonElement config, RequirementFieldType type, string path, ParsedField field, List<RequirementFieldProblem> problems)
    {
        if (config.ValueKind != JsonValueKind.Object)
        {
            Add(problems, path, Invalid);
            return;
        }

        string[] allowed = type switch
        {
            RequirementFieldType.File => ["schemaVersion", "maxFiles", "maxBytes", "allowedMime"],
            RequirementFieldType.ShortText or RequirementFieldType.LongText => ["schemaVersion", "minLength", "maxLength"],
            RequirementFieldType.Number => ["schemaVersion", "min", "max", "scale"],
            RequirementFieldType.Date => ["schemaVersion", "min", "max"],
            _ => ["schemaVersion", "options"],
        };
        var members = Members(config, allowed, out var structural);
        if (structural)
        {
            Add(problems, path, Invalid);
        }

        if (!members.TryGetValue("schemaVersion", out var version))
        {
            Add(problems, $"{path}.schemaVersion", Required);
        }
        else if (version.ValueKind != JsonValueKind.Number
            || ReferenceRules.CheckInteger(ReferenceRules.ReadNumber(version.GetRawText()), 1, 1, out _) != RefFieldViolation.None)
        {
            Add(problems, $"{path}.schemaVersion", Invalid);
        }

        switch (type)
        {
            case RequirementFieldType.File:
                field.MaxFiles = Integer(members, "maxFiles", 1, 10, path, problems) ?? 0;
                field.MaxBytes = Integer(members, "maxBytes", 1, 25_000_000, path, problems) ?? 0;
                Mime(members, path, field, problems);
                break;
            case RequirementFieldType.ShortText or RequirementFieldType.LongText:
                var max = type == RequirementFieldType.ShortText ? 200 : 5000;
                field.MinLength = Integer(members, "minLength", 0, max, path, problems) ?? 0;
                field.MaxLength = Integer(members, "maxLength", 1, max, path, problems) ?? 0;
                break;
            case RequirementFieldType.Number:
                field.NumMin = Bound(members, "min", path, problems);
                field.NumMax = Bound(members, "max", path, problems);
                field.Scale = Integer(members, "scale", 0, ReferenceRules.MaxScale, path, problems) ?? 0;
                break;
            case RequirementFieldType.Date:
                field.DateMin = Date(members, "min", path, problems);
                field.DateMax = Date(members, "max", path, problems);
                break;
            default:
                Options(members, path, field, problems);
                break;
        }
    }

    private static void Mime(Dictionary<string, JsonElement> members, string path, ParsedField field, List<RequirementFieldProblem> problems)
    {
        if (!members.TryGetValue("allowedMime", out var list))
        {
            Add(problems, $"{path}.allowedMime", Required);
            return;
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            Add(problems, $"{path}.allowedMime", Invalid);
            return;
        }

        var count = list.GetArrayLength();
        if (count is < 1 or > ReferenceRules.MaxMime)
        {
            Add(problems, $"{path}.allowedMime", OutOfRange);
            return;
        }

        var i = 0;
        foreach (var item in list.EnumerateArray())
        {
            var itemPath = $"{path}.allowedMime[{i++}]";
            if (item.ValueKind != JsonValueKind.String || !TryString(item, out var value) || !ReferenceRules.AllowedMimeValues.Contains(value))
            {
                Add(problems, itemPath, Invalid);
                continue;
            }

            field.Mime.Add(value);
        }
    }

    private static void Options(Dictionary<string, JsonElement> members, string path, ParsedField field, List<RequirementFieldProblem> problems)
    {
        if (!members.TryGetValue("options", out var list))
        {
            Add(problems, $"{path}.options", Required);
            return;
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            Add(problems, $"{path}.options", Invalid);
            return;
        }

        var count = list.GetArrayLength();
        if (count is < 1 or > ReferenceRules.MaxOptions)
        {
            Add(problems, $"{path}.options", OutOfRange);
            return;
        }

        var i = 0;
        foreach (var option in list.EnumerateArray())
        {
            var optionPath = $"{path}.options[{i++}]";
            if (option.ValueKind != JsonValueKind.Object)
            {
                Add(problems, optionPath, Invalid);
                continue;
            }

            var optionMembers = Members(option, ["value", "label"], out var structural);
            if (structural)
            {
                Add(problems, optionPath, Invalid);
            }

            var value = Text(optionMembers, "value", RefTextMember.OptionValue, optionPath, problems, optional: false);
            var label = Text(optionMembers, "label", RefTextMember.OptionLabel, optionPath, problems, optional: false);
            if (value is not null && label is not null)
            {
                field.Options.Add((value, label));
            }
        }
    }

    /// <summary>Members by name; <paramref name="structural"/> is true for an unknown or duplicate member (never echoed).</summary>
    private static Dictionary<string, JsonElement> Members(JsonElement element, string[] allowed, out bool structural)
    {
        structural = false;
        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            string name;
            try
            {
                name = property.Name;
            }
            catch (InvalidOperationException)
            {
                structural = true; // a member name with an unpaired surrogate escape (security review M-1); never echoed
                continue;
            }

            if (!allowed.Contains(name, StringComparer.Ordinal) || !members.TryAdd(name, property.Value))
            {
                structural = true;
            }
        }

        return members;
    }

    private static string? Text(Dictionary<string, JsonElement> members, string name, RefTextMember member, string path, List<RequirementFieldProblem> problems, bool optional)
    {
        var memberPath = $"{path}.{name}";
        if (!members.TryGetValue(name, out var element))
        {
            if (!optional)
            {
                Add(problems, memberPath, Required);
            }

            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            Add(problems, memberPath, Invalid);
            return null;
        }

        // C-6 step 1–2: decoding fails on an unpaired surrogate escape.
        if (!TryString(element, out var received))
        {
            Add(problems, memberPath, InvalidFormat);
            return null;
        }

        var violation = ReferenceRules.CheckText(member, received, out var canonical);
        if (violation != RefFieldViolation.None)
        {
            Add(problems, memberPath, Code(violation));
            return null;
        }

        return canonical;
    }

    private static bool TryString(JsonElement element, out string value)
    {
        try
        {
            value = element.GetString()!;
            return true;
        }
        catch (InvalidOperationException)
        {
            value = "";
            return false;
        }
    }

    private static int? Integer(Dictionary<string, JsonElement> members, string name, long min, long max, string path, List<RequirementFieldProblem> problems)
    {
        var memberPath = $"{path}.{name}";
        if (!members.TryGetValue(name, out var element))
        {
            Add(problems, memberPath, Required);
            return null;
        }

        if (element.ValueKind != JsonValueKind.Number)
        {
            Add(problems, memberPath, Invalid);
            return null;
        }

        var violation = ReferenceRules.CheckInteger(ReferenceRules.ReadNumber(element.GetRawText()), min, max, out var value);
        if (violation != RefFieldViolation.None)
        {
            Add(problems, memberPath, Code(violation));
            return null;
        }

        return (int)value;
    }

    private static RefNumberToken? Bound(Dictionary<string, JsonElement> members, string name, string path, List<RequirementFieldProblem> problems)
    {
        if (!members.TryGetValue(name, out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Number)
        {
            Add(problems, $"{path}.{name}", Invalid);
            return null;
        }

        var token = ReferenceRules.ReadNumber(element.GetRawText());
        if (!ReferenceRules.WithinEnvelope(token))
        {
            Add(problems, $"{path}.{name}", InvalidFormat);
            return null;
        }

        return token;
    }

    private static DateOnly? Date(Dictionary<string, JsonElement> members, string name, string path, List<RequirementFieldProblem> problems)
    {
        if (!members.TryGetValue(name, out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            Add(problems, $"{path}.{name}", Invalid);
            return null;
        }

        if (!TryString(element, out var text) || !ReferenceRules.TryReadDate(text, out var date))
        {
            Add(problems, $"{path}.{name}", InvalidFormat);
            return null;
        }

        return date;
    }

    /// <summary>Stage 2 (422) for one field, in contract member order.</summary>
    private static List<RequirementFieldProblem> Relations(ParsedField field, string path)
    {
        var problems = new List<RequirementFieldProblem>();
        void Rule(string member, string code) =>
            problems.Add(new(RequirementFieldProblemClass.RuleViolation, $"{path}.config.{member}", code));

        switch (field.Type)
        {
            case RequirementFieldType.File:
                var dup = ReferenceRules.FirstDuplicate(field.Mime);
                if (dup >= 0)
                {
                    Rule($"allowedMime[{dup}]", Invalid);
                }

                break;
            case RequirementFieldType.ShortText or RequirementFieldType.LongText:
                if (field.MinLength > field.MaxLength)
                {
                    Rule("maxLength", OutOfRange);
                }

                break;
            case RequirementFieldType.Number:
                if (field.NumMin is { } min && !ReferenceRules.BoundFitsScale(min, field.Scale))
                {
                    Rule("min", OutOfRange);
                }

                var maxFits = field.NumMax is not { } max || ReferenceRules.BoundFitsScale(max, field.Scale);
                if (!maxFits
                    || (field.NumMin is { } a && field.NumMax is { } b && Value(a) > Value(b)))
                {
                    Rule("max", OutOfRange);
                }

                break;
            case RequirementFieldType.Date:
                if (field.DateMin is { } dmin && field.DateMax is { } dmax && dmin > dmax)
                {
                    Rule("max", OutOfRange);
                }

                break;
            case RequirementFieldType.SingleChoice:
                // Per option index (array order), value before label; second occurrence reported.
                var values = new HashSet<string>(StringComparer.Ordinal);
                var labels = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < field.Options.Count; i++)
                {
                    if (!values.Add(field.Options[i].Value))
                    {
                        Rule($"options[{i}].value", Invalid);
                    }

                    if (!labels.Add(field.Options[i].Label))
                    {
                        Rule($"options[{i}].label", Invalid);
                    }
                }

                break;
        }

        return problems;
    }

    private static decimal Value(RefNumberToken token) => decimal.Parse(token.Canonical, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    private static ReferenceField Emit(ParsedField f)
    {
        RequirementFieldConfig config = f.Type switch
        {
            RequirementFieldType.File => new FileFieldConfig(f.MaxFiles, f.MaxBytes, [.. f.Mime]),
            RequirementFieldType.ShortText => new ShortTextFieldConfig(f.MinLength, f.MaxLength),
            RequirementFieldType.LongText => new LongTextFieldConfig(f.MinLength, f.MaxLength),
            RequirementFieldType.Number => new NumberFieldConfig(f.NumMin is { } a ? Value(a) : null, f.NumMax is { } b ? Value(b) : null, f.Scale),
            RequirementFieldType.Date => new DateFieldConfig(f.DateMin, f.DateMax),
            _ => new SingleChoiceFieldConfig([.. f.Options.Select(static o => new ChoiceOption(o.Value, o.Label))]),
        };
        var field = new RequirementField(f.FieldKey, f.Label, f.HelpText, f.IsRequired, f.Position, config);
        var canonicalConfig = ReferenceCanonicalJson.Config(config, f.NumMin?.Canonical, f.NumMax?.Canonical);
        return new ReferenceField(field, ReferenceCanonicalJson.TypeWireValue(f.Type), canonicalConfig, ReferenceCanonicalJson.Field(field, canonicalConfig));
    }

    private static bool TryType(string wire, out RequirementFieldType type)
    {
        (var ok, type) = wire switch
        {
            "file" => (true, RequirementFieldType.File),
            "short_text" => (true, RequirementFieldType.ShortText),
            "long_text" => (true, RequirementFieldType.LongText),
            "number" => (true, RequirementFieldType.Number),
            "date" => (true, RequirementFieldType.Date),
            "single_choice" => (true, RequirementFieldType.SingleChoice),
            _ => (false, default),
        };
        return ok;
    }

    private static string Code(RefFieldViolation violation) => violation switch
    {
        RefFieldViolation.Required => Required,
        RefFieldViolation.TooShort => TooShort,
        RefFieldViolation.TooLong => TooLong,
        RefFieldViolation.OutOfRange => OutOfRange,
        RefFieldViolation.InvalidFormat => InvalidFormat,
        _ => Invalid,
    };

    private static void Add(List<RequirementFieldProblem> problems, string path, string code) =>
        problems.Add(new(RequirementFieldProblemClass.InvalidRequest, path, code));
}
