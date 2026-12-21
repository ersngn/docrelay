using System.Text.RegularExpressions;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// I04-SEC-01 PC-2 inventory (I-B4, design §6 and §12 V-3): every statement that locks an <c>identity.users</c> row —
/// <c>IMfaStore.LockAccountAsync</c> (RS-56) and <c>IAccountStore.ReadForUpdateAsync</c> — is reached only from a class
/// that takes an admission lease first (<c>admission.TryEnter</c>), or is listed here as exempt with its reason. A new
/// caller fails this test until it is admitted or reviewed.
/// </summary>
public sealed partial class AccountAdmissionInventoryTests
{
    /// <summary>Each account-row locker and the admission operation it must use (its bucket follows; I04-SEC-02 T-15).</summary>
    private static readonly Dictionary<string, string> Admitted = new(StringComparer.Ordinal)
    {
        ["VerifySignInMfaHandler"] = "VerifySignInMfa", // Account, after the binding match
        ["BeginMfaSetupHandler"] = "BeginMfaSetup", // Account
        ["ConfirmMfaHandler"] = "ConfirmMfa", // Account, before the per-session quota
        ["DisableMfaHandler"] = "DisableMfa", // Account
        ["StepUpHandler"] = "StepUp", // Account, before the per-session quota
        ["RevokeSessionHandler"] = "RevokeSession", // Revocation, after the valid-target pre-read
        ["SignInHandler"] = "SignIn", // Account, after the password check (refusal = invalid credential)
        ["VerifyEmailHandler"] = "VerifyEmail", // Verification, before any database access
        ["VerificationReissue"] = "Reissue", // Verification (refusal = the not-issued acknowledgement)
    };

    /// <summary>Session-row writers without the account lock that are admitted too (I04-SEC-01 O-1, O-2; I04-SEC-02).</summary>
    private static readonly Dictionary<string, string> SessionWriters = new(StringComparer.Ordinal)
    {
        ["SignOutHandler"] = "SignOut", // Revocation
        ["SessionValidator"] = "Refresh", // Account; skipped when refused
    };

    /// <summary>Lockers that need no lease of their own, with the reviewed reason (design §12.5 m-5).</summary>
    private static readonly Dictionary<string, string> Exempt = new(StringComparer.Ordinal)
    {
        ["VerificationIssuer"] = "locks only the token row (user_tokens), always inside VerificationReissue's admitted section or the "
                                 + "new-account registration transaction, which waits only on the unique-index insert of a concurrent registration",
    };

    private readonly string _root = ProjectGraph.FindRepositoryRoot();

    [Fact]
    public void Every_account_row_locker_is_admitted()
    {
        var callers = new Dictionary<string, bool>(StringComparer.Ordinal);
        var bodies = new Dictionary<string, string>(StringComparer.Ordinal);
        var identity = Path.Combine(_root, "src", "Modules", "Identity");
        foreach (var file in Directory.EnumerateFiles(identity, "*.cs", SearchOption.AllDirectories)
                     .Where(static f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            var classes = ClassDeclaration().Matches(text).ToList();
            for (var i = 0; i < classes.Count; i++)
            {
                var start = classes[i].Index;
                var end = i + 1 < classes.Count ? classes[i + 1].Index : text.Length;
                var body = text[start..end];
                var name = classes[i].Groups["name"].Value;
                if (LockCall().IsMatch(body))
                {
                    callers[name] = body.Contains("admission.TryEnter(", StringComparison.Ordinal);
                }

                bodies[name] = body;
            }
        }

        Assert.Equal(Admitted.Keys.Concat(Exempt.Keys).Order(StringComparer.Ordinal), callers.Keys.Order(StringComparer.Ordinal));
        var unadmitted = callers.Where(static c => !c.Value && !Exempt.ContainsKey(c.Key)).Select(static c => c.Key).ToList();
        Assert.True(unadmitted.Count == 0, $"account-row lockers without an admission lease: {string.Join(", ", unadmitted)}");

        // T-15: each admitted class names exactly its operation (the operation decides the bucket).
        foreach (var (name, operation) in Admitted.Concat(SessionWriters))
        {
            Assert.True(bodies.TryGetValue(name, out var body), $"{name} not found");
            var used = TryEnterOperation().Matches(body).Select(static m => m.Groups["op"].Value).Distinct().ToList();
            Assert.True(used.SequenceEqual([operation]), $"{name} must admit as {operation}, found [{string.Join(", ", used)}]");
        }
    }

    // Call sites only (a member access), not the store implementations or the port declarations.
    [GeneratedRegex(@"\.(?:LockAccountAsync|ReadForUpdateAsync)\(")]
    private static partial Regex LockCall();

    [GeneratedRegex(@"admission\.TryEnter\(AdmissionOperation\.(?<op>[A-Za-z]+)")]
    private static partial Regex TryEnterOperation();

    [GeneratedRegex(@"^\s*(?:public|internal)\b[\w\s]*?\b(?:class|record)\s+(?<name>[A-Z]\w*)", RegexOptions.Multiline)]
    private static partial Regex ClassDeclaration();
}
