using System.Net.Sockets;
using System.Security.Authentication;
using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Results;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>H-11 request budget and H-06 result attribution.</summary>
public sealed class BudgetAndResultTests
{
    private static readonly RunLimits Small = new(10, 10, 5, 1_000, 2_000, 20, 2, 60);

    private static OperationCost Put(long bytes = 10) => new(RequestClass.PutClass, bytes, 0, 1, bytes, 1);

    [Fact]
    public void Requests_are_allowed_up_to_the_limit_minus_reserved_probe_capacity_and_refused_after()
    {
        var budget = new RequestBudget(Small, new FakeClock(Synthetic.Now));
        var ok = 0;
        while (budget.TryReserve(new OperationCost(RequestClass.PutClass, 0, 0, 0, 0, 0)).Reservation is not null)
        {
            ok++;
        }

        Assert.Equal(Small.MaxPutClassRequests - Small.MaxProbeObjects, ok);
        Assert.Equal(BudgetDenial.PutClassExhausted, budget.TryReserve(new OperationCost(RequestClass.PutClass, 0, 0, 0, 0, 0)).Denial);
    }

    [Fact]
    public void Stored_objects_bytes_and_downloads_are_enforced_at_the_exact_limit()
    {
        var budget = new RequestBudget(Small, new FakeClock(Synthetic.Now));
        // 1,000 bytes minus 2 reserved probes × 16 bytes = 968 bytes for ordinary operations.
        Assert.NotNull(budget.TryReserve(Put(484)).Reservation);
        Assert.NotNull(budget.TryReserve(Put(484)).Reservation);
        Assert.Equal(BudgetDenial.StoredBytesExhausted, budget.TryReserve(Put(1)).Denial);
        Assert.NotNull(budget.TryReserve(Put(16), isStopProbe: true).Reservation);

        var downloads = new RequestBudget(Small, new FakeClock(Synthetic.Now));
        Assert.NotNull(downloads.TryReserve(new OperationCost(RequestClass.GetClass, 0, 2_000, 0, 0, 0)).Reservation);
        Assert.Equal(BudgetDenial.DownloadBytesExhausted, downloads.TryReserve(new OperationCost(RequestClass.GetClass, 0, 1, 0, 0, 0)).Denial);
    }

    [Fact]
    public void Download_reservations_settle_to_the_actual_size_and_storage_release_is_explicit()
    {
        var budget = new RequestBudget(Small, new FakeClock(Synthetic.Now));
        var (reservation, _) = budget.TryReserve(new OperationCost(RequestClass.GetClass, 0, 2_000, 0, 0, 0));
        reservation!.SettleDownload(100);
        Assert.Equal(100, budget.Snapshot().DownloadedBytes);

        var (write, _) = budget.TryReserve(Put(100));
        Assert.Equal(1, budget.Snapshot().StoredObjects);
        write!.ReleaseStorage();
        write.ReleaseStorage();
        Assert.Equal(0, budget.Snapshot().StoredObjects);
        Assert.Equal(2, budget.Snapshot().Attempts);
    }

