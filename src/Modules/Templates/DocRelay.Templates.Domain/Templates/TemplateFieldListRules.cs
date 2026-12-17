namespace DocRelay.Templates.Domain.Templates;

/// <summary>The identity members of one field of a successful codec outcome, in array order.</summary>
public readonly record struct FieldIdentity(string FieldKey, int Position);

/// <summary>Which member a list rule reports (design §6.6).</summary>
public enum FieldListMember
{
    FieldKey,
    Position,
}

/// <summary>One list-rule problem: 422 <c>DOMAIN_VALIDATION_FAILED</c> with code <c>INVALID</c> at <c>fields[Index].member</c>.</summary>
public readonly record struct FieldListProblem(int Index, FieldListMember Member);

/// <summary>
/// The list rules of design §6.6, pure functions over a successful codec outcome's plain values (never JSON, never a codec
/// rule duplicated). They run only after a successful outcome; a failed outcome has no fields.
/// <list type="number">
/// <item>Keys: in array order, a <c>fieldKey</c> equal to an earlier one (ordinal) is reported at the later occurrence.</item>
/// <item>Positions: in array order, <c>position ≥ n</c>, or equal to an earlier position, is reported. With n fields, distinct
/// positions below n are exactly 0 … n−1, so no gap rule is needed.</item>
/// </list>
/// Problems are ordered by array index, then keys before positions.
/// </summary>
public static class TemplateFieldListRules
{
    public static IReadOnlyList<FieldListProblem> Check(IReadOnlyList<FieldIdentity> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var problems = new List<FieldListProblem>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var positions = new HashSet<int>();
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            if (!keys.Add(field.FieldKey))
            {
                problems.Add(new FieldListProblem(i, FieldListMember.FieldKey));
            }

            if (field.Position < 0 || field.Position >= fields.Count || !positions.Add(field.Position))
            {
                problems.Add(new FieldListProblem(i, FieldListMember.Position));
            }
        }

        return problems;
    }
}
