using DocRelay.BuildingBlocks.Endpoints.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocRelay.UnitTests.Http;

/// <summary>
/// API key generation is off by default and needs an explicit opt-in on the designated instance (I02, ADR-015 A8.5 as
/// refined by the owner's final security Decision 1). A non-generating instance never writes a key and is not ready on an
/// empty ring; the designated instance generates exactly one.
/// </summary>
public sealed class ApiDataProtectionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("docrelay-unit-api-keys-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private ServiceProvider Build(string? generateKeys)
    {
        var values = new Dictionary<string, string?> { [$"{ApiDataProtectionOptions.SectionName}:KeyDirectory"] = _directory };
        if (generateKeys is not null)
        {
            values[$"{ApiDataProtectionOptions.SectionName}:GenerateKeys"] = generateKeys;
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDocRelayApiDataProtection(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Key_generation_is_off_unless_configured()
    {
        Assert.False(new ApiDataProtectionOptions().GenerateKeys);
        using var provider = Build(generateKeys: null);
        Assert.False(provider.GetRequiredService<ApiDataProtectionOptions>().GenerateKeys);
        Assert.False(provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.AutoGenerateKeys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void A_non_generating_instance_on_an_empty_ring_is_not_ready_and_writes_no_key(string? generateKeys)
    {
        using var provider = Build(generateKeys);

        Assert.False(provider.GetRequiredService<IApiKeyRingReadiness>().IsReady);
        var protector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("unit");
        Assert.ThrowsAny<Exception>(() => protector.Protect("payload"u8.ToArray()));
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public void The_designated_instance_opts_in_and_generates_one_key_that_a_replica_then_uses()
    {
        byte[] sealedPayload;
        using (var designated = Build("true"))
        {
            Assert.True(designated.GetRequiredService<IOptions<KeyManagementOptions>>().Value.AutoGenerateKeys);
            Assert.True(designated.GetRequiredService<IApiKeyRingReadiness>().IsReady);
            sealedPayload = designated.GetRequiredService<IDataProtectionProvider>().CreateProtector("unit").Protect("payload"u8.ToArray());
        }

        Assert.Single(Directory.EnumerateFiles(_directory, "key-*.xml"));

        using var replica = Build(generateKeys: null);
        Assert.True(replica.GetRequiredService<IApiKeyRingReadiness>().IsReady);
        var protector = replica.GetRequiredService<IDataProtectionProvider>().CreateProtector("unit");
        Assert.Equal("payload"u8.ToArray(), protector.Unprotect(sealedPayload));
        _ = protector.Protect("again"u8.ToArray());
        Assert.Single(Directory.EnumerateFiles(_directory, "key-*.xml"));
    }

    [Fact]
    public void A_missing_directory_is_never_ready_even_with_the_opt_in()
    {
        var missing = Path.Combine(_directory, "absent");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDocRelayApiDataProtection(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{ApiDataProtectionOptions.SectionName}:KeyDirectory"] = missing,
            [$"{ApiDataProtectionOptions.SectionName}:GenerateKeys"] = "true",
        }).Build());
        using var provider = services.BuildServiceProvider();

        Assert.False(provider.GetRequiredService<IApiKeyRingReadiness>().IsReady);
        Assert.ThrowsAny<Exception>(() => provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("unit").Protect([1]));
        Assert.False(Directory.Exists(missing));
    }
}
