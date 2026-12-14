using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Templates.Application.Templates;

namespace DocRelay.UnitTests.Templates;

/// <summary>VBM rule 4 growth outcomes (design §21.4; I-11, code review Minor 4).</summary>
public sealed class TemplateVersionLoaderTests
{
    private static TemplateVersionLoader Loader() => new(null!, null!, null!, new TemplateAdmissionOptions());

    [Theory]
    [InlineData(AdmissionOutcome.Granted, null)]
    [InlineData(AdmissionOutcome.RejectedOwnCap, ErrorCodes.RateLimited)]
    [InlineData(AdmissionOutcome.Insufficient, ErrorCodes.ServiceUnavailable)]
    public void Growth_outcomes_map_to_429_and_503(AdmissionOutcome outcome, string? code)
    {
        Assert.Equal(code, Loader().Cover(new FakeReservation(() => outcome), 10L << 20)?.Code);
    }

    [Fact]
    public void I_11_a_gate_that_throws_inside_TryGrow_is_a_failed_growth_503()
    {
        var error = Loader().Cover(new FakeReservation(static () => throw new ObjectDisposedException("reservation")), 10L << 20);
        Assert.Equal(ErrorCodes.ServiceUnavailable, error?.Code);
    }

    private sealed class FakeReservation(Func<AdmissionOutcome> grow) : IAdmissionReservation
    {
        public long Bytes => 1;

        public AccountingKey Key => AccountingKey.Unattributed;

        public AdmissionOutcome TryGrow(long additionalBytes) => grow();

        public void Dispose()
        {
        }
    }
}
