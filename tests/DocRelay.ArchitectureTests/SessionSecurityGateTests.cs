using System.Reflection;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// I02 programming contract (ADR-015 A8; design note I02 §4.14): who may touch <c>IdentityModuleDbContext.Users</c> (each
/// reviewed to project its columns, so no query materializes <c>password_hash</c>), who may touch the session table, and
/// that only the reviewed credential statement exists for the password hash. Application-level guardrails: they do not
/// restrict SQL run with compromised database credentials.
/// </summary>
public sealed class SessionSecurityGateTests
{
    private const string Context = "DocRelay.Identity.Infrastructure.Persistence.IdentityModuleDbContext";
    private static readonly List<Assembly> Assemblies = IlCalls.DocRelayAssemblies();

    private static List<string> CallersOf(string getter) =>
        [.. Assemblies.SelectMany(IlCalls.CallSites)
            .Where(c => c.Callee.DeclaringType?.FullName == Context && c.Callee.Name == getter)
            .Select(static c => c.Owner).Distinct().Order(StringComparer.Ordinal)];

    [Fact]
    public void Only_reviewed_methods_query_the_users_set_and_each_projects_its_columns()
    {
        Assert.Equal(
        [
            "DocRelay.Identity.Infrastructure.Accounts.AccountStore.ActivateAsync",
            "DocRelay.Identity.Infrastructure.Accounts.AccountStore.FindByEmailAsync",
            // I04-SEC-01 §12 V-1: the unlocked confirmed check before verify-email's lock (an existence test; no column read).
            "DocRelay.Identity.Infrastructure.Accounts.AccountStore.IsConfirmedAsync",
            "DocRelay.Identity.Infrastructure.Accounts.IdentityUserStore.CreateAsync",
            "DocRelay.Identity.Infrastructure.Accounts.IdentityUserStore.FindByEmailAsync",
            "DocRelay.Identity.Infrastructure.Accounts.IdentityUserStore.FindByNameAsync",
            "DocRelay.Identity.Infrastructure.Accounts.IdentityUserStore.FindUserAsync",
            // I04: the unlocked account read (no password hash) and the targeted MFA flag/stamp update.
            "DocRelay.Identity.Infrastructure.Mfa.MfaStore.FindAccountAsync",
            "DocRelay.Identity.Infrastructure.Mfa.MfaStore.SetTwoFactorAsync",
            "DocRelay.Identity.Infrastructure.Sessions.SessionValidator.ValidateAsync",
        ], CallersOf("get_Users"));
        Assert.Empty(IlCalls.Unresolved);
    }

    [Fact]
    public void Only_the_session_store_and_validator_touch_the_session_table()
    {
        Assert.Equal(
        [
            // I04: other sessions revoked on enrolment and disable; the §5.7 validity predicate; the replacement session.
            "DocRelay.Identity.Infrastructure.Mfa.MfaStore.RevokeOtherSessionsAsync",
            "DocRelay.Identity.Infrastructure.Mfa.MfaStore.ValidSessions",
            "DocRelay.Identity.Infrastructure.Sessions.SessionStore.CreateAsync",
            "DocRelay.Identity.Infrastructure.Sessions.SessionStore.ReplaceAsync",
            "DocRelay.Identity.Infrastructure.Sessions.SessionStore.RevokeAsync",
            "DocRelay.Identity.Infrastructure.Sessions.SessionValidator.RefreshLastSeenAsync",
            "DocRelay.Identity.Infrastructure.Sessions.SessionValidator.ValidateAsync",
        ], CallersOf("get_Sessions"));
    }

    [Fact]
    public void The_password_hash_is_selected_only_by_the_reviewed_credential_statement()
    {
        var owners = Assemblies.SelectMany(IlCalls.StringLiterals)
            .Where(static l => l.Text.Contains("password_hash", StringComparison.Ordinal) && l.Text.Contains("SELECT", StringComparison.OrdinalIgnoreCase))
            .Select(static l => l.Owner).Distinct().Order(StringComparer.Ordinal).ToList();

        Assert.Equal(["DocRelay.Identity.Infrastructure.Sessions.CredentialStore.FindAsync"], owners);
    }
}
