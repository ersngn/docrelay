namespace DocRelay.BuildingBlocks.Application.Results;

/// <summary>A field-level validation failure: JSON path of the field and a stable <see cref="FieldErrorCodes"/> code.</summary>
public sealed record FieldError(string Field, string Code);

/// <summary>
/// An expected, public failure identified by a stable <see cref="ErrorCodes"/> code. It carries no
/// localized text, exception detail or internal identifiers; the HTTP edge maps it to Problem Details.
/// </summary>
public sealed record Error
{
    public Error(string code, IReadOnlyList<FieldError>? fieldErrors = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
        FieldErrors = fieldErrors ?? [];
    }

    public string Code { get; }

    public IReadOnlyList<FieldError> FieldErrors { get; }

    public static Error Validation(IReadOnlyList<FieldError> fieldErrors) => new(ErrorCodes.ValidationFailed, fieldErrors);

    public static Error Forbidden { get; } = new(ErrorCodes.Forbidden);

    public static Error AuthRequired { get; } = new(ErrorCodes.AuthRequired);

    public static Error NotFound { get; } = new(ErrorCodes.NotFound);

    public static Error VersionMismatch { get; } = new(ErrorCodes.VersionMismatch);

    public static Error InvalidCursor { get; } = new(ErrorCodes.InvalidCursor);
}

/// <summary>Internal outcome of a command or query (API guide §8: never serialized directly).</summary>
public readonly record struct Result<T>
{
    private readonly T? _value;
    private readonly Error? _error;

    private Result(T? value, Error? error)
    {
        _value = value;
        _error = error;
    }

    public bool IsSuccess => _error is null;

    public T Value => IsSuccess ? _value! : throw new InvalidOperationException("A failed result has no value.");

    public Error Error => _error ?? throw new InvalidOperationException("A successful result has no error.");

#pragma warning disable CA1000 // the result type's own factories; callers normally use the implicit conversions below
    public static Result<T> Success(T value) => new(value, null);

    public static Result<T> Failure(Error error) => new(default, error ?? throw new ArgumentNullException(nameof(error)));
#pragma warning restore CA1000

    public static implicit operator Result<T>(T value) => Success(value);

    public static implicit operator Result<T>(Error error) => Failure(error);
}
