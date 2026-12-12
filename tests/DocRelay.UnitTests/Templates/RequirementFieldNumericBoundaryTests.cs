using DocRelay.Templates.Contracts.RequirementFields;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates;

/// <summary>
/// T01 acceptance closeout, TM-06 (T01-T03 evidence §5.4/§7.2): every numeric config bound at and past its limit, against
/// the accepted OpenAPI bounds (FileConfig maxFiles 1–10 and maxBytes 1–25 000 000; ShortTextConfig minLength 0–200 and
/// maxLength 1–200; LongTextConfig minLength 0–5000 and maxLength 1–5000; NumberConfig scale 0–6) and ADR-020 (a value
/// past a schema bound is a value error: 400 OUT_OF_RANGE at the member's path, before any relation check). Each invalid
/// case starts from an otherwise valid field, so exactly one problem is expected.
/// </summary>
public sealed class RequirementFieldNumericBoundaryTests
{
    public static TheoryData<RequirementFieldType, string, string> PastTheLimit() => new()
    {
        { RequirementFieldType.File, "maxFiles", "0" },
        { RequirementFieldType.File, "maxFiles", "11" },
        { RequirementFieldType.File, "maxBytes", "0" },
        { RequirementFieldType.File, "maxBytes", "25000001" },
        { RequirementFieldType.ShortText, "minLength", "-1" },
        { RequirementFieldType.ShortText, "minLength", "201" },
        { RequirementFieldType.ShortText, "maxLength", "0" },
        { RequirementFieldType.ShortText, "maxLength", "201" },
        { RequirementFieldType.LongText, "minLength", "-1" },
        { RequirementFieldType.LongText, "minLength", "5001" },
        { RequirementFieldType.LongText, "maxLength", "0" },
        { RequirementFieldType.LongText, "maxLength", "5001" },
        { RequirementFieldType.Number, "scale", "-1" },
        { RequirementFieldType.Number, "scale", "7" },
    };

    public static TheoryData<RequirementFieldType, string, string> AtTheLimit() => new()
    {
        { RequirementFieldType.File, "maxFiles", "1" },
        { RequirementFieldType.File, "maxFiles", "10" },
        { RequirementFieldType.File, "maxBytes", "1" },
        { RequirementFieldType.File, "maxBytes", "25000000" },
        { RequirementFieldType.ShortText, "minLength", "0" },
        { RequirementFieldType.ShortText, "minLength", "200" },
        { RequirementFieldType.ShortText, "maxLength", "200" },
        { RequirementFieldType.LongText, "minLength", "0" },
        { RequirementFieldType.LongText, "minLength", "5000" },
        { RequirementFieldType.LongText, "maxLength", "5000" },
        { RequirementFieldType.Number, "scale", "0" },
        { RequirementFieldType.Number, "scale", "6" },
    };

    [Theory] // TM-06: past the limit → one 400 OUT_OF_RANGE at the exact path; no successful outcome
    [MemberData(nameof(PastTheLimit))]
    public void A_value_past_a_numeric_bound_is_one_400_out_of_range_at_its_path(RequirementFieldType type, string member, string value)
    {
        var outcome = Parse(WithRawConfigMember(type, member, value));

        Assert.False(outcome.Succeeded);
        Assert.True(outcome.Fields.IsEmpty);
        Assert.False(outcome.Truncated);
        var problem = Assert.Single(outcome.Problems);
        Assert.Equal(RequirementFieldProblemClass.InvalidRequest, problem.Class); // a value error (HTTP 400), not a relation (422)
        Assert.Equal($"fields[0].config.{member}", problem.Path);
        Assert.Equal("OUT_OF_RANGE", problem.Code);
    }

    [Theory] // TM-06: at the limit → success
    [MemberData(nameof(AtTheLimit))]
    public void A_value_at_a_numeric_bound_is_accepted(RequirementFieldType type, string member, string value)
    {
        var outcome = Parse(WithRawConfigMember(type, member, value));

        Assert.True(outcome.Succeeded, string.Join(", ", outcome.Problems.Select(static p => $"{p.Path} {p.Code}")));
        Assert.Single(outcome.Fields);
    }

    [Fact] // TM-06: maxLength 1 with the default minLength 0 is accepted (maxLength's lower bound)
    public void The_lowest_max_length_is_accepted_for_both_text_types()
    {
        Assert.True(Parse(WithRawConfigMember(RequirementFieldType.ShortText, "maxLength", "1")).Succeeded);
        Assert.True(Parse(WithRawConfigMember(RequirementFieldType.LongText, "maxLength", "1")).Succeeded);
    }

    [Fact] // TM-06: the minLength past-the-limit cases also break minLength ≤ maxLength, yet only the 400 is reported (C-5)
    public void A_bound_violation_hides_the_relation_it_also_breaks()
    {
        var outcome = Parse(WithRawConfigMember(RequirementFieldType.ShortText, "minLength", "201"));
        Assert.DoesNotContain(outcome.Problems, static p => p.Class == RequirementFieldProblemClass.RuleViolation);
        var relation = Parse(WithRawConfigMember(RequirementFieldType.ShortText, "maxLength", "1").Replace("\"minLength\":0", "\"minLength\":2", StringComparison.Ordinal));
        Assert.Equal(RequirementFieldProblemClass.RuleViolation, Assert.Single(relation.Problems).Class); // in range, but min > max: 422
    }
}
