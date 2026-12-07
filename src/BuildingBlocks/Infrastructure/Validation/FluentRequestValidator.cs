using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Validation;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.BuildingBlocks.Infrastructure.Validation;

/// <summary>
/// Adapts a FluentValidation validator to the <see cref="IRequestValidator{TRequest}"/> port (ADR-014
/// decision 2). Only stable field codes cross the boundary; validator message text is discarded so
/// responses are localized from resources and never echo input values.
/// </summary>
public sealed class FluentRequestValidator<TRequest>(IValidator<TRequest> validator) : IRequestValidator<TRequest>
{
    public async ValueTask<IReadOnlyList<FieldError>> ValidateAsync(TRequest request, CancellationToken cancellationToken)
    {
        var result = await validator.ValidateAsync(request, cancellationToken).ConfigureAwait(false);
        return result.IsValid
            ? []
            : result.Errors.Select(static e => new FieldError(ToCamelCasePath(e.PropertyName), MapCode(e.ErrorCode))).ToList();
    }

    /// <summary>
    /// FluentValidation built-in validator names → stable field codes. A rule may also set an explicit
    /// stable code with <c>WithErrorCode(FieldErrorCodes.X)</c>.
    /// </summary>
#pragma warning disable CA1000 // the mapping belongs to this validator and is part of its public surface
    public static string MapCode(string? errorCode) => errorCode switch
#pragma warning restore CA1000
    {
        _ when errorCode is not null && FieldErrorCodes.All.Contains(errorCode) => errorCode,
        "NotEmptyValidator" or "NotNullValidator" => FieldErrorCodes.Required,
        "MaximumLengthValidator" => FieldErrorCodes.TooLong,
        "MinimumLengthValidator" => FieldErrorCodes.TooShort,
        "LengthValidator" or "ExactLengthValidator" => FieldErrorCodes.TooLong,
        "GreaterThanValidator" or "GreaterThanOrEqualValidator" or "LessThanValidator" or "LessThanOrEqualValidator"
            or "InclusiveBetweenValidator" or "ExclusiveBetweenValidator" => FieldErrorCodes.OutOfRange,
        "EmailValidator" or "RegularExpressionValidator" or "EnumValidator" or "StringEnumValidator" => FieldErrorCodes.InvalidFormat,
        _ => FieldErrorCodes.Invalid,
    };

    // "Items[0].DisplayName" → "items[0].displayName" (wire names are camelCase).
    private static string ToCamelCasePath(string propertyName) =>
        string.Join('.', propertyName.Split('.').Select(static segment =>
            segment.Length == 0 ? segment : char.ToLowerInvariant(segment[0]) + segment[1..]));
}

public static class ValidationServiceCollectionExtensions
{
    /// <summary>Registers a module's FluentValidation validator for a command or query, behind the port.</summary>
    public static IServiceCollection AddRequestValidator<TRequest, TValidator>(this IServiceCollection services)
        where TValidator : class, IValidator<TRequest>
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IValidator<TRequest>, TValidator>();
        services.AddScoped<IRequestValidator<TRequest>, FluentRequestValidator<TRequest>>();
        return services;
    }
}
