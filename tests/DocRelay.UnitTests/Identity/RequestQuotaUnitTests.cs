using System.Net;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Endpoints;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Domain.Abuse;
using DocRelay.Identity.Infrastructure.Abuse;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.UnitTests.Identity;

/// <summary>I01-T03 shared quota rules, partition key and client partition (ADR-015 Amendment A6; matrix Q6, Q7, Q11, P3, P4).</summary>
public sealed class RequestQuotaUnitTests
{
    /// <summary>
    /// Known-answer vectors computed independently (Python <c>hmac</c>/<c>hashlib</c>, RFC 5869 HKDF with an empty salt)
    /// for the key bytes 0x00…0x1f: they pin the <c>info</c> label and the input layout <c>operation ‖ 0x00 ‖ partition</c>.
    /// </summary>
    [Theory]
    [InlineData("register", "203.0.113.7", "97F085156F350F02347A3E458FBAD520F890F56849238632CA048284636AD8E2")]
    [InlineData("verify_email", "2001:db8:1:2::/64", "AE6F3F9EE6F27B05CF3360C7CAC1863AFF6173E0BBE28E01534449554EB6ED46")]
    [InlineData("resend_verification", "unattributed", "20F9B5A34345F4FECA01DADF7C97AB5368163BED72CAE0E853B506493E6436B3")]
    public void The_partition_hash_matches_the_independent_known_answer(string operation, string partition, string expected)
    {
        var key = Enumerable.Range(0, 32).Select(static i => (byte)i).ToArray();

        Assert.Equal(expected, Convert.ToHexString(QuotaPartitionKey.Hash(key, operation, partition)));
    }

    [Fact]
    public void Operations_have_their_checked_storage_names()
    {
        Assert.Equal("register", QuotaPartitionKey.StorageName(RequestQuotaOperation.Register));
        Assert.Equal("verify_email", QuotaPartitionKey.StorageName(RequestQuotaOperation.VerifyEmail));
        Assert.Equal("resend_verification", QuotaPartitionKey.StorageName(RequestQuotaOperation.ResendVerification));
    }

    [Theory]
    [InlineData(4, 5, true)]
    [InlineData(5, 5, true)]
    [InlineData(6, 5, false)]
    public void A_request_is_allowed_while_the_count_including_itself_is_within_the_limit(int used, int limit, bool allowed) =>
        Assert.Equal(allowed, RequestQuotaPolicy.IsWithinLimit(used, limit));

    [Theory]
    [InlineData(100.2, 900, 101)] // rounded up
    [InlineData(0.001, 900, 1)]   // never below 1
    [InlineData(-5, 900, 1)]      // an ended window still answers 1
    [InlineData(5000, 900, 900)]  // never above the window
    public void Retry_after_is_the_rest_of_the_window_rounded_up_and_clamped(double remainingSeconds, int windowSeconds, int expected)
    {
        var now = DateTimeOffset.UnixEpoch.AddYears(56);

        var retryAfter = RequestQuotaPolicy.RetryAfter(now.AddSeconds(remainingSeconds), now, TimeSpan.FromSeconds(windowSeconds));

        Assert.Equal(TimeSpan.FromSeconds(expected), retryAfter);
    }

    [Theory]
    [InlineData(0, 60, false)]
    [InlineData(1, 60, true)]
    [InlineData(1_000_000, 86_400, true)]
    [InlineData(1_000_001, 60, false)]
    [InlineData(5, 86_401, false)]
    public void Only_supported_limits_are_valid(int permits, int seconds, bool valid) =>
        Assert.Equal(valid, RequestQuotaPolicy.IsValidLimit(permits, TimeSpan.FromSeconds(seconds)));

