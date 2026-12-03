using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Infrastructure;
using DocRelay.Identity.Infrastructure.Accounts;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DocRelay.UnitTests.Identity;

/// <summary>
/// ADR-015 Amendment A4 (D8 refinement): the activation's password policy is exactly the framework's. The oracle is the
/// framework itself: <c>UserManager.ValidatePasswordAsync</c> (the validation step of <c>AddPasswordAsync</c>) with the
/// module's own configured validators, and the framework hasher's verification of the produced hash. Nothing here opens a
/// database connection.
/// </summary>
public sealed class PasswordCredentialsEquivalenceTests
{
    private static readonly AccountSnapshot Account = new(Guid.CreateVersion7(), "owner@example.test", false, "en", "stamp");

    public static TheoryData<string> Passwords => new()
    {
        "",
        "short",
        "elevenchars",                                   // 11: below the committed minimum
        "twelve chars",                                  // 12: the minimum
        new string('x', 128),
        new string('x', 129),                            // the request validator caps 128; the framework has no maximum
        "ğüşıöçĞÜŞİÖÇ",                                  // non-ASCII, 12 UTF-16 units
        "            ",                                  // whitespace only
        "aaaaaaaaaaaa",                                  // one unique character
    };

    [Theory]
    [MemberData(nameof(Passwords))]
    public async Task The_module_policy_accepts_and_rejects_exactly_what_the_framework_does(string password)
    {
        await using var services = Module();
        await using var scope = services.CreateAsyncScope();
        var framework = Oracle(scope.ServiceProvider);
        var credentials = scope.ServiceProvider.GetRequiredService<IPasswordCredentials>();

        var expected = await framework.ValidateAsync(password);
        var actual = await credentials.HashAsync(Account, password, TestContext.Current.CancellationToken);

        Assert.Equal(expected.Succeeded, actual.IsSuccess);
        if (actual.IsSuccess)
        {
            Assert.Equal(PasswordVerificationResult.Success,
                framework.PasswordHasher.VerifyHashedPassword(new DocRelayUser(), actual.Value.Value, password));
            Assert.Equal("PasswordHash { redacted }", actual.Value.ToString());
        }
        else
        {
            // The mapping in force before A4 for framework password codes: TOO_SHORT for the length rule, otherwise INVALID.
            var mapped = expected.Errors
                .Select(static e => new FieldError("password", e.Code == nameof(IdentityErrorDescriber.PasswordTooShort) ? FieldErrorCodes.TooShort : FieldErrorCodes.Invalid))
                .Distinct();
            Assert.Equal(mapped, actual.Error.FieldErrors);
        }
    }

    /// <summary>The committed policy as literals (independent of the module's options): 12 characters minimum, no composition rules.</summary>
    [Theory]
    [InlineData("elevenchars", FieldErrorCodes.TooShort)]
    [InlineData("twelve chars", null)]
    [InlineData("alllowercaseletters", null)]
    [InlineData("123456789012", null)]
    public async Task The_configured_policy_is_the_committed_contract(string password, string? expectedCode)
    {
        await using var services = Module();
        await using var scope = services.CreateAsyncScope();
        var actual = await scope.ServiceProvider.GetRequiredService<IPasswordCredentials>().HashAsync(Account, password, TestContext.Current.CancellationToken);

        if (expectedCode is null)
        {
            Assert.True(actual.IsSuccess);
        }
        else
        {
            Assert.Equal([new FieldError("password", expectedCode)], actual.Error.FieldErrors);
        }
    }

    public static TheoryData<string, string?> CustomValidators => new()
    {
        { "PasswordRejectedByPolicy", FieldErrorCodes.Invalid },  // as before (pinned by AccountActivationTests)
        { "CompanyBlocklist", FieldErrorCodes.Invalid },          // A4: identified by source, not by code prefix
        { "", null },                                             // a failure without any error: no field error (VerifyEmail maps it)
    };

    [Theory]
    [MemberData(nameof(CustomValidators))]
    public async Task Every_configured_validator_runs_and_any_failure_rejects(string code, string? expectedPasswordCode)
    {
        await using var services = Module(s => s.AddScoped<IPasswordValidator<DocRelayUser>>(_ => new Failing(code)));
        await using var scope = services.CreateAsyncScope();
        var framework = Oracle(scope.ServiceProvider);

        var expected = await framework.ValidateAsync("a valid long password");
        var actual = await scope.ServiceProvider.GetRequiredService<IPasswordCredentials>()
            .HashAsync(Account, "a valid long password", TestContext.Current.CancellationToken);

        Assert.False(expected.Succeeded);
        Assert.False(actual.IsSuccess);
        Assert.Equal(Error.Validation(expectedPasswordCode is null ? [] : [new FieldError("password", expectedPasswordCode)]),
            actual.Error, ErrorComparer.Instance);
    }

    private static ServiceProvider Module(Action<IServiceCollection>? configure = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = "Host=never-opened.invalid;Username=docrelay_control",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        new IdentityModule().AddServices(services, configuration);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static OracleManager Oracle(IServiceProvider services) => new(
        services.GetRequiredService<IUserStore<DocRelayUser>>(),
        services.GetRequiredService<IOptions<IdentityOptions>>(),
        services.GetRequiredService<IPasswordHasher<DocRelayUser>>(),
        services.GetServices<IUserValidator<DocRelayUser>>(),
        services.GetServices<IPasswordValidator<DocRelayUser>>(),
        services.GetRequiredService<ILookupNormalizer>(),
        services.GetRequiredService<IdentityErrorDescriber>(),
        services,
        NullLogger<UserManager<DocRelayUser>>.Instance);

    /// <summary>The framework's own password validation step (protected in <see cref="UserManager{TUser}"/>).</summary>
    private sealed class OracleManager(
        IUserStore<DocRelayUser> store, IOptions<IdentityOptions> options, IPasswordHasher<DocRelayUser> hasher,
        IEnumerable<IUserValidator<DocRelayUser>> userValidators, IEnumerable<IPasswordValidator<DocRelayUser>> passwordValidators,
        ILookupNormalizer normalizer, IdentityErrorDescriber errors, IServiceProvider services, ILogger<UserManager<DocRelayUser>> logger)
        : UserManager<DocRelayUser>(store, options, hasher, userValidators, passwordValidators, normalizer, errors, services, logger)
    {
        public Task<IdentityResult> ValidateAsync(string password) =>
            ValidatePasswordAsync(new DocRelayUser { Id = Account.Id, UserName = Account.Email, Email = Account.Email }, password);
    }

    private sealed class Failing(string code) : IPasswordValidator<DocRelayUser>
    {
        public Task<IdentityResult> ValidateAsync(UserManager<DocRelayUser> manager, DocRelayUser user, string? password) =>
            Task.FromResult(code.Length == 0 ? IdentityResult.Failed() : IdentityResult.Failed(new IdentityError { Code = code, Description = "synthetic" }));
    }

    private sealed class ErrorComparer : IEqualityComparer<Error>
    {
        public static ErrorComparer Instance { get; } = new();

        public bool Equals(Error? x, Error? y) =>
            x is not null && y is not null && x.Code == y.Code && x.FieldErrors.SequenceEqual(y.FieldErrors);

        public int GetHashCode(Error obj) => obj.Code.GetHashCode(StringComparison.Ordinal);
    }
}
