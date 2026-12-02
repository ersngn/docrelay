using System.Security.Cryptography;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Domain.Accounts;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Configuration;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Tokens;
using Microsoft.AspNetCore.Identity;

namespace DocRelay.Identity.Infrastructure.Handlers;

/// <summary>
/// Work comparable to issuing and encrypting a verification token, done (and discarded) on the paths that issue
/// nothing (a confirmed or unknown email, an active cooldown). It narrows the obvious timing
/// difference between those paths and a real issue; it is not a constant-time guarantee.
/// </summary>
public sealed class VerificationTimingDecoy(VerificationTokenKeys keys, OutboundMessageProtector protector)
{
    public void Run()
    {
        Span<byte> secret = stackalloc byte[48];
        RandomNumberGenerator.Fill(secret);
        _ = HMACSHA256.HashData(keys.Active, secret);
        _ = protector.Protect(
            new OutboundBinding(Guid.CreateVersion7(), "email_verification", "decoy@invalid", "en", DateTimeOffset.UnixEpoch),
            new OutboundPayload(Convert.ToBase64String(secret), Guid.Empty));
    }
}

internal static class AccountErrors
{
    public static Error Unavailable { get; } = new(ErrorCodes.ServiceUnavailable);

    /// <summary>
    /// The one safe error for every invalid, expired, replayed, wrong-purpose or unknown-account token (owner decision
    /// D3): 400 VALIDATION_FAILED, field <c>token</c>, code INVALID. It reveals neither the token state nor the account.
    /// </summary>
    public static Error InvalidToken { get; } = Error.Validation([new FieldError("token", FieldErrorCodes.Invalid)]);

    public static bool IsDuplicate(IdentityResult result) =>
        result.Errors.Any(static e => e.Code is nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName));

    /// <summary>Identity validation outcomes the shape validator could not catch; anything else is unexpected.</summary>
    public static Error? FieldErrors(IdentityResult result)
    {
        var fields = new List<FieldError>();
        foreach (var error in result.Errors)
        {
            if (error.Code.StartsWith("Password", StringComparison.Ordinal))
            {
                fields.Add(new FieldError("password", error.Code == nameof(IdentityErrorDescriber.PasswordTooShort) ? FieldErrorCodes.TooShort : FieldErrorCodes.Invalid));
            }
            else if (error.Code is nameof(IdentityErrorDescriber.InvalidEmail) or nameof(IdentityErrorDescriber.InvalidUserName))
            {
                fields.Add(new FieldError("email", FieldErrorCodes.InvalidFormat));
            }
            else
            {
                return null;
            }
        }

        return fields.Count == 0 ? null : Error.Validation(fields.Distinct().ToList());
    }
}

/// <summary>What asked for a verification reissue (CR-I01-06).</summary>
public enum VerificationReissueTrigger
{
    /// <summary>Register for an existing account: never replaces a still-valid token.</summary>
    Registration,

    /// <summary>Explicit ResendVerification: replaces the token, within the cooldown and issuance cap.</summary>
    Resend,
}