    /// <summary>One bound, three places: configuration validation, the Domain rule and the table's CHECK (limit + 1).</summary>
    [Fact]
    public void The_bounds_agree_across_configuration_policy_and_the_check_constraint()
    {
        Assert.Equal(ClientRateLimit.MaxPermitLimit, RequestQuotaPolicy.MaxPermitLimit);
        Assert.Equal(TimeSpan.FromSeconds(ClientRateLimit.MaxWindowSeconds), RequestQuotaPolicy.MaxWindow);

        var factory = (IDesignTimeDbContextFactory<IdentityModuleDbContext>)Activator.CreateInstance(
            typeof(QuotaPartitionKey).Assembly.GetType("DocRelay.Identity.Infrastructure.Persistence.IdentityModuleDbContextDesignTimeFactory")!, nonPublic: true)!;
        using var context = factory.CreateDbContext([]);
        var check = context.GetService<IDesignTimeModel>().Model.GetEntityTypes().Single(static e => e.GetTableName() == "request_quotas")
            .GetCheckConstraints().Single(static c => c.Name == "ck_request_quotas_permits_used");
        Assert.Equal($"\"permits_used\" BETWEEN 1 AND {RequestQuotaPolicy.MaxPermitLimit + 1}", check.Sql);
    }

    [Theory]
    [InlineData("0", "60")]
    [InlineData("1000001", "60")]
    [InlineData("5", "0")]
    [InlineData("5", "86401")]
    public void Configured_limits_outside_the_bounds_fail_at_start(string permits, string seconds)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Limits:Register:PermitLimit"] = permits,
            ["Limits:Register:WindowSeconds"] = seconds,
        }).Build();

        Assert.Throws<InvalidOperationException>(() => ClientRateLimit.From(configuration, "Limits:Register", 5, TimeSpan.FromMinutes(15)));
    }

    [Theory]
    [InlineData(RequestQuotaOperation.Register, false, true)]
    [InlineData(RequestQuotaOperation.ResendVerification, false, true)]
    [InlineData(RequestQuotaOperation.VerifyEmail, true, false)]
    public async Task An_operation_that_is_not_ready_never_touches_the_store(RequestQuotaOperation operation, bool canIssue, bool canVerify)
    {
        var store = new RecordingStore();
        var quota = new RequestQuota(new Readiness(canIssue, canVerify), new RefusingTransaction(), store);

        var decision = await quota.ConsumeAsync(operation, "203.0.113.7", 5, TimeSpan.FromMinutes(15), CancellationToken.None);

        Assert.Equal(QuotaOutcome.Unavailable, decision.Outcome);
        Assert.Equal(0, store.Calls);
    }

    [Theory]
    [InlineData("10.9.9.9", "10.9.9.9", "unattributed")]
    [InlineData("10.9.9.9", "::ffff:10.9.9.9", "unattributed")]
    [InlineData("::ffff:10.9.9.9", "10.9.9.9", "unattributed")]
    [InlineData("10.9.9.9", "10.9.9.10", "10.9.9.10")]
    [InlineData(null, "10.9.9.9", "10.9.9.9")]
    [InlineData("10.9.9.9", "2001:db8:1:2::7", "2001:db8:1:2::/64")]
    public void A_request_still_attributed_to_a_configured_proxy_is_unattributed(string? knownProxy, string address, string partition)
    {
        var settings = new Dictionary<string, string?>();
        if (knownProxy is not null)
        {
            settings[ApiPipeline.ForwardedHeadersSection + ":KnownProxies:0"] = knownProxy;
        }

        var services = new ServiceCollection().AddLogging();
        services.AddDocRelayApi(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);

        Assert.Equal(partition, ApiRateLimiting.ClientPartition(context));
    }

    [Fact]
    public void A_request_without_any_address_shares_the_unknown_partition()
    {
        using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();

        Assert.Equal("unknown", ApiRateLimiting.ClientPartition(new DefaultHttpContext { RequestServices = provider }));
    }

    private sealed class Readiness(bool canIssue, bool canVerify) : IVerificationReadiness
    {
        public bool CanIssueVerification => canIssue;

        public bool CanVerify => canVerify;
    }

    private sealed class RefusingTransaction : IControlPlaneTransaction
    {
        public Task<T> ExecuteAsync<T>(ControlPlaneTransactionOptions options, Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No transaction may start for an operation that is not ready.");
    }

    private sealed class RecordingStore : IRequestQuotaStore
    {
        public int Calls { get; private set; }

        public Task<QuotaConsumption> ConsumeAsync(
            RequestQuotaOperation operation, string clientPartition, int permitLimit, TimeSpan window, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new QuotaConsumption(1, DateTimeOffset.UtcNow.Add(window), DateTimeOffset.UtcNow));
        }
    }
}
