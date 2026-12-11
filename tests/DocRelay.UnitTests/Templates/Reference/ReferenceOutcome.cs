using System.Collections.Immutable;
using DocRelay.Templates.Contracts.RequirementFields;

namespace DocRelay.UnitTests.Templates.Reference;

/// <summary>Test-local stand-ins for the Contracts outcomes (whose constructors are internal to Templates.Infrastructure).</summary>
public sealed class ReferenceOutcome(ImmutableArray<ReferenceField> fields, ImmutableArray<RequirementFieldProblem> problems, bool truncated)
{
    public bool Succeeded { get; } = problems.IsEmpty;

    public ImmutableArray<ReferenceField> Fields { get; } = fields;

    public ImmutableArray<RequirementFieldProblem> Problems { get; } = problems;

    public bool Truncated { get; } = truncated;
}

public sealed class ReferenceField(RequirementField field, string typeWireValue, string canonicalConfigJson, string canonicalFieldJson)
{
    public RequirementField Field { get; } = field;

    public string TypeWireValue { get; } = typeWireValue;

    public int ConfigVersion => 1;

    public string CanonicalConfigJson { get; } = canonicalConfigJson;

    public string CanonicalFieldJson { get; } = canonicalFieldJson;
}
