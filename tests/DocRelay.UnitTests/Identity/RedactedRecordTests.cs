using System.Reflection;
using System.Runtime.CompilerServices;

namespace DocRelay.UnitTests.Identity;

/// <summary>
/// I01-T03 (design §7, matrix L3): a record's compiler-generated <c>ToString</c> prints every property, so an Identity
/// record that holds text (an email, a token, a password, a payload) must override it with a redacted form. Records whose
/// text is never personal or secret are listed here after review; anything else fails, including new records.
/// </summary>
public sealed class RedactedRecordTests
{
    /// <summary>Reviewed records whose text properties carry no personal or secret value.</summary>
    private static readonly HashSet<string> NonSensitive = new(StringComparer.Ordinal)
    {
        "DocRelay.Identity.Application.Accounts.Consent.ConsentVersions", // the published document versions
        "DocRelay.Identity.Endpoints.AcknowledgedResponse", // the generic acknowledgement text
        "DocRelay.Identity.Endpoints.Sessions.AuthResultResponse", // the constant sign-in state "authenticated"
        // I04: step-up action names, ids and times only (no secret, code, password or address).
        "DocRelay.Identity.Application.Mfa.GrantKey", // session id, action name, resource id
        "DocRelay.Identity.Application.Mfa.StepUpGranted", // action name and expiry
        "DocRelay.Identity.Domain.Mfa.StepUpActionRule", // the closed action table
        "DocRelay.Identity.Endpoints.Sessions.SecondFactorResponse", // the constant "mfa_required" and the challenge id (useless without the cookie)
        "DocRelay.Identity.Endpoints.Sessions.StepUpRequirement", // endpoint metadata: an action name
        "DocRelay.Identity.Endpoints.Sessions.StepUpResponse", // action name and expiry
        "DocRelay.Identity.Infrastructure.Outbound.Delivery.RelayCycleReport", // counts and a readiness check or setting name
    };

    private static readonly Assembly[] Assemblies =
    [
        typeof(DocRelay.Identity.Domain.AssemblyReference).Assembly,
        typeof(DocRelay.Identity.Application.AssemblyReference).Assembly,
        typeof(DocRelay.Identity.Infrastructure.AssemblyReference).Assembly,
        typeof(DocRelay.Identity.Endpoints.AssemblyReference).Assembly,
        typeof(DocRelay.Identity.Contracts.AssemblyReference).Assembly,
    ];

    [Fact]
    public void Every_identity_record_that_holds_text_redacts_its_string_form()
    {
        var offenders = Assemblies.SelectMany(static a => a.GetTypes())
            .Where(static t => t.GetMethod("<Clone>$") is not null // record classes
                || (t.IsValueType && t.GetMethod("PrintMembers", BindingFlags.NonPublic | BindingFlags.Instance) is not null)) // record structs
            .Where(static t => t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Any(static p => p.PropertyType == typeof(string) || p.PropertyType == typeof(string[]) || p.PropertyType == typeof(byte[])))
            .Where(static t => t.GetMethod(nameof(ToString), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)!
                .GetCustomAttribute<CompilerGeneratedAttribute>() is not null)
            .Select(static t => t.FullName!)
            .Where(static n => !NonSensitive.Contains(n))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "records printing their text: " + string.Join(", ", offenders));
    }
}
