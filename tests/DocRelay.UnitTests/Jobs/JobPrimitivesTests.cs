using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace DocRelay.UnitTests.Jobs;

public sealed class JobPrimitivesTests
{
    [Theory]
    [InlineData(1, 0.0, 0)]
    [InlineData(1, 1.0, 2000)]
    [InlineData(2, 1.0, 4000)]
    [InlineData(5, 1.0, 32000)]
    [InlineData(20, 1.0, 900000)] // capped at 15 minutes
    [InlineData(20, 0.5, 450000)]
    public void Backoff_is_full_jitter_exponential_with_a_cap(int attempt, double random, double expectedMs)
    {
        Assert.Equal(expectedMs, new RetryBackoffOptions().Delay(attempt, random).TotalMilliseconds);
    }

    [Theory]
    [InlineData("/api/v1/workspaces/0193f000-0000-7000-8000-0000000000a1/exports/0193f000-0000-7000-8000-0000000000e1", true)]
    [InlineData("/api/v1/platform/jobs/{jobId}", false)]
    [InlineData("/api/v1/x?y=1", false)]
    [InlineData("https://evil.example/api/v1/x", false)]
    [InlineData("/api/v1//x", false)]
    [InlineData("/api/v1/../x", false)]
    [InlineData("/other/x", false)]
    public void Job_receipt_accepts_only_concrete_api_resource_urls(string url, bool valid)
    {
        var create = () => new JobReceipt(Guid.CreateVersion7(), JobStatus.Queued, url);
        if (valid)
        {
            Assert.Equal(url, create().StatusUrl);
        }
        else
        {
            Assert.Throws<ArgumentException>(create);
        }
    }

    [Theory]
    [InlineData(JobStatus.Succeeded)]
    [InlineData(JobStatus.Dead)]
    [InlineData(JobStatus.Failed)]
    public void Job_receipt_reports_only_queued_or_running(JobStatus status)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new JobReceipt(Guid.CreateVersion7(), status, "/api/v1/x/1"));
    }

    [Fact]
    public void Accepted_result_is_202_with_location_equal_to_the_status_url()
    {
        var receipt = new JobReceipt(Guid.CreateVersion7(), JobStatus.Running, "/api/v1/workspaces/w/exports/e");

        var result = Assert.IsType<Accepted<JobAccepted.JobReceiptDocument>>(JobAccepted.Result(receipt));

        Assert.Equal(StatusCodes.Status202Accepted, result.StatusCode);
        Assert.Equal(receipt.StatusUrl, result.Location);
        Assert.Equal(new JobAccepted.JobReceiptDocument(receipt.Id, "running", receipt.StatusUrl), result.Value);
    }

    [Fact]
    public void Http_claims_can_never_produce_the_system_audience()
    {
        Assert.Equal(ActorAudience.None, ActorClaims.ParseAudience("system"));
        Assert.Equal(ActorAudience.None, ActorClaims.ParseAudience("System"));
    }

    [Fact]
    public void Error_codes_are_redacted_and_stable()
    {
        Assert.All(JobErrorCodes.All, code => Assert.Matches("^[a-z_]{1,80}$", code));
    }
}
