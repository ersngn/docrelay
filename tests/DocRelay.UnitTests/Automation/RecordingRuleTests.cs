using DocRelay.Automation.Domain.Notifications;

namespace DocRelay.UnitTests.Automation;

/// <summary>
/// The recording rule (N01 design §4.5; matrix T2, T3, T6, T19, T36, T38): one pure decision for every path that records. The database tests run the same rule with the
/// real jobs; here every combination of state and recording is checked.
/// </summary>
public sealed class RecordingRuleTests
{
    private static readonly DeliveryResult Deferred = DeliveryResult.NotAccepted("smtp_4xx");
    private static readonly DeliveryResult Bounce = DeliveryResult.Refused(DeliveryCodes.RecipientRejected);
    private static readonly DeliveryResult Rejected = DeliveryResult.Refused("message_rejected");

    private static DeliveryState Open(int? attempt, string? lastCode = null) => new(attempt is null ? DeliveryStatus.Queued : DeliveryStatus.Sending, lastCode, attempt);

    private static string Text(RecordingDecision d) =>
        $"{d.Effective.Kind}/{d.Effective.Code ?? "-"} -> {d.Status?.ToString() ?? "unchanged"}/{d.Code ?? "-"}{(d.Attempt is { } a ? $" [{a.AttemptNo}:{a.Status}/{a.Code ?? "-"}]" : "")}";

    public static TheoryData<string, bool, string> OwnMarker => new()
    {
        { "accepted", false, "Accepted/- -> Sent/- [3:Sent/-]" },
        { "accepted", true, "Accepted/- -> Sent/- [3:Sent/-]" },
        { "deferred", false, "NotAccepted/smtp_4xx -> Queued/smtp_4xx [3:Failed/smtp_4xx]" },
        { "deferred", true, "NotAccepted/smtp_4xx -> Failed/smtp_4xx [3:Failed/smtp_4xx]" },
        { "bounce", false, "Refused/recipient_rejected -> Bounced/recipient_rejected [3:Bounced/recipient_rejected]" },
        { "rejected", false, "Refused/message_rejected -> Failed/message_rejected [3:Failed/message_rejected]" },
        { "unknown", false, "Unknown/outcome_unknown -> Failed/outcome_unknown [3:Failed/outcome_unknown]" },
    };

    private static DeliveryResult ResultOf(string name) => name switch
    {
        "accepted" => DeliveryResult.Accepted,
        "deferred" => Deferred,
        "bounce" => Bounce,
        "rejected" => Rejected,
        _ => DeliveryResult.Unknown,
    };

    /// <summary>Rule 1: a result of attempt N closes the marker of N (design §4.5, results table).</summary>
    [Theory]
    [MemberData(nameof(OwnMarker))]
    public void A_result_closes_its_own_marker(string result, bool last, string expected) =>
        Assert.Equal(expected, Text(RecordingRule.Decide(Open(3, "smtp_4xx"), new DeliveryRecording.Attempted(3, ResultOf(result), last))));

    /// <summary>An attempt that ended before a marker leaves no attempt row.</summary>
    [Fact]
    public void A_result_without_a_marker_changes_the_notification_only()
    {
        Assert.Equal("NotAccepted/key_unavailable -> Queued/key_unavailable",
            Text(RecordingRule.Decide(Open(null), new DeliveryRecording.Attempted(1, DeliveryResult.NotAccepted(DeliveryCodes.KeyUnavailable), false))));
        Assert.Equal("Refused/payload_invalid -> Failed/payload_invalid",
            Text(RecordingRule.Decide(Open(null), new DeliveryRecording.Attempted(1, DeliveryResult.Refused(DeliveryCodes.PayloadInvalid), false))));
    }

    /// <summary>Rule 2 (T2, F19): with another attempt's marker open the outcome is unknown, whatever this attempt says, and that marker is the one closed.</summary>
    [Theory]
    [InlineData("accepted")]
    [InlineData("deferred")]
    [InlineData("bounce")]
    [InlineData("rejected")]
    [InlineData("unknown")]
    public void Another_attempts_open_marker_makes_the_outcome_unknown(string result)
    {
        foreach (var open in new[] { 2, 4 })
        {
            Assert.Equal($"Unknown/outcome_unknown -> Failed/outcome_unknown [{open}:Failed/outcome_unknown]",
                Text(RecordingRule.Decide(Open(open), new DeliveryRecording.Attempted(3, ResultOf(result), false))));
        }
    }

