using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.Identity.Application.Accounts;

public enum PendingAccountCreationStatus
{
    Created,

    /// <summary>The normalized email or user name already exists (possibly a concurrent registration).</summary>
    Duplicate,

    /// <summary>A framework user validator rejected the request; <see cref="PendingAccountCreation.Error"/> says why.</summary>
    Rejected,
}

/// <summary>The typed outcome of creating a pending account.</summary>
public sealed record PendingAccountCreation(PendingAccountCreationStatus Status, AccountSnapshot? Account, Error? Error)
{
    public static PendingAccountCreation Created(AccountSnapshot account) =>
        new(PendingAccountCreationStatus.Created, account ?? throw new ArgumentNullException(nameof(account)), null);

    public static PendingAccountCreation Duplicate { get; } = new(PendingAccountCreationStatus.Duplicate, null, null);

    public static PendingAccountCreation Rejected(Error error) =>
        new(PendingAccountCreationStatus.Rejected, null, error ?? throw new ArgumentNullException(nameof(error)));
}