/// <summary>
/// The shared, enumeration-safe verification issuance of Register (for an existing account) and ResendVerification
/// (ADR-015 Amendments A2/A3). For a pending account it replaces the verification token (the previous one stops
/// validating) and enqueues a new encrypted message, atomically, under the account's row lock, when the policy allows it:
/// the cooldown has passed, the persistent per-account issuance cap is not reached and, for registration, the current
/// token is no longer valid. Unknown, confirmed, valid-token (registration), cooling-down and capped accounts get no
/// state change. The second transaction always runs with the same
/// shape: for an unknown or confirmed email it runs on a fresh server-generated id that matches no row and rolls back
/// (no obvious existence short circuit; not a constant-time claim). It never changes a confirmed account and never sets
/// a password.
/// </summary>
public sealed class VerificationReissue(
    UserManager<DocRelayUser> users,
    IdentityUserStore store,
    EmailVerificationTokens tokens,
    ControlPlaneUnitOfWork unitOfWork,
    ControlPlaneScope scope,
    IdentityModuleDbContext db,
    OutboundMessageWriter outbound,
    VerificationTimingDecoy decoy)
{
    /// <summary>1. Server-side lookup: a restricted global control-plane read, without a user scope or actor.</summary>
    public async Task<DocRelayUser?> FindAsync(string email, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await unitOfWork.EnlistAsync(db, cancellationToken).ConfigureAwait(false);
            return await users.FindByEmailAsync(email).ConfigureAwait(false);
        }
        finally
        {
            await unitOfWork.RollbackAsync().ConfigureAwait(false);
        }
    }

    /// <summary>2. Reissue for <paramref name="found"/> if it is pending and the policy allows it; always acknowledges.</summary>
    public async Task<Acknowledgement> ReissueAsync(
        DocRelayUser? found, string? requestedLocale, VerificationReissueTrigger trigger, CancellationToken cancellationToken)
    {
        var eligible = found is { EmailConfirmed: false };
        var target = eligible ? found!.Id : Guid.CreateVersion7();
        scope.EnterUser(target);
        await unitOfWork.BeginAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await unitOfWork.EnlistAsync(db, cancellationToken).ConfigureAwait(false);
            var locked = await store.LockAsync(target, cancellationToken).ConfigureAwait(false);
            var user = await users.FindByIdAsync(target.ToString()).ConfigureAwait(false);
            var stored = await tokens.ReadForUpdateAsync(target, cancellationToken).ConfigureAwait(false);
            var state = stored?.State;
            // Database time, read after both row locks (CR-I01-02); the policy is re-checked by IssueAsync under the same locks.
            var now = await tokens.NowAsync(cancellationToken).ConfigureAwait(false);
            var keepsValidToken = trigger == VerificationReissueTrigger.Registration
                && state is not null && state.IsValidAt(now.ToUnixTimeMilliseconds());
            if (!eligible || !locked || user is null || user.EmailConfirmed || state is { Consumed: true } || keepsValidToken
                || !tokens.MayIssue(stored, now))
            {
                await unitOfWork.RollbackAsync().ConfigureAwait(false);
                decoy.Run();
                return Acknowledgement.Instance;
            }

            var token = await users.GenerateEmailConfirmationTokenAsync(user).ConfigureAwait(false);
            var locale = AccountDefaults.IsSupportedLocale(requestedLocale) ? requestedLocale! : user.Locale;
            await outbound.EnqueueEmailVerificationAsync(user.Id, user.Email!, locale, token, tokens.ExpiryOf(token), cancellationToken).ConfigureAwait(false);
            await unitOfWork.CommitAsync(CancellationToken.None).ConfigureAwait(false); // never abandon a started commit
            return Acknowledgement.Instance;
        }
        catch (VerificationIssuanceDeniedException)
        {
            // The re-check under the lock refused (e.g. the database clock stepped back between the two reads): the
            // same outcome as any other denied issuance, never a distinguishable error.
            await unitOfWork.RollbackAsync().ConfigureAwait(false);
            decoy.Run();
            return Acknowledgement.Instance;
        }
        catch
        {
            await unitOfWork.RollbackAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>
/// Register, email-first (ADR-015 Amendment A2): only an email address and the resolved locale. A new email creates a
/// <b>pending</b> global account (no password, no display name, unconfirmed) through <see cref="UserManager{TUser}"/>,
/// issues its verification token and enqueues the encrypted message in one control-plane transaction. For an existing
/// pending account registration never replaces a still-valid token or queues another message (CR-I01-06); once the
/// token has expired it reissues within the cooldown and issuance cap, so the mailbox owner can recover. A confirmed
/// account is never changed. Every outcome is the same
/// generic acknowledgement. Nobody can choose credentials here (account pre-hijacking is closed).
/// </summary>
public sealed class RegisterHandler(
    UserManager<DocRelayUser> users,
    EmailVerificationTokens tokens,
    ControlPlaneUnitOfWork unitOfWork,
    ControlPlaneScope scope,
    IdentityModuleDbContext db,
    IdentityReadiness readiness,
    OutboundMessageWriter outbound,
    VerificationReissue reissue,
    VerificationTimingDecoy decoy) : ICommandHandler<RegisterCommand, Acknowledgement>
{
    public async Task<Result<Acknowledgement>> HandleAsync(RegisterCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!readiness.CanIssueVerification)
        {
            return AccountErrors.Unavailable; // before any account lookup: no 200-versus-503 distinction
        }

        var found = await reissue.FindAsync(command.Email!, cancellationToken).ConfigureAwait(false);
        if (found is not null)
        {
            return await reissue.ReissueAsync(found, command.Locale, VerificationReissueTrigger.Registration, cancellationToken).ConfigureAwait(false);
        }

        // The id of the account this command may create, generated by the server: the only value app.user_id can take.
        var userId = Guid.CreateVersion7();
        scope.EnterUser(userId);
        var user = new DocRelayUser
        {
            Id = userId,
            UserName = command.Email,
            Email = command.Email,
            EmailConfirmed = false,
            PasswordHash = null,
            DisplayName = null,
            Locale = command.Locale!,
            TimeZone = AccountDefaults.TimeZone,
        };

        await unitOfWork.BeginAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await unitOfWork.EnlistAsync(db, cancellationToken).ConfigureAwait(false);
            var created = await users.CreateAsync(user).ConfigureAwait(false);
            if (!created.Succeeded)
            {
                await unitOfWork.RollbackAsync().ConfigureAwait(false);
                if (AccountErrors.IsDuplicate(created))
                {
                    // A concurrent registration of the same email won the unique index: it issued the token.
                    decoy.Run();
                    return Acknowledgement.Instance;
                }

                return AccountErrors.FieldErrors(created) ?? throw new InvalidOperationException("Account creation failed unexpectedly.");
            }

            var token = await users.GenerateEmailConfirmationTokenAsync(user).ConfigureAwait(false);
            await outbound.EnqueueEmailVerificationAsync(user.Id, user.Email!, user.Locale, token, tokens.ExpiryOf(token), cancellationToken).ConfigureAwait(false);
            await unitOfWork.CommitAsync(CancellationToken.None).ConfigureAwait(false); // never abandon a started commit
            return Acknowledgement.Instance;
        }
        catch
        {
            await unitOfWork.RollbackAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>
/// VerifyEmail = activation (ADR-015 Amendment A2): the mailbox owner proves control with the single-use token and sets
/// the account's initial password and display name. In one control-plane transaction: lock the account, then consume the
/// token (database clock, after the locks), then <see cref="UserManager{TUser}.AddPasswordAsync"/> (framework password
/// validation and hashing, security stamp rotation) writes password, display name and confirmation in one statement,
/// which <c>users_activation_guard</c> accepts only as the initial pending → confirmed transition. Any failure (including
/// an invalid password) rolls back, so the token stays usable. No session, workspace or sign-in.
/// </summary>
public sealed class VerifyEmailHandler(
    UserManager<DocRelayUser> users,
    IdentityUserStore store,
    ControlPlaneUnitOfWork unitOfWork,
    IdentityModuleDbContext db,
    IdentityReadiness readiness) : ICommandHandler<VerifyEmailCommand, Acknowledgement>
{
    public async Task<Result<Acknowledgement>> HandleAsync(VerifyEmailCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!readiness.CanVerify)
        {
            return AccountErrors.Unavailable;
        }

        if (!EmailVerificationTokens.TryReadUserId(command.Token, out var userId))
        {
            return AccountErrors.InvalidToken;
        }

        // No control scope: activation writes no outbound row, and the token's user id is only a lookup key.
        await unitOfWork.BeginAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await unitOfWork.EnlistAsync(db, cancellationToken).ConfigureAwait(false);
            var user = await store.LockAsync(userId, cancellationToken).ConfigureAwait(false)
                ? await users.FindByIdAsync(userId.ToString()).ConfigureAwait(false)
                : null;
            if (user is null || user.EmailConfirmed
                || !await users.VerifyUserTokenAsync(user, EmailVerificationTokenProvider.ProviderName, EmailVerificationTokenProvider.Purpose, command.Token!)
                    .ConfigureAwait(false))
            {
                await unitOfWork.RollbackAsync().ConfigureAwait(false);
                return AccountErrors.InvalidToken;
            }

            user.DisplayName = command.DisplayName;
            user.EmailConfirmed = true;
            var activated = await users.AddPasswordAsync(user, command.Password!).ConfigureAwait(false);
            if (!activated.Succeeded)
            {
                await unitOfWork.RollbackAsync().ConfigureAwait(false);
                return AccountErrors.FieldErrors(activated) ?? AccountErrors.InvalidToken;
            }

            await unitOfWork.CommitAsync(CancellationToken.None).ConfigureAwait(false); // never abandon a started commit
            return Acknowledgement.Instance;
        }
        catch
        {
            await unitOfWork.RollbackAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>ResendVerification: the shared reissue (unchanged contract; cooldown and issuance cap, ADR-015 Amendment A3).</summary>
public sealed class ResendVerificationHandler(IdentityReadiness readiness, VerificationReissue reissue)
    : ICommandHandler<ResendVerificationCommand, Acknowledgement>
{
    public async Task<Result<Acknowledgement>> HandleAsync(ResendVerificationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!readiness.CanIssueVerification)
        {
            return AccountErrors.Unavailable;
        }

        var found = await reissue.FindAsync(command.Email!, cancellationToken).ConfigureAwait(false);
        return await reissue.ReissueAsync(found, command.Locale, VerificationReissueTrigger.Resend, cancellationToken).ConfigureAwait(false);
    }
}