    /// <summary>Rule 3 (T3, T6, T32): an end without a result closes an open marker as unknown, or stores a reason.</summary>
    [Fact]
    public void An_end_without_a_result_is_unknown_with_a_marker_and_has_a_reason_without_one()
    {
        var exhausted = new DeliveryRecording.Finalized("attempts_exhausted");
        Assert.Equal("Unknown/outcome_unknown -> Failed/outcome_unknown [7:Failed/outcome_unknown]", Text(RecordingRule.Decide(Open(7, "smtp_4xx"), exhausted)));
        Assert.Equal("NotAccepted/smtp_4xx -> Failed/smtp_4xx", Text(RecordingRule.Decide(Open(null, "smtp_4xx"), exhausted)));
        Assert.Equal("NotAccepted/attempts_exhausted -> Failed/attempts_exhausted", Text(RecordingRule.Decide(Open(null), exhausted)));

        var expired = new DeliveryRecording.Expired();
        Assert.Equal("Unknown/outcome_unknown -> Failed/outcome_unknown [2:Failed/outcome_unknown]", Text(RecordingRule.Decide(Open(2), expired)));
        Assert.Equal("NotAccepted/expired -> Failed/expired", Text(RecordingRule.Decide(Open(null, "smtp_4xx"), expired)));
    }

    /// <summary>Rule 4 (T38, F23): a final notification is never changed, and its stored reason is the effective result.</summary>
    [Theory]
    [InlineData(DeliveryStatus.Sent, null, "Accepted/-")]
    [InlineData(DeliveryStatus.Delivered, null, "Accepted/-")]
    [InlineData(DeliveryStatus.Bounced, "recipient_rejected", "Refused/recipient_rejected")]
    [InlineData(DeliveryStatus.Failed, "expired", "Refused/expired")]
    [InlineData(DeliveryStatus.Failed, "outcome_unknown", "Unknown/outcome_unknown")]
    [InlineData(DeliveryStatus.Cancelled, null, "Refused/cancelled")]
    [InlineData(DeliveryStatus.Suppressed, null, "Refused/suppressed")]
    public void A_final_notification_is_never_changed(DeliveryStatus status, string? code, string effective)
    {
        foreach (var recording in new DeliveryRecording[]
                 {
                     new DeliveryRecording.Attempted(1, DeliveryResult.Accepted, false), new DeliveryRecording.Attempted(1, Deferred, true),
                     new DeliveryRecording.Finalized("attempts_exhausted"), new DeliveryRecording.Expired(),
                 })
        {
            Assert.Equal($"{effective} -> unchanged/-", Text(RecordingRule.Decide(new DeliveryState(status, code, null), recording)));
        }
    }

    /// <summary>INV-1 over every combination: a notification goes back to the queue only after a definite "not accepted" of the attempt itself, with no marker left open.</summary>
    [Fact]
    public void Only_a_definite_failure_of_the_attempt_itself_goes_back_to_the_queue()
    {
        var results = new[] { DeliveryResult.Accepted, DeliveryResult.Unknown, Deferred, Bounce, Rejected };
        var checkedCases = 0;
        foreach (var open in new int?[] { null, 1, 2, 3 })
        {
            foreach (var recording in results.SelectMany(r => new DeliveryRecording[] { new DeliveryRecording.Attempted(2, r, false), new DeliveryRecording.Attempted(2, r, true) })
                         .Append(new DeliveryRecording.Finalized("scope_mismatch")).Append(new DeliveryRecording.Expired()))
            {
                var decision = RecordingRule.Decide(Open(open), recording);
                checkedCases++;
                Assert.Equal(open, decision.Attempt?.AttemptNo); // an open marker is always closed, and no other is named
                if (decision.Status == DeliveryStatus.Queued)
                {
                    Assert.True(recording is DeliveryRecording.Attempted { Result.Kind: DeliveryResultKind.NotAccepted, IsLastAttempt: false } && open is null or 2);
                }
                else
                {
                    Assert.True(DeliveryStatuses.IsFinal(decision.Status!.Value));
                }

                Assert.True(decision.Status == DeliveryStatus.Sent ? decision.Code is null : decision.Code is not null); // the database's CHECKs
            }
        }

        Assert.Equal(48, checkedCases);
    }

    [Fact]
    public void A_stored_result_exists_only_for_a_final_notification_and_every_status_keeps_its_wire_form()
    {
        Assert.Throws<ArgumentException>(() => RecordingRule.StoredResult(Open(1, "outcome_unknown")));
        Assert.All(Enum.GetValues<DeliveryStatus>(), static s => Assert.Equal(s, DeliveryStatuses.FromWire(DeliveryStatuses.ToWire(s))));
        Assert.Equal(["queued", "sending"], Enum.GetValues<DeliveryStatus>().Where(static s => !DeliveryStatuses.IsFinal(s)).Select(DeliveryStatuses.ToWire));
        Assert.Throws<InvalidOperationException>(() => DeliveryStatuses.FromWire("Sent"));
    }
}
