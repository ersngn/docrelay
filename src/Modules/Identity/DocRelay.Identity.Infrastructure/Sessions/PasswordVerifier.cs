using System.Security.Cryptography;
using DocRelay.Identity.Application.Sessions;
using DocRelay.Identity.Infrastructure.Accounts;
using Microsoft.AspNetCore.Identity;

namespace DocRelay.Identity.Infrastructure.Sessions;

/// <summary>
/// The synthetic password hash for sign-in with an unknown or pending account (owner decision Q6, ADR-015 A8.4): created
/// lazily on first use by the configured framework hasher from a random password that is discarded at once — never a real
/// user's hash. Process-wide, so the cost is paid once.
/// </summary>
public sealed class SyntheticPasswordHash
{
    private readonly Lock _gate = new();
    private string? _hash;

    public string Get(IPasswordHasher<DocRelayUser> hasher)
    {
        ArgumentNullException.ThrowIfNull(hasher);
        lock (_gate)
        {
            return _hash ??= hasher.HashPassword(new DocRelayUser(), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        }
    }
}

/// <summary>
/// Verifies a password through the framework hasher (<see cref="IPasswordHasher{TUser}"/>; no custom cryptography). When
/// there is no usable hash, the same verification runs against <see cref="SyntheticPasswordHash"/> and the answer is
/// always false, so every sign-in path does the same password-hashing work. This equalizes the dominant cost only; it is
/// not constant-time authentication. A rehash suggestion is accepted without rehashing (the activation guard forbids
/// changing a confirmed account's hash; I03 owns password changes).
/// </summary>
public sealed class PasswordVerifier(IPasswordHasher<DocRelayUser> hasher, SyntheticPasswordHash synthetic) : IPasswordVerifier
{
    private static readonly DocRelayUser Subject = new();

    public bool Verify(string? passwordHash, string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (string.IsNullOrEmpty(passwordHash))
        {
            _ = hasher.VerifyHashedPassword(Subject, synthetic.Get(hasher), password);
            return false;
        }

        try
        {
            return hasher.VerifyHashedPassword(Subject, passwordHash, password) is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded;
        }
        catch (FormatException)
        {
            return false; // a malformed stored hash verifies nothing
        }
    }
}
