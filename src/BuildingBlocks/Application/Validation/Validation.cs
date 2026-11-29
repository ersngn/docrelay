using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.BuildingBlocks.Application.Validation;

/// <summary>
/// Shape validation port (ADR-014 decision 2). Implementations live in Infrastructure (FluentValidation
/// adapter). Return stable <see cref="FieldErrorCodes"/> only; never reveal whether another tenant's data exists.
/// Domain guards remain authoritative.
/// </summary>
public interface IRequestValidator<in TRequest>
{
    ValueTask<IReadOnlyList<FieldError>> ValidateAsync(TRequest request, CancellationToken cancellationToken);
}

/// <summary>Second pipeline stage: all validators run; any field error yields 400 <c>VALIDATION_FAILED</c>.</summary>
public sealed class ValidationBehavior<TRequest, TResult>(IEnumerable<IRequestValidator<TRequest>> validators)
    : IPipelineBehavior<TRequest, TResult>
    where TRequest : IRequest<TResult>
{
    public async Task<Result<TResult>> HandleAsync(TRequest request, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(next);

        List<FieldError>? errors = null;
        foreach (var validator in validators)
        {
            var found = await validator.ValidateAsync(request, cancellationToken).ConfigureAwait(false);
            if (found.Count > 0)
            {
                (errors ??= []).AddRange(found);
            }
        }

        return errors is null ? await next(cancellationToken).ConfigureAwait(false) : Error.Validation(errors);
    }
}
