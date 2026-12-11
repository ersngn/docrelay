using System.Collections.Immutable;

namespace DocRelay.Templates.Contracts.RequirementFields;

/// <summary>The six requirement field types (FR-014). Wire values are snake_case (<c>RequirementType</c> in openapi.yaml).</summary>
public enum RequirementFieldType
{
    File,
    ShortText,
    LongText,
    Number,
    Date,
    SingleChoice,
}

/// <summary>
/// An informational view of one validated field (T01 design §6). Anyone can construct one; the port accepts none as
/// input, so a hand-built record never becomes a persistence payload. <see cref="ToString"/> prints no text values.
/// </summary>
public sealed record RequirementField(
    string FieldKey, string Label, string? HelpText, bool IsRequired, int Position, RequirementFieldConfig Config)
{
    public override string ToString() => $"RequirementField {{ Type = {Config.Type}, Position = {Position} }}";
}

/// <summary>A version 1 configuration (<c>schemaVersion: 1</c>); the variant fixes the field type.</summary>
public abstract record RequirementFieldConfig
{
    public abstract RequirementFieldType Type { get; }
}

public sealed record FileFieldConfig(int MaxFiles, int MaxBytes, ImmutableArray<string> AllowedMime) : RequirementFieldConfig
{
    public override RequirementFieldType Type => RequirementFieldType.File;

    public override string ToString() => "FileFieldConfig";
}

public sealed record ShortTextFieldConfig(int MinLength, int MaxLength) : RequirementFieldConfig
{
    public override RequirementFieldType Type => RequirementFieldType.ShortText;

    public override string ToString() => "ShortTextFieldConfig";
}

public sealed record LongTextFieldConfig(int MinLength, int MaxLength) : RequirementFieldConfig
{
    public override RequirementFieldType Type => RequirementFieldType.LongText;

    public override string ToString() => "LongTextFieldConfig";
}

public sealed record NumberFieldConfig(decimal? Min, decimal? Max, int Scale) : RequirementFieldConfig
{
    public override RequirementFieldType Type => RequirementFieldType.Number;

    public override string ToString() => "NumberFieldConfig";
}

public sealed record DateFieldConfig(DateOnly? Min, DateOnly? Max) : RequirementFieldConfig
{
    public override RequirementFieldType Type => RequirementFieldType.Date;

    public override string ToString() => "DateFieldConfig";
}

public sealed record SingleChoiceFieldConfig(ImmutableArray<ChoiceOption> Options) : RequirementFieldConfig
{
    public override RequirementFieldType Type => RequirementFieldType.SingleChoice;

    public override string ToString() => "SingleChoiceFieldConfig";
}

public sealed record ChoiceOption(string Value, string Label)
{
    public override string ToString() => "ChoiceOption";
}

/// <summary>400 (<see cref="InvalidRequest"/>) or 422 (<see cref="RuleViolation"/>), ADR-020 C-5.</summary>
public enum RequirementFieldProblemClass
{
    InvalidRequest,
    RuleViolation,
}

/// <summary>One problem: a field path (never a client-chosen member name) and one of the six field error codes.</summary>
public sealed record RequirementFieldProblem(RequirementFieldProblemClass Class, string Path, string Code);

/// <summary>A field that passed every check, with its canonical strings (the only persistence payloads, I-7).</summary>
public sealed class ValidatedRequirementField
{
    internal ValidatedRequirementField(
        RequirementField field, string typeWireValue, string canonicalConfigJson, string canonicalFieldJson)
    {
        Field = field;
        TypeWireValue = typeWireValue;
        ConfigVersion = 1;
        CanonicalConfigJson = canonicalConfigJson;
        CanonicalFieldJson = canonicalFieldJson;
    }

    public RequirementField Field { get; }

    public string TypeWireValue { get; }

    public int ConfigVersion { get; }

    public string CanonicalConfigJson { get; }

    public string CanonicalFieldJson { get; }

    public override string ToString() => $"ValidatedRequirementField {{ Type = {TypeWireValue} }}";
}