    [Fact]
    public async Task Concurrent_reservations_never_exceed_the_limit()
    {
        var budget = new RequestBudget(new RunLimits(1_000, 1_000, 101, 1_000_000, 1, 1_000, 1, 60), new FakeClock(Synthetic.Now));
        var granted = 0;
        await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 10; i++)
            {
                if (budget.TryReserve(Put()).Reservation is not null)
                {
                    Interlocked.Increment(ref granted);
                }
            }
        }, TestContext.Current.CancellationToken)));

        Assert.Equal(100, granted);
        Assert.Equal(100, budget.Snapshot().StoredObjects);
    }

    [Fact]
    public void Retries_are_separate_attempts_and_exhaust_the_budget()
    {
        var budget = new RequestBudget(Small, new FakeClock(Synthetic.Now));
        var attempts = 0;
        for (var retry = 0; retry < 20; retry++)
        {
            if (budget.TryReserve(new OperationCost(RequestClass.GetClass, 0, 0, 0, 0, 0)).Reservation is null)
            {
                break;
            }

            attempts++;
        }

        Assert.Equal(Small.MaxGetClassRequests, attempts);
        Assert.Equal(attempts, budget.Snapshot().Attempts);
    }

    [Fact]
    public void After_stop_only_probe_reservations_are_possible_and_probe_capacity_is_capped()
    {
        var budget = new RequestBudget(Small, new FakeClock(Synthetic.Now));
        budget.Stop();

        Assert.Equal(BudgetDenial.StopActive, budget.TryReserve(Put()).Denial);
        Assert.NotNull(budget.TryReserve(Put(16), isStopProbe: true).Reservation);
        Assert.NotNull(budget.TryReserve(Put(16), isStopProbe: true).Reservation);
        Assert.Equal(BudgetDenial.ProbeCapacityExhausted, budget.TryReserve(Put(16), isStopProbe: true).Denial);
    }

    [Fact]
    public void Probe_capacity_is_reserved_from_ordinary_operations()
    {
        var budget = new RequestBudget(Small, new FakeClock(Synthetic.Now));
        for (var i = 0; i < Small.MaxStoredObjects - Small.MaxProbeObjects; i++)
        {
            Assert.NotNull(budget.TryReserve(Put(1)).Reservation);
        }

        Assert.Equal(BudgetDenial.StoredObjectsExhausted, budget.TryReserve(Put(1)).Denial);
        Assert.NotNull(budget.TryReserve(Put(1), isStopProbe: true).Reservation);
    }

    [Fact]
    public void Run_duration_unknown_classes_negative_costs_and_overflow_are_refused()
    {
        var clock = new FakeClock(Synthetic.Now);
        var budget = new RequestBudget(Small, clock);
        Assert.Equal(BudgetDenial.UnknownRequestClass, budget.TryReserve(new OperationCost(RequestClass.Unknown, 0, 0, 0, 0, 0)).Denial);
        Assert.Equal(BudgetDenial.InvalidCost, budget.TryReserve(new OperationCost(RequestClass.GetClass, -1, 0, 0, 0, 0)).Denial);
        var overflow = new RequestBudget(RunLimits.ApprovedPhase1Maxima, clock);
        Assert.NotNull(overflow.TryReserve(new OperationCost(RequestClass.GetClass, 0, 1, 0, 0, 0)).Reservation);
        Assert.Equal(BudgetDenial.Overflow, overflow.TryReserve(new OperationCost(RequestClass.GetClass, 0, long.MaxValue, 0, 0, 0)).Denial);
        clock.Advance(TimeSpan.FromMinutes(Small.MaxRunMinutes));
        Assert.Equal(BudgetDenial.RunDurationExceeded, budget.TryReserve(Put()).Denial);
    }

    [Fact]
    public void Limits_above_the_approved_maxima_are_rejected_at_construction() =>
        Assert.Throws<ArgumentException>(() => new RequestBudget(RunLimits.ApprovedPhase1Maxima with { MaxStoredBytes = 5_000_000_001 }, new FakeClock(Synthetic.Now)));

    private static readonly CaseOutcome PassedControl = new(CaseStatus.Passed, "control");
    private static readonly DenialExpectation SignatureOnly = new([new AcceptedDenial(403, ErrorCodes.SignatureDoesNotMatch)], null, "hypothesis");

    [Fact]
    public void A_negative_check_passes_only_with_control_expected_code_and_unchanged_side_effects()
    {
        var denied = ProviderResponse.Error(403, ErrorCodes.SignatureDoesNotMatch);

        Assert.Equal(CaseStatus.Passed, CaseEvaluator.EvaluateNegative(PassedControl, denied, SignatureOnly, true).Status);
        Assert.Equal(CaseStatus.Inconclusive, CaseEvaluator.EvaluateNegative(new(CaseStatus.Failed, "x"), denied, SignatureOnly, true).Status);
        Assert.Equal(CaseStatus.NotTested, CaseEvaluator.EvaluateNegative(PassedControl, ProviderResponse.NotAttempted, SignatureOnly, true).Status);
        Assert.Equal(CaseStatus.Failed, CaseEvaluator.EvaluateNegative(PassedControl, denied, SignatureOnly, false).Status);
        Assert.Equal(CaseStatus.Failed, CaseEvaluator.EvaluateNegative(PassedControl, ProviderResponse.Ok(), SignatureOnly, true).Status);
    }

    [Theory]
    [InlineData(403, ErrorCodes.AccessDenied)]
    [InlineData(400, ErrorCodes.SignatureDoesNotMatch)]
    [InlineData(500, ErrorCodes.Unrecognized)]
    public void Wrong_status_or_code_is_never_a_pass(int status, string code) =>
        Assert.Equal(CaseStatus.Inconclusive, CaseEvaluator.EvaluateNegative(PassedControl, ProviderResponse.Error(status, code), SignatureOnly, true).Status);

    [Theory]
    [InlineData(ResponseKind.Transport)]
    [InlineData(ResponseKind.Dns)]
    [InlineData(ResponseKind.Tls)]
    [InlineData(ResponseKind.Timeout)]
    [InlineData(ResponseKind.Throttled)]
    [InlineData(ResponseKind.CredentialFailure)]
    public void Infrastructure_and_credential_failures_are_never_security_evidence(ResponseKind kind)
    {
        Assert.Equal(CaseStatus.Inconclusive, CaseEvaluator.EvaluateNegative(PassedControl, ProviderResponse.Infrastructure(kind), SignatureOnly, true).Status);
        Assert.Equal(CaseStatus.Inconclusive, CaseEvaluator.EvaluatePositive(ProviderResponse.Infrastructure(kind), true).Status);
    }

    [Fact]
    public void Attribution_required_denials_without_the_intended_control_are_denied_cause_unproven()
    {
        var expectation = new DenialExpectation([new AcceptedDenial(403, ErrorCodes.AccessDenied)], new HashSet<DenyDetail> { DenyDetail.ExplicitDenyResourcePolicy }, "h");

        Assert.Equal(CaseStatus.Passed, CaseEvaluator.EvaluateNegative(PassedControl,
            ProviderResponse.Error(403, ErrorCodes.AccessDenied, DenyDetail.ExplicitDenyResourcePolicy), expectation, true).Status);
        Assert.Equal(CaseStatus.DeniedCauseUnproven, CaseEvaluator.EvaluateNegative(PassedControl,
            ProviderResponse.Error(403, ErrorCodes.AccessDenied, DenyDetail.Unknown), expectation, true).Status);
        Assert.Equal(CaseStatus.DeniedCauseUnproven, CaseEvaluator.EvaluateNegative(PassedControl,
            ProviderResponse.Error(403, ErrorCodes.AccessDenied, DenyDetail.KmsDenied), expectation, true).Status);
    }

    [Fact]
    public void An_expiry_outside_an_intentional_expiry_case_is_not_a_pass()
    {
        var expired = RemoteErrorClassifier.FromProviderError(403, ErrorCodes.AccessDenied, "Request has expired");
        var accessDeniedByPolicy = new DenialExpectation([new AcceptedDenial(403, ErrorCodes.AccessDenied)],
            new HashSet<DenyDetail> { DenyDetail.ExplicitDenyResourcePolicy }, "h");

        Assert.Equal(DenyDetail.RequestExpired, expired.Detail);
        Assert.Equal(CaseStatus.DeniedCauseUnproven, CaseEvaluator.EvaluateNegative(PassedControl, expired, accessDeniedByPolicy, true).Status);
    }

    [Theory]
    [InlineData("User: x is not authorized ... with an explicit deny in a service control policy", DenyDetail.ExplicitDenyServiceControlPolicy)]
    [InlineData("... with an explicit deny in an identity-based policy", DenyDetail.ExplicitDenyIdentityPolicy)]
    [InlineData("... with an explicit deny in a resource-based policy", DenyDetail.ExplicitDenyResourcePolicy)]
    [InlineData("... because no identity-based policy allows the s3:GetObject action", DenyDetail.NoIdentityPolicyAllows)]
    [InlineData("Request has expired", DenyDetail.RequestExpired)]
    [InlineData("Access Denied", DenyDetail.Unknown)]
    [InlineData(null, DenyDetail.Unknown)]
    public void Deny_details_follow_documented_phrasings_only(string? message, DenyDetail expected) =>
        Assert.Equal(expected, RemoteErrorClassifier.ParseDenyDetail(ErrorCodes.AccessDenied, message));

    [Fact]
    public void Throttling_and_credential_codes_are_classified_as_infrastructure()
    {
        Assert.Equal(ResponseKind.Throttled, RemoteErrorClassifier.FromProviderError(503, "SlowDown", null).Kind);
        Assert.Equal(ResponseKind.CredentialFailure, RemoteErrorClassifier.FromProviderError(400, "ExpiredToken", null).Kind);
        Assert.Equal(ResponseKind.Timeout, RemoteErrorClassifier.FromProviderError(400, "RequestTimeout", null).Kind);
        Assert.Equal(ErrorCodes.Unrecognized, RemoteErrorClassifier.FromProviderError(400, "<script>alert(1)</script>", null).ErrorCode);
        Assert.Equal(ErrorCodes.NoErrorBody, RemoteErrorClassifier.FromProviderError(403, null, null).ErrorCode);
    }

    [Fact]
    public void Transport_exceptions_are_classified_without_keeping_messages()
    {
        Assert.Equal(ResponseKind.Dns, RemoteErrorClassifier.FromException(new HttpRequestException(HttpRequestError.NameResolutionError, "secret host")).Kind);
        Assert.Equal(ResponseKind.Tls, RemoteErrorClassifier.FromException(new HttpRequestException("x", new AuthenticationException("cert"))).Kind);
        Assert.Equal(ResponseKind.Dns, RemoteErrorClassifier.FromException(new SocketException((int)SocketError.HostNotFound)).Kind);
        Assert.Equal(ResponseKind.Timeout, RemoteErrorClassifier.FromException(new TaskCanceledException()).Kind);
        Assert.Equal(ResponseKind.Transport, RemoteErrorClassifier.FromException(new IOException("reset")).Kind);
    }

    [Fact]
    public void Combining_subchecks_never_hides_a_failure()
    {
        Assert.Equal(CaseStatus.Failed, CaseEvaluator.Combine([PassedControl, new(CaseStatus.Inconclusive, "i"), new(CaseStatus.Failed, "f")]).Status);
        Assert.Equal(CaseStatus.Inconclusive, CaseEvaluator.Combine([PassedControl, new(CaseStatus.Inconclusive, "i")]).Status);
        Assert.Equal(CaseStatus.NotTested, CaseEvaluator.Combine([]).Status);
        Assert.Equal(CaseStatus.Passed, CaseEvaluator.Combine([PassedControl, PassedControl]).Status);
    }

    [Fact]
    public void The_deadline_is_the_earlier_of_the_run_limit_and_the_window_end_minus_the_cleanup_reserve()
    {
        var clock = new FakeClock(Synthetic.Now);
        var windowEnd = Synthetic.Now.AddHours(6);
        var budget = new RequestBudget(Small with { MaxRunMinutes = 48 * 60 }, clock, windowEnd);

        Assert.Equal(windowEnd - RequestBudget.CleanupReserve, budget.Deadline);
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(BudgetDenial.RunDurationExceeded, budget.TryReserve(Put()).Denial);
        Assert.NotNull(budget.TryReserve(Put(16), isStopProbe: true).Reservation);
        clock.Advance(RequestBudget.ProbeGrace);
        Assert.Equal(BudgetDenial.RunDurationExceeded, budget.TryReserve(Put(16), isStopProbe: true).Denial);
    }

    [Fact]
    public void A_reinvocation_seeded_from_the_ledger_never_starts_at_zero()
    {
        var prior = new BudgetSnapshot(Small.MaxPutClassRequests - Small.MaxProbeObjects, 0, 0, 0, 0, 0, 0, 0, 8, false);
        var budget = new RequestBudget(Small, new FakeClock(Synthetic.Now), prior: prior);

        Assert.Equal(BudgetDenial.PutClassExhausted, budget.TryReserve(new OperationCost(RequestClass.PutClass, 0, 0, 0, 0, 0)).Denial);
    }

    [Fact]
    public void Exhaustion_is_signalled_so_the_run_can_stop()
    {
        var budget = new RequestBudget(Small, new FakeClock(Synthetic.Now));
        var signals = new List<BudgetDenial>();
        budget.Exhausted += signals.Add;
        while (budget.TryReserve(new OperationCost(RequestClass.GetClass, 0, 0, 0, 0, 0)).Reservation is not null)
        {
        }

        Assert.Equal([BudgetDenial.GetClassExhausted], signals);
        Assert.Equal(BudgetDenial.UnknownRequestClass, budget.TryReserve(new OperationCost(RequestClass.Unknown, 0, 0, 0, 0, 0)).Denial);
        Assert.Single(signals);
    }

    [Theory]
    [InlineData("User: x is not authorized to perform: kms:Decrypt on resource: y because no identity-based policy allows the kms:Decrypt action", DenyDetail.KmsDenied)]
    [InlineData("no identity-based policy allows the s3:GetObject action", DenyDetail.NoIdentityPolicyAllows)]
    public void Kms_denials_are_recognized_before_generic_identity_phrasings(string message, DenyDetail expected) =>
        Assert.Equal(expected, RemoteErrorClassifier.ParseDenyDetail(ErrorCodes.AccessDenied, message));

    [Fact]
    public void Unexpected_provider_documents_are_never_evidence() =>
        Assert.Equal(CaseStatus.Inconclusive, CaseEvaluator.EvaluateNegative(PassedControl, ProviderResponse.Infrastructure(ResponseKind.UnexpectedResponse), SignatureOnly, true).Status);

    [Fact]
    public void Outcomes_carry_the_deciding_status_and_code_even_outside_the_expectation_table()
    {
        var outcome = CaseEvaluator.EvaluateNegative(PassedControl, ProviderResponse.Error(400, ErrorCodes.InvalidArgument), SignatureOnly, true);

        Assert.Equal((CaseStatus.Inconclusive, 400, ErrorCodes.InvalidArgument), (outcome.Status, outcome.HttpStatus, outcome.ErrorCode));
    }
}
