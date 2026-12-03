using DocRelay.Identity.Domain.Verification;

namespace DocRelay.UnitTests.Identity;

/// <summary>
/// The pure issuance policy (ADR-015 Amendments A2/A3/A4): every decision and every boundary, in milliseconds, without a
/// database. The real-PostgreSQL suite (VerificationIssuancePolicyTests in the integration tests) keeps the same rules
/// end to end under the row locks and the database clock.
/// </summary>
public sealed class VerificationIssuancePolicyTests
{
    private static readonly IssuanceSettings Settings = new(TimeSpan.FromHours(24), TimeSpan.FromSeconds(60), 3, TimeSpan.FromMinutes(15));
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);

    private static StoredVerificationToken Stored(DateTimeOffset issuedAt, bool consumed = false, params DateTimeOffset[] history) =>
        StoredVerificationToken.Of(new VerificationTokenState(
            new VerificationCredential(1, "digest"), issuedAt, issuedAt + Settings.TokenLifetime, consumed, history.Length == 0 ? [issuedAt] : history));

    private static IssuanceDecision Decide(StoredVerificationToken stored, DateTimeOffset now, ReissueTrigger trigger = ReissueTrigger.Resend, bool pending = true) =>
        VerificationIssuancePolicy.Decide(pending, stored, now, trigger, Settings);

    [Theory]
    [InlineData(ReissueTrigger.Registration)]
    [InlineData(ReissueTrigger.Resend)]
    public void A_missing_token_is_issued_for_a_pending_account(ReissueTrigger trigger) =>
        Assert.Equal(IssuanceDecision.Issue, Decide(StoredVerificationToken.Missing, T0, trigger));

    [Fact]
    public void Only_a_pending_account_receives_a_token() =>
        Assert.Equal(IssuanceDecision.AccountNotPending, Decide(StoredVerificationToken.Missing, T0, pending: false));

    [Fact]
    public void An_unreadable_state_allows_nothing_and_is_never_treated_as_missing()
    {
        Assert.Equal(IssuanceDecision.StateUnreadable, Decide(StoredVerificationToken.Unreadable, T0));
        Assert.Equal(IssuanceDecision.StateUnreadable, Decide(StoredVerificationToken.Unreadable, T0.AddDays(30), ReissueTrigger.Registration));
    }

    [Fact]
    public void A_consumed_token_is_never_replaced() =>
        Assert.Equal(IssuanceDecision.TokenConsumed, Decide(Stored(T0, consumed: true), T0.AddDays(2)));

    [Fact]
    public void Registration_keeps_a_valid_token_until_the_millisecond_it_expires()
    {
        var stored = Stored(T0);
        Assert.Equal(IssuanceDecision.KeepValidToken, Decide(stored, T0.AddHours(24).AddMilliseconds(-1), ReissueTrigger.Registration));
        Assert.Equal(IssuanceDecision.Issue, Decide(stored, T0.AddHours(24), ReissueTrigger.Registration));
    }

    [Fact]
    public void Resend_replaces_a_valid_token_once_the_cooldown_passed()
    {
        var stored = Stored(T0);
        Assert.Equal(IssuanceDecision.CoolingDown, Decide(stored, T0.AddMilliseconds(59_999)));
        Assert.Equal(IssuanceDecision.Issue, Decide(stored, T0.AddMilliseconds(60_000)));
    }

    [Fact]
    public void The_rolling_window_counts_issuances_strictly_newer_than_now_minus_window()
    {
        // Three issuances at t, t+1 min, t+2 min: capped until the oldest leaves the window at exactly t+15 min.
        var stored = Stored(T0.AddMinutes(2), false, T0, T0.AddMinutes(1), T0.AddMinutes(2));
        Assert.Equal(IssuanceDecision.IssuanceCapReached, Decide(stored, T0.AddMinutes(15).AddMilliseconds(-1)));
        Assert.Equal(IssuanceDecision.Issue, Decide(stored, T0.AddMinutes(15)));
    }

    [Fact]
    public void The_cooldown_is_checked_before_the_cap() =>
        Assert.Equal(IssuanceDecision.CoolingDown,
            Decide(Stored(T0.AddMinutes(2), false, T0, T0.AddMinutes(1), T0.AddMinutes(2)), T0.AddMinutes(2).AddSeconds(30)));

    [Fact]
    public void A_clock_that_stepped_back_never_issues()
    {
        // The database clock behind the last issuance: negative elapsed time is inside the cooldown.
        Assert.Equal(IssuanceDecision.CoolingDown, Decide(Stored(T0), T0.AddMinutes(-5)));
    }

    [Fact]
    public void A_plan_keeps_only_the_window_and_appends_now_with_a_whole_millisecond_expiry()
    {
        var stored = Stored(T0.AddMinutes(14), false, T0, T0.AddMinutes(1), T0.AddMinutes(14));
        var now = T0.AddMinutes(15).AddTicks(7); // sub-millisecond ticks never reach the persisted state
        var plan = VerificationIssuancePolicy.Plan(stored, now, Settings with { TokenLifetime = TimeSpan.FromHours(24).Add(TimeSpan.FromTicks(5)) });

        Assert.Equal([T0.AddMinutes(1), T0.AddMinutes(14), now], plan.Issuances);
        Assert.Equal(now, plan.IssuedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds((now + TimeSpan.FromHours(24)).ToUnixTimeMilliseconds()), plan.ExpiresAt);
    }

    [Fact]
    public void A_first_plan_has_only_this_issuance() =>
        Assert.Equal([T0], VerificationIssuancePolicy.Plan(StoredVerificationToken.Missing, T0, Settings).Issuances);

    [Fact]
    public void Consumption_is_single_use_and_keeps_issue_and_expiry()
    {
        var state = Stored(T0).State!;
        var consumed = state.Consume();

        Assert.True(consumed.Consumed);
        Assert.Equal((state.IssuedAt, state.ExpiresAt, state.Credential), (consumed.IssuedAt, consumed.ExpiresAt, consumed.Credential));
        Assert.False(consumed.IsValidAt(T0));
        Assert.Throws<InvalidOperationException>(() => consumed.Consume());
    }

    [Fact]
    public void Sensitive_values_never_print()
    {
        var state = Stored(T0).State!;
        Assert.DoesNotContain("digest", state.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("digest", state.Credential.ToString(), StringComparison.Ordinal);
    }

    // ---- The persistence-boundary re-check (PermitsTransition) ----

    private static VerificationTokenState Issued(StoredVerificationToken stored, DateTimeOffset at)
    {
        var plan = VerificationIssuancePolicy.Plan(stored, at, Settings);
        return new VerificationTokenState(new VerificationCredential(2, "new-digest"), plan.IssuedAt, plan.ExpiresAt, false, plan.Issuances);
    }

    [Fact]
    public void The_store_check_accepts_exactly_what_the_issuer_produces()
    {
        Assert.True(VerificationIssuancePolicy.PermitsTransition(StoredVerificationToken.Missing, Issued(StoredVerificationToken.Missing, T0), Settings));
        var stored = Stored(T0);
        Assert.True(VerificationIssuancePolicy.PermitsTransition(stored, Issued(stored, T0.AddSeconds(60)), Settings));
        Assert.True(VerificationIssuancePolicy.PermitsTransition(stored, stored.State!.Consume(), Settings));
    }

    [Fact]
    public void The_store_check_refuses_every_transition_the_policy_forbids()
    {
        var stored = Stored(T0);
        var capped = Stored(T0.AddMinutes(2), false, T0, T0.AddMinutes(1), T0.AddMinutes(2));
        var issued = Issued(stored, T0.AddSeconds(60));

        Assert.False(VerificationIssuancePolicy.PermitsTransition(stored, Issued(stored, T0.AddSeconds(59)), Settings));          // cooldown
        Assert.False(VerificationIssuancePolicy.PermitsTransition(capped, Issued(capped, T0.AddMinutes(14)), Settings));         // cap
        Assert.False(VerificationIssuancePolicy.PermitsTransition(StoredVerificationToken.Unreadable, Issued(StoredVerificationToken.Missing, T0), Settings));
        Assert.False(VerificationIssuancePolicy.PermitsTransition(stored, issued with { ExpiresAt = issued.ExpiresAt.AddDays(30) }, Settings));
        Assert.False(VerificationIssuancePolicy.PermitsTransition(stored, issued with { Issuances = [issued.IssuedAt] }, Settings)); // history reset
        Assert.False(VerificationIssuancePolicy.PermitsTransition(Stored(T0, consumed: true), Issued(stored, T0.AddDays(2)), Settings));
        Assert.False(VerificationIssuancePolicy.PermitsTransition(StoredVerificationToken.Missing, issued with { Consumed = true }, Settings));
        Assert.False(VerificationIssuancePolicy.PermitsTransition(stored, issued with { Consumed = true }, Settings));             // consume a different token
    }
}