/// <summary>The result of <see cref="IRequirementFieldCodec.ParseList"/>.</summary>
public sealed class RequirementFieldListOutcome
{
    internal RequirementFieldListOutcome(
        ImmutableArray<ValidatedRequirementField> fields, ImmutableArray<RequirementFieldProblem> problems, bool truncated)
    {
        Succeeded = problems.IsEmpty;
        Fields = fields;
        Problems = problems;
        Truncated = truncated;
    }

    /// <summary>True when no problem was found; then <see cref="Fields"/> holds every field.</summary>
    public bool Succeeded { get; }

    public ImmutableArray<ValidatedRequirementField> Fields { get; }

    public ImmutableArray<RequirementFieldProblem> Problems { get; }

    public bool Truncated { get; }

    public override string ToString() => $"RequirementFieldListOutcome {{ Succeeded = {Succeeded}, Problems = {Problems.Length} }}";
}

/// <summary>A stored row, as read by its owner's repository.</summary>
public sealed record StoredRequirementFieldColumns(
    string FieldKey, string Label, string? HelpText, bool IsRequired, int Position, string TypeWireValue, int ConfigVersion,
    string ConfigJson)
{
    public override string ToString() => "StoredRequirementFieldColumns";
}

/// <summary>Why stored data could not be read (T01 design §6 precedence). Never carries content.</summary>
public enum StoredConfigFault
{
    None,
    UnknownVersion,
    UnknownType,
    Empty,
    Malformed,
    TypeMismatch,
}

public sealed class StoredRequirementConfigOutcome
{
    internal StoredRequirementConfigOutcome(StoredConfigFault fault, RequirementFieldConfig? config, string? canonicalConfigJson)
    {
        Fault = fault;
        Config = config;
        CanonicalConfigJson = canonicalConfigJson;
    }

    public StoredConfigFault Fault { get; }

    public RequirementFieldConfig? Config { get; }

    public string? CanonicalConfigJson { get; }

    public override string ToString() => $"StoredRequirementConfigOutcome {{ Fault = {Fault} }}";
}

public sealed class StoredRequirementFieldOutcome
{
    internal StoredRequirementFieldOutcome(StoredConfigFault fault, RequirementField? field, string? canonicalFieldJson)
    {
        Fault = fault;
        Field = field;
        CanonicalFieldJson = canonicalFieldJson;
    }

    public StoredConfigFault Fault { get; }

    public RequirementField? Field { get; }

    public string? CanonicalFieldJson { get; }

    public override string ToString() => $"StoredRequirementFieldOutcome {{ Fault = {Fault} }}";
}

public sealed class StoredRequirementFieldListOutcome
{
    internal StoredRequirementFieldListOutcome(StoredConfigFault fault, ImmutableArray<StoredRequirementFieldOutcome> fields)
    {
        Fault = fault;
        Fields = fields;
    }

    public StoredConfigFault Fault { get; }

    public ImmutableArray<StoredRequirementFieldOutcome> Fields { get; }

    public override string ToString() => $"StoredRequirementFieldListOutcome {{ Fault = {Fault}, Fields = {Fields.Length} }}";
}

/// <summary>
/// The requirement-field port (T01 design §6; ADR-020). One implementation, in DocRelay.Templates.Infrastructure.
/// Pure: no I/O, no workspace, no authorization. Consumers keep their own authorization and tenant transaction.
/// </summary>
public interface IRequirementFieldCodec
{
    /// <summary>Validates a JSON array of <c>FieldInput</c>. <paramref name="maxProblems"/> must be 1–100.</summary>
    RequirementFieldListOutcome ParseList(ReadOnlyMemory<byte> utf8FieldsArrayJson, string pathPrefix, int maxProblems);

    StoredRequirementConfigOutcome ReadStoredConfig(string typeWireValue, int configVersion, string configJson);

    StoredRequirementFieldOutcome ReadStoredField(StoredRequirementFieldColumns row);

    StoredRequirementFieldListOutcome ReadStoredFieldList(string canonicalFieldsArrayJson, int configVersion);
}
