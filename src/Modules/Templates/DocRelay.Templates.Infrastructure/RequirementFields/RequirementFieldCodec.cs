using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Domain.RequirementFields;

namespace DocRelay.Templates.Infrastructure.RequirementFields;

/// <summary>
/// The one authoritative requirement-field codec (T01; ADR-020). Stateless and pure: token parser, calls into
/// <see cref="RequirementFieldRules"/>, the internal canonical writer; stored reads delegate to the frozen version 1
/// readers (<see cref="RequirementFieldV1Format"/>).
/// </summary>
public sealed class RequirementFieldCodec : IRequirementFieldCodec
{
    private const int ListDepth = 5; // array → field → config → options → option
    private const string Required = "REQUIRED";
    private const string TooShort = "TOO_SHORT";
    private const string TooLong = "TOO_LONG";
    private const string OutOfRange = "OUT_OF_RANGE";
    private const string InvalidFormat = "INVALID_FORMAT";
    private const string Invalid = "INVALID";

    private static readonly string[] FieldMembers = ["fieldKey", "label", "helpText", "isRequired", "position", "type", "config"];

    public RequirementFieldListOutcome ParseList(ReadOnlyMemory<byte> utf8FieldsArrayJson, string pathPrefix, int maxProblems)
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
            if (count > RequirementFieldRules.MaxFields)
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
                var field = ParseField(element, new ProblemPath(pathPrefix, index), fieldProblems);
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
                problems.AddRange(Relations(parsed[i], new ProblemPath(pathPrefix, i)));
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
            return new RequirementFieldListOutcome(fields, [], false);
        }
    }

    public StoredRequirementConfigOutcome ReadStoredConfig(string typeWireValue, int configVersion, string configJson) =>
        RequirementFieldV1Format.ReadConfig(typeWireValue, configVersion, configJson);

    public StoredRequirementFieldOutcome ReadStoredField(StoredRequirementFieldColumns row) => RequirementFieldV1Format.ReadField(row);

    public StoredRequirementFieldListOutcome ReadStoredFieldList(string canonicalFieldsArrayJson, int configVersion) =>
        RequirementFieldV1Format.ReadFieldList(canonicalFieldsArrayJson, configVersion);

    private static RequirementFieldListOutcome Fail(List<RequirementFieldProblem> problems, bool truncated, int cap = 100) =>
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
        public NumberToken? NumMin { get; set; }
        public NumberToken? NumMax { get; set; }
        public int Scale { get; set; }
        public DateOnly? DateMin { get; set; }
        public DateOnly? DateMax { get; set; }
        public List<(string Value, string Label)> Options { get; } = [];
    }

    /// <summary>Stage 1 for one field. Problems are appended in contract member order, independent of input order.</summary>
    private static ParsedField ParseField(JsonElement element, ProblemPath path, List<RequirementFieldProblem> problems)
    {
        var field = new ParsedField();
        if (element.ValueKind != JsonValueKind.Object)
        {
            Add(problems, path.Of(), Invalid);
            return field;
        }

        var members = Members(element, FieldMembers, out var structural);
        if (structural)
        {
            Add(problems, path.Of(), Invalid);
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

        field.FieldKey = Text(members, "fieldKey", TextMember.FieldKey, path, problems, optional: false) ?? "";
        field.Label = Text(members, "label", TextMember.Label, path, problems, optional: false) ?? "";
        field.HelpText = Text(members, "helpText", TextMember.HelpText, path, problems, optional: true);

        if (!members.TryGetValue("isRequired", out var isRequired))
        {
            Add(problems, path.Of("isRequired"), Required);
        }
        else if (isRequired.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            field.IsRequired = isRequired.GetBoolean();
        }
        else
        {
            Add(problems, path.Of("isRequired"), Invalid);
        }

        field.Position = Integer(members, "position", 0, 99, path, problems) ?? 0;

        if (typeCode is not null)
        {
            Add(problems, path.Of("type"), typeCode);
        }

        if (!members.TryGetValue("config", out var config))
        {
            Add(problems, path.Of("config"), Required);
        }
        else if (type is { } fieldType)
        {
            field.Type = fieldType;
            ParseConfig(config, fieldType, path.InConfig(), field, problems);
        }

        return field;
    }

    private static void ParseConfig(JsonElement config, RequirementFieldType type, ProblemPath path, ParsedField field, List<RequirementFieldProblem> problems)
    {
        if (config.ValueKind != JsonValueKind.Object)
        {
            Add(problems, path.Of(), Invalid);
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
            Add(problems, path.Of(), Invalid);
        }

        if (!members.TryGetValue("schemaVersion", out var version))
        {
            Add(problems, path.Of("schemaVersion"), Required);
        }
        else if (version.ValueKind != JsonValueKind.Number
            || RequirementFieldRules.CheckInteger(RequirementFieldRules.ReadNumber(version.GetRawText()), 1, 1, out _) != FieldViolation.None)
        {
            Add(problems, path.Of("schemaVersion"), Invalid);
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
                field.Scale = Integer(members, "scale", 0, RequirementFieldRules.MaxScale, path, problems) ?? 0;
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

    private static void Mime(Dictionary<string, JsonElement> members, ProblemPath path, ParsedField field, List<RequirementFieldProblem> problems)
    {
        if (!members.TryGetValue("allowedMime", out var list))
        {
            Add(problems, path.Of("allowedMime"), Required);
            return;
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            Add(problems, path.Of("allowedMime"), Invalid);
            return;
        }

        var count = list.GetArrayLength();
        if (count is < 1 or > RequirementFieldRules.MaxMime)
        {
            Add(problems, path.Of("allowedMime"), OutOfRange);
            return;
        }

        var i = 0;
        foreach (var item in list.EnumerateArray())
        {
            var itemPath = path.InItem("allowedMime", i++);
            if (item.ValueKind != JsonValueKind.String || !TryString(item, out var value) || !RequirementFieldRules.AllowedMimeValues.Contains(value))
            {
                Add(problems, itemPath.Of(), Invalid);
                continue;
            }

            field.Mime.Add(value);
        }
    }

    private static void Options(Dictionary<string, JsonElement> members, ProblemPath path, ParsedField field, List<RequirementFieldProblem> problems)
    {
        if (!members.TryGetValue("options", out var list))
        {
            Add(problems, path.Of("options"), Required);
            return;
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            Add(problems, path.Of("options"), Invalid);
            return;
        }

        var count = list.GetArrayLength();
        if (count is < 1 or > RequirementFieldRules.MaxOptions)
        {
            Add(problems, path.Of("options"), OutOfRange);
            return;
        }

        var i = 0;
        foreach (var option in list.EnumerateArray())
        {
            var optionPath = path.InItem("options", i++);
            if (option.ValueKind != JsonValueKind.Object)
            {
                Add(problems, optionPath.Of(), Invalid);
                continue;
            }

            var optionMembers = Members(option, ["value", "label"], out var structural);
            if (structural)
            {
                Add(problems, optionPath.Of(), Invalid);
            }

            var value = Text(optionMembers, "value", TextMember.OptionValue, optionPath, problems, optional: false);
            var label = Text(optionMembers, "label", TextMember.OptionLabel, optionPath, problems, optional: false);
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

    private static string? Text(Dictionary<string, JsonElement> members, string name, TextMember member, ProblemPath path, List<RequirementFieldProblem> problems, bool optional)
    {
        if (!members.TryGetValue(name, out var element))
        {
            if (!optional)
            {
                Add(problems, path.Of(name), Required);
            }

            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            Add(problems, path.Of(name), Invalid);
            return null;
        }

        // C-6 step 1–2: decoding fails on an unpaired surrogate escape.
        if (!TryString(element, out var received))
        {
            Add(problems, path.Of(name), InvalidFormat);
            return null;
        }

        var violation = RequirementFieldRules.CheckText(member, received, out var canonical);
        if (violation != FieldViolation.None)
        {
            Add(problems, path.Of(name), Code(violation));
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

    private static int? Integer(Dictionary<string, JsonElement> members, string name, long min, long max, ProblemPath path, List<RequirementFieldProblem> problems)
    {
        if (!members.TryGetValue(name, out var element))
        {
            Add(problems, path.Of(name), Required);
            return null;
        }

        if (element.ValueKind != JsonValueKind.Number)
        {
            Add(problems, path.Of(name), Invalid);
            return null;
        }

        var violation = RequirementFieldRules.CheckInteger(RequirementFieldRules.ReadNumber(element.GetRawText()), min, max, out var value);
        if (violation != FieldViolation.None)
        {
            Add(problems, path.Of(name), Code(violation));
            return null;
        }

        return (int)value;
    }

    private static NumberToken? Bound(Dictionary<string, JsonElement> members, string name, ProblemPath path, List<RequirementFieldProblem> problems)
    {
        if (!members.TryGetValue(name, out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Number)
        {
            Add(problems, path.Of(name), Invalid);
            return null;
        }

        var token = RequirementFieldRules.ReadNumber(element.GetRawText());
        if (!RequirementFieldRules.WithinEnvelope(token))
        {
            Add(problems, path.Of(name), InvalidFormat);
            return null;
        }

        return token;
    }

    private static DateOnly? Date(Dictionary<string, JsonElement> members, string name, ProblemPath path, List<RequirementFieldProblem> problems)
    {
        if (!members.TryGetValue(name, out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            Add(problems, path.Of(name), Invalid);
            return null;
        }

        if (!TryString(element, out var text) || !RequirementFieldRules.TryReadDate(text, out var date))
        {
            Add(problems, path.Of(name), InvalidFormat);
            return null;
        }

        return date;
    }

    /// <summary>Stage 2 (422) for one field, in contract member order.</summary>
    private static List<RequirementFieldProblem> Relations(ParsedField field, ProblemPath path)
    {
        var problems = new List<RequirementFieldProblem>();
        void Rule(string member, string code) =>
            problems.Add(new(RequirementFieldProblemClass.RuleViolation, path.InConfig().Of(member), code));

        switch (field.Type)
        {
            case RequirementFieldType.File:
                var dup = RequirementFieldRules.FirstDuplicate(field.Mime);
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
                if (field.NumMin is { } min && !RequirementFieldRules.BoundFitsScale(min, field.Scale))
                {
                    Rule("min", OutOfRange);
                }

                var maxFits = field.NumMax is not { } max || RequirementFieldRules.BoundFitsScale(max, field.Scale);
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

    private static decimal Value(NumberToken token) => decimal.Parse(token.Canonical, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    private static ValidatedRequirementField Emit(ParsedField f)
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
        var canonicalConfig = CanonicalJson.Config(config, f.NumMin?.Canonical, f.NumMax?.Canonical);
        return new ValidatedRequirementField(field, CanonicalJson.TypeWireValue(f.Type), canonicalConfig, CanonicalJson.Field(field, canonicalConfig));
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

    private static string Code(FieldViolation violation) => violation switch
    {
        FieldViolation.Required => Required,
        FieldViolation.TooShort => TooShort,
        FieldViolation.TooLong => TooLong,
        FieldViolation.OutOfRange => OutOfRange,
        FieldViolation.InvalidFormat => InvalidFormat,
        _ => Invalid,
    };

    /// <summary>
    /// A problem path that becomes a string only when a problem is reported (T01-T03 Stage A O-4): prefix, field index,
    /// ".config", one list item ("options" or "allowedMime" with its index) and a member name. Integers are formatted
    /// invariantly (the same digits as the former interpolation for these non-negative indices).
    /// </summary>
    private readonly record struct ProblemPath(string Prefix, int Field, bool Config = false, string? List = null, int Item = 0)
    {
        public ProblemPath InConfig() => this with { Config = true };

        public ProblemPath InItem(string list, int item) => this with { List = list, Item = item };

        public string Of(string? member = null)
        {
            var path = Prefix + "[" + Field.ToString(CultureInfo.InvariantCulture) + "]";
            if (Config)
            {
                path += ".config";
            }

            if (List is not null)
            {
                path += "." + List + "[" + Item.ToString(CultureInfo.InvariantCulture) + "]";
            }

            return member is null ? path : path + "." + member;
        }

        public override string ToString() => Of();
    }

    private static void Add(List<RequirementFieldProblem> problems, string path, string code) =>
        problems.Add(new(RequirementFieldProblemClass.InvalidRequest, path, code));
}
