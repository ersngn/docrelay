using System.Xml.Linq;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace DocRelay.BuildingBlocks.Endpoints.Security;

/// <summary>
/// The API's persistent Data Protection key ring (I02, ADR-015 Amendment A8.5; owner decision Q5): section
/// <c>Api:DataProtection</c>. One ring for all API replicas (application name <c>DocRelay.Api</c>) protecting the
/// business session cookie, antiforgery tokens and pagination cursors, each under its own purpose; separate from the
/// Identity outbound-email ring. <see cref="KeyDirectory"/> must already exist and be absolute. Key generation is off by
/// default (owner decision, I02 final security decisions, Decision 1): exactly one designated instance per deployment opts
/// in with <see cref="GenerateKeys"/> — also a single local instance — and every other instance never generates a key and
/// is not ready until a usable key exists. Production key storage, encryption at rest, rotation and recovery remain launch
/// gates.
/// </summary>
public sealed class ApiDataProtectionOptions
{
    public const string SectionName = "Api:DataProtection";

    public const string ApplicationName = "DocRelay.Api";

    public string? KeyDirectory { get; set; }

    public bool GenerateKeys { get; set; }
}

/// <summary>
/// Marks a request whose presented session cookie could not be read because the key ring is not usable
/// (<see cref="IApiKeyRingReadiness"/>). Its authentication failed — it is neither authenticated nor treated as a
/// missing session — and an authorization challenge answers 503 <c>SERVICE_UNAVAILABLE</c> instead of 401
/// (<see cref="ProblemAuthorizationResultHandler"/>), like a database fault during validation is never anonymous.
/// </summary>
public static class ApiKeyRingUnavailable
{
    private const string Item = "docrelay:api_key_ring_unavailable";

    public static void Mark(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[Item] = true;
    }

    public static bool IsMarked(HttpContext context) => context?.Items.ContainsKey(Item) == true;
}

/// <summary>Whether the API key ring can be used now (checked per call, never cached).</summary>
public interface IApiKeyRingReadiness
{
    bool IsReady { get; }
}

/// <summary>
/// The framework file-system repository, failing closed: before every read and write the configured directory must exist
/// and be absolute, otherwise it throws — the framework repository would create a missing directory and silently start a
/// new, unshared ring. Checked on every call, so a volume mounted later works without a restart.
/// </summary>
internal sealed class FailClosedKeyRepository(string? directory, ILoggerFactory loggerFactory) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements() => Inner().GetAllElements();

    public void StoreElement(XElement element, string friendlyName) => Inner().StoreElement(element, friendlyName);

    internal static bool IsUsable(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory) && Directory.Exists(directory);

    private FileSystemXmlRepository Inner() => IsUsable(directory)
        ? new FileSystemXmlRepository(new DirectoryInfo(directory!), loggerFactory)
        : throw new InvalidOperationException("The API Data Protection key directory is not configured or does not exist.");
}

/// <remarks>
/// A generating instance is ready when the directory is usable (it creates a key when it needs one). A non-generating
/// instance is ready only when the ring holds a key it can protect with now — not revoked, activated, not expired — so an
/// expired or revoked ring answers the designed 503 instead of failing inside the framework (I02 security review L-2).
/// </remarks>
internal sealed class ApiKeyRingReadiness(ApiDataProtectionOptions options, IKeyManager keys, TimeProvider clock) : IApiKeyRingReadiness
{
    public bool IsReady
    {
        get
        {
            if (!FailClosedKeyRepository.IsUsable(options.KeyDirectory))
            {
                return false;
            }

            if (options.GenerateKeys)
            {
                return true;
            }

            var now = clock.GetUtcNow();
            return keys.GetAllKeys().Any(key => !key.IsRevoked && key.ActivationDate <= now && key.ExpirationDate > now);
        }
    }
}

/// <summary>
/// Binds every antiforgery token to the business session it was issued in (I02, ADR-015 A8.1): the additional data is the
/// session id claim (<see cref="ActorClaims.Session"/>), never the cookie handle; anonymous requests carry an empty value.
/// A token from before sign-in, from another session or from before sign-out therefore fails, even for the same user.
/// </summary>
internal sealed class SessionBoundAntiforgeryData : IAntiforgeryAdditionalDataProvider
{
    public string GetAdditionalData(HttpContext context) => Current(context);

    public bool ValidateAdditionalData(HttpContext context, string additionalData) =>
        string.Equals(additionalData ?? "", Current(context), StringComparison.Ordinal);

    private static string Current(HttpContext context) =>
        context.User.Identity?.IsAuthenticated == true ? context.User.FindFirst(ActorClaims.Session)?.Value ?? "" : "";
}

public static class ApiDataProtection
{
    public static IServiceCollection AddDocRelayApiDataProtection(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.GetSection(ApiDataProtectionOptions.SectionName).Get<ApiDataProtectionOptions>() ?? new ApiDataProtectionOptions();
        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IApiKeyRingReadiness, ApiKeyRingReadiness>();
        services.AddSingleton<IAntiforgeryAdditionalDataProvider, SessionBoundAntiforgeryData>();
        services.AddDataProtection().SetApplicationName(ApiDataProtectionOptions.ApplicationName);
        services.AddOptions<KeyManagementOptions>().Configure<ILoggerFactory>((keys, loggerFactory) =>
        {
            keys.XmlRepository = new FailClosedKeyRepository(options.KeyDirectory, loggerFactory);
            keys.AutoGenerateKeys = options.GenerateKeys;
        });
        return services;
    }
}
