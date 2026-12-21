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
    private static readonly Dictionary<string, string> Admitted = new(StringComparer.Ordinal)
    {
        ["VerifySignInMfaHandler"] = "Account bucket, after the binding match",
        ["BeginMfaSetupHandler"] = "Account bucket",
        ["ConfirmMfaHandler"] = "Account bucket, before the per-session quota",
        ["DisableMfaHandler"] = "Account bucket",
        ["StepUpHandler"] = "Account bucket, before the per-session quota",
        ["RevokeSessionHandler"] = "Account bucket",
        ["SignInHandler"] = "Account bucket, after the password check (refusal = invalid credential)",
        ["VerifyEmailHandler"] = "Verification bucket, before any database access",
        ["VerificationReissue"] = "Verification bucket (refusal = the not-issued acknowledgement)",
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
                if (LockCall().IsMatch(body))
                {
                    callers[classes[i].Groups["name"].Value] = body.Contains("admission.TryEnter(", StringComparison.Ordinal);
                }
            }
        }

        Assert.Equal(Admitted.Keys.Concat(Exempt.Keys).Order(StringComparer.Ordinal), callers.Keys.Order(StringComparer.Ordinal));
        var unadmitted = callers.Where(static c => !c.Value && !Exempt.ContainsKey(c.Key)).Select(static c => c.Key).ToList();
        Assert.True(unadmitted.Count == 0, $"account-row lockers without an admission lease: {string.Join(", ", unadmitted)}");
    }

    // Call sites only (a member access), not the store implementations or the port declarations.
    [GeneratedRegex(@"\.(?:LockAccountAsync|ReadForUpdateAsync)\(")]
    private static partial Regex LockCall();

    [GeneratedRegex(@"^\s*(?:public|internal)\b[\w\s]*?\b(?:class|record)\s+(?<name>[A-Z]\w*)", RegexOptions.Multiline)]
    private static partial Regex ClassDeclaration();
}
