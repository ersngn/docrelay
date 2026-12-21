using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Workspaces.Application.Activity;
using FluentValidation;
using FluentValidation.Results;

namespace DocRelay.Workspaces.Infrastructure.Validation;

/// <summary>
/// <c>listActivity</c> filters (U01 design §5.5; contract parameters unchanged). Every failure is 400 <c>VALIDATION_FAILED</c> with a
/// field code; no filter is ever ignored:
/// <list type="bullet">
/// <item><c>collectionId</c>: rejected for every value (<c>INVALID</c>) until K01 defines the collection association (OD-U01-12), so
/// existence never leaks;</item>
/// <item><c>resourceId</c>: a canonical uuid (<c>INVALID_FORMAT</c>);</item>
/// <item><c>from</c>, <c>to</c>: RFC 3339 date-times with an offset (<c>INVALID_FORMAT</c>), and <c>from</c> not after <c>to</c>
/// (<c>OUT_OF_RANGE</c> on <c>from</c>); <c>from == to</c> is an empty, valid range;</item>
/// <item><c>action</c>: the action-code pattern, at most 100 characters (<c>INVALID_FORMAT</c>).</item>
/// </list>
/// </summary>
public sealed class ListActivityQueryValidator : AbstractValidator<ListActivityQuery>
{
    public ListActivityQueryValidator()
    {
        RuleFor(static q => q).Custom(static (query, context) =>
        {
            if (query.CollectionId is not null)
            {
                Add(context, "collectionId", FieldErrorCodes.Invalid);
            }

            if (!ActivityFilters.TryResourceId(query.ResourceId, out _))
            {
                Add(context, "resourceId", FieldErrorCodes.InvalidFormat);
            }

            var fromOk = ActivityFilters.TryInstant(query.From, out var from);
            var toOk = ActivityFilters.TryInstant(query.To, out var to);
            if (!fromOk)
            {
                Add(context, "from", FieldErrorCodes.InvalidFormat);
            }

            if (!toOk)
            {
                Add(context, "to", FieldErrorCodes.InvalidFormat);
            }

            if (fromOk && toOk && from is { } start && to is { } end && start > end)
            {
                Add(context, "from", FieldErrorCodes.OutOfRange);
            }

            if (!ActivityFilters.IsActionCode(query.Action))
            {
                Add(context, "action", FieldErrorCodes.InvalidFormat);
            }
        });
    }

    private static void Add(ValidationContext<ListActivityQuery> context, string field, string code) =>
        context.AddFailure(new ValidationFailure(field, code) { ErrorCode = code });
}
