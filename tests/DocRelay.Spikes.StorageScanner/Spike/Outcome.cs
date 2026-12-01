namespace DocRelay.Spikes.StorageScanner.Spike;

/*
 * EXPERIMENTAL (D01-T01 spike). Result model for the storage/scanner feasibility proof only; it is not an
 * application contract and must not be reused by production code without the D02/D03 design.
 */

/// <summary>Distinguishable, fail-closed outcomes. Only these codes are ever reported as diagnostics.</summary>
public enum FailureCode
{
    VersionMissing,
    VersionNotFound,
    EmptyObject,
    InvalidDeclaration,
    IntegrityMismatch,
    TooLarge,
    StorageUnavailable,
    StorageDenied,
    Infected,
    ScanTimeout,
    ScanCancelled,
    ScannerUnavailable,
    ScannerInvalidResponse,
    PromotionFailed,
    CleanVerificationFailed,
}

/// <summary>
/// Success carries a value; failure carries only a code. <see cref="ToString"/> and <see cref="Diagnostic"/>
/// are redacted by construction: no keys, versions, URLs, credentials, digests or content.
/// </summary>
public sealed class Outcome<T>
    where T : class
{
    private Outcome(T? value, FailureCode? failure)
    {
        Value = value;
        Failure = failure;
    }

    public T? Value { get; }

    public FailureCode? Failure { get; }

    public bool IsSuccess => Failure is null;

    public string Diagnostic => Failure?.ToString() ?? "Ok";

    public static Outcome<T> Ok(T value) => new(value, null);

    public static Outcome<T> Fail(FailureCode failure) => new(null, failure);

    public override string ToString() => $"Outcome({Diagnostic})";
}
