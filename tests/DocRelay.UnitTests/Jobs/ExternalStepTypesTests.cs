using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.UnitTests.Jobs;

/// <summary>The external step's value types (ADR-016 Amendment A2): fail-safe defaults, stable codes and safe text forms.</summary>
public sealed class ExternalStepTypesTests
{
    private const string Secret = "sentinel-31aa@example.test";

    private sealed class Input(string content) : ExternalStepInput
    {
        public string Content { get; } = content;
    }

    /// <summary>Owner clarification of the N01 approval: provider execution inputs have a safe textual representation, also inside
    /// the records that carry them.</summary>
    [Fact]
    public void An_input_never_prints_its_content_alone_or_inside_the_types_that_carry_it()
    {
        var input = new Input(Secret);
        Assert.Equal(Secret, input.Content);

        foreach (var text in new[]
                 {
                     input.ToString(), $"{input}", ExternalStepPreparation.Proceed(input).ToString()!,
                     new PrepareExternalStepOutcome(PrepareExternalStepStatus.Ready, JobStatus.Running, Input: input).ToString(),
                 })
        {
            Assert.DoesNotContain(Secret, text, StringComparison.OrdinalIgnoreCase);
        }

        // No derived type can print it: the text form is sealed, and a record cannot derive from a class that is not a record.
        Assert.True(typeof(ExternalStepInput).GetMethod(nameof(ToString), Type.EmptyTypes)!.IsFinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("550 5.1.1 user@example.test")]
    [InlineData("Smtp")]
    [InlineData("smtp_4xx\n")]
    public void A_result_code_cannot_carry_provider_text(string code)
    {
        Assert.Throws<ArgumentException>(() => ExternalStepResult.NotAccepted(code));
        Assert.Throws<ArgumentException>(() => ExternalStepResult.Refused(code));
        Assert.Throws<ArgumentException>(() => ExternalStepResult.NotAccepted(new string('a', 81)));
    }

    [Fact]
    public void Only_a_confirmed_answer_counts_as_one_and_unknown_is_the_default_kind()
    {
        Assert.Equal(ExternalStepResultKind.Unknown, default);
        Assert.True(ExternalStepResult.Accepted.ProviderAnswered);
        Assert.False(ExternalStepResult.Unknown.ProviderAnswered);
        Assert.False(ExternalStepResult.NotAccepted("connection_failed").ProviderAnswered);
        Assert.Equal((JobErrorCodes.ProviderRefused, JobErrorCodes.Expired),
            (ExternalStepResult.Refused("message_rejected").JobErrorCode, ExternalStepResult.Refused("expired", JobErrorCodes.Expired).JobErrorCode));
        Assert.Throws<ArgumentException>(static () => ExternalStepResult.Refused("message_rejected", "not_a_job_code"));
    }

    [Theory]
    [InlineData("send")]
    [InlineData("Probe.send")]
    [InlineData("probe.")]
    [InlineData("probe.send:1")]
    public void A_job_type_name_has_a_module_prefix_and_no_key_separator(string name) =>
        Assert.Throws<ArgumentException>(() => new ModuleJobType(name, JobLane.Default, ExternalOutcomePolicy.None));

    [Fact]
    public void An_external_step_needs_its_own_lane_and_a_time_limit()
    {
        Assert.Throws<ArgumentException>(static () => new ModuleJobType("probe.send", JobLane.Default, ExternalOutcomePolicy.DeadLetterOnAmbiguous, executionBudget: TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentException>(static () => new ModuleJobType("probe.send", JobLane.Email, ExternalOutcomePolicy.DeadLetterOnAmbiguous));
        Assert.Throws<ArgumentException>(static () => new ModuleJobType("probe.note", JobLane.Default, ExternalOutcomePolicy.None, executionBudget: TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(static () => new ModuleJobType("probe.note", JobLane.Default, ExternalOutcomePolicy.None, maxAttempts: 21));
        Assert.Throws<ArgumentException>(static () => new ModuleJobType("probe.note", JobLane.Default, ExternalOutcomePolicy.None, retryBase: TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Lanes_have_one_stored_form_each()
    {
        Assert.All(Enum.GetValues<JobLane>(), static lane => Assert.Equal(lane, JobLanes.FromWire(JobLanes.ToWire(lane))));
        Assert.Throws<InvalidOperationException>(static () => JobLanes.FromWire("bulk"));
    }
}
