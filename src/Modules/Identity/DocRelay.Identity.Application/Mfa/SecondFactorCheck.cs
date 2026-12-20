using System.Security.Cryptography;
using System.Text;
using DocRelay.Identity.Domain.Mfa;

namespace DocRelay.Identity.Application.Mfa;

/// <summary>The result of one second-factor check.</summary>
public enum FactorResult
{
    /// <summary>Verified; the TOTP step was advanced or the recovery code consumed in the caller's transaction.</summary>
    Verified = 1,

    /// <summary>Wrong code: the failure is recorded in the caller's (always-committed) transaction.</summary>
    Failed = 2,

    /// <summary>The budget is in a cooldown or spent: nothing evaluated, nothing written.</summary>
    Limited = 3,

    /// <summary>The account's TOTP secret cannot be unprotected (key revoked or lost): refused, not counted (§5.4).</summary>
    SecretUnavailable = 4,
}

public sealed record FactorCheck(FactorResult Result, TimeSpan RetryAfter)
{
    public static FactorCheck Verified { get; } = new(FactorResult.Verified, TimeSpan.Zero);

    public static FactorCheck Failed { get; } = new(FactorResult.Failed, TimeSpan.Zero);

    public static FactorCheck Unavailable { get; } = new(FactorResult.SecretUnavailable, TimeSpan.Zero);

    public static FactorCheck Limited(TimeSpan retryAfter) => new(FactorResult.Limited, retryAfter);
}

/// <summary>
/// One second-factor check of an MFA account (I04 design §5.3, §5.5, §5.8), always inside the caller's control-plane
/// transaction after the account lock: the factor's budget (cooldown or spent → Limited, nothing evaluated); then the
/// verification; a wrong code records one failure in the same transaction, which the caller always commits. A success
/// never touches the budget (nothing resets it). The TOTP step is burnt by the conditional replay update; a recovery code
/// is consumed by its conditional update.
/// </summary>
public sealed class SecondFactorCheck(IMfaStore store, IMfaSecretProtector protector, IRecoveryCodeHasher hasher)
{
    /// <summary>The budget kind of a well-formed code (the validators admit nothing else).</summary>
    public static SecondFactorKind KindOf(string code) =>
        SecondFactorShape.IsTotp(code) ? SecondFactorKind.Totp
        : SecondFactorShape.IsRecoveryCode(code) ? SecondFactorKind.Recovery
        : throw new ArgumentException("Not a second-factor shape.", nameof(code));

    /// <summary>The wait before a check of <paramref name="kind"/> may run, or null.</summary>
    public async Task<TimeSpan?> RetryAfterAsync(Guid userId, SecondFactorKind kind, DateTimeOffset now, CancellationToken cancellationToken) =>
        SecondFactorBudget.RetryAfter(kind, await store.BudgetAsync(userId, kind, cancellationToken).ConfigureAwait(false), now);

    public async Task<FactorCheck> CheckAsync(Guid userId, string code, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        var kind = KindOf(code);
        var budget = await store.BudgetAsync(userId, kind, cancellationToken).ConfigureAwait(false);
        if (SecondFactorBudget.RetryAfter(kind, budget, now) is { } wait)
        {
            return FactorCheck.Limited(wait);
        }

        bool verified;
        if (kind == SecondFactorKind.Totp)
        {
            var authenticator = await store.FindAuthenticatorAsync(userId, cancellationToken).ConfigureAwait(false);
            if (authenticator is not { Active: true })
            {
                verified = false;
            }
            else if (protector.TryUnprotect(userId, authenticator.ProtectedSecret) is not { } secret)
            {
                return FactorCheck.Unavailable; // logged by the protector (type only)
            }
            else
            {
                try
                {
                    verified = Totp.Match(secret, code, Totp.StepAt(now)) is { } step
                               && await store.AdvanceStepAsync(userId, step, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(secret);
                }
            }
        }
        else
        {
            verified = false;
            foreach (var stored in await store.LiveRecoveryCodesAsync(userId, cancellationToken).ConfigureAwait(false))
            {
                // The position of a match discloses nothing; stop at the first one (§5.5).
                if (hasher.Verify(userId, stored.Hash, code))
                {
                    verified = await store.UseRecoveryCodeAsync(stored.Id, now, cancellationToken).ConfigureAwait(false);
                    break;
                }
            }
        }

        if (verified)
        {
            return FactorCheck.Verified;
        }

        await store.SaveBudgetAsync(userId, kind, SecondFactorBudget.AfterFailure(kind, budget, now), cancellationToken).ConfigureAwait(false);
        return FactorCheck.Failed;
    }
}

/// <summary>Security stamps (A8.1): a new random stamp and the stored SHA-256 form compared by every validity check.</summary>
public static class SecurityStamps
{
    public static string New() => Convert.ToHexString(RandomNumberGenerator.GetBytes(20));

    public static byte[] Hash(string securityStamp)
    {
        ArgumentNullException.ThrowIfNull(securityStamp);
        return SHA256.HashData(Encoding.UTF8.GetBytes(securityStamp));
    }
}
