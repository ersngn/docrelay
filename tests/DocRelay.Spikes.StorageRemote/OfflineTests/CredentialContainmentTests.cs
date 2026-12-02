using System.Reflection;
using System.Reflection.Emit;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Execution;
using DocRelay.Spikes.StorageRemote.Results;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>
/// Final credential containment (evidence: docs/evidence/D01-REMOTE-TEST-HARNESS.md §16).
/// <para>The recorded incident: a mutated credential guard let an offline test run the production profile resolver,
/// which opened the workstation's default AWS profile files. These tests therefore NEVER invoke a credential delegate
/// whose containment has not been proven first. Containment is checked STRUCTURALLY, by reading the compiled IL of
/// the harness assembly through reflection, so a broken guard fails a test instead of reaching a real profile
/// store.</para>
/// </summary>
public sealed class CredentialContainmentTests
{
    private static readonly Assembly Harness = typeof(AdapterEnvironment).Assembly;

    /// <summary>SDK sources that read the default shared profile files, the SSO cache or ambient credentials.</summary>
    private static readonly string[] AmbientCredentialSources =
    [
        "Amazon.Runtime.CredentialManagement.CredentialProfileStoreChain",
        "Amazon.Runtime.CredentialManagement.NetSDKCredentialsFile",
        "Amazon.Runtime.FallbackCredentialsFactory",
        "Amazon.Runtime.Credentials.DefaultAWSCredentialsIdentityResolver",
        "Amazon.Runtime.EnvironmentVariablesAWSCredentials",
        "Amazon.Runtime.InstanceProfileAWSCredentials",
        "Amazon.Runtime.ECSTaskCredentials",
        "Amazon.Runtime.StoredProfileAWSCredentials",
        "Amazon.Runtime.AssumeRoleWithWebIdentityCredentials",
        "Amazon.Runtime.ProcessAWSCredentials",
    ];

    [Fact]
    public void The_production_credential_delegate_is_an_unconditional_blocked_result()
    {
        Assert.Equal([], ProductionDelegateViolations());
    }

    [Fact]
    public void No_harness_code_can_open_default_or_ambient_aws_credential_sources()
    {
        var violations = new List<string>();
        foreach (var (method, op, member) in AllReferences())
        {
            if (member is null)
            {
                violations.Add($"{Name(method)}: unresolvable {op.Name} operand (cannot be proven contained)");
            }
            else if (member is ConstructorInfo { DeclaringType: var t } ctor && t == typeof(SharedCredentialsFile) && ctor.GetParameters().Length == 0)
            {
                violations.Add($"{Name(method)}: opens the DEFAULT shared credentials file");
            }
            else if (member.DeclaringType?.FullName is { } type && AmbientCredentialSources.Contains(type, StringComparer.Ordinal))
            {
                violations.Add($"{Name(method)}: uses {type}");
            }
        }

        var locations = Harness.GetTypes().Where(t => typeof(IProfileStoreLocation).IsAssignableFrom(t) && t is { IsInterface: false }).Select(t => t.Name);
        Assert.Equal([], violations);
        Assert.Equal([nameof(SyntheticProfileStoreLocation)], locations);
    }

    [Fact]
    public void Every_aws_service_client_is_constructed_with_explicit_required_credentials()
    {
        // A null AWSCredentials makes an SDK client fall back to the default credential chain (environment,
        // profile files, instance metadata). Every client gets explicit credentials through ExplicitCredentials.
        var require = typeof(ExplicitCredentials).GetMethod(nameof(ExplicitCredentials.Require));
        var violations = new List<string>();
        var clientConstructions = 0;
        foreach (var group in AllReferences().GroupBy(r => r.Method))
        {
            var refs = group.ToList();
            foreach (var (_, op, member) in refs)
            {
                if (op != OpCodes.Newobj || member is not ConstructorInfo { DeclaringType: { } client } ctor || !typeof(AmazonServiceClient).IsAssignableFrom(client))
                {
                    continue;
                }

                clientConstructions++;
                if (ctor.GetParameters() is not [{ ParameterType: var first }, ..] || first != typeof(AWSCredentials))
                {
                    violations.Add($"{Name(group.Key)}: {client.Name} built without an explicit AWSCredentials argument");
                }

                if (!refs.Any(r => Equals(r.Member, require)))
                {
                    violations.Add($"{Name(group.Key)}: {client.Name} built without ExplicitCredentials.Require");
                }
            }
        }

        Assert.True(clientConstructions >= 8, $"only {clientConstructions} client constructions found; the scan is not seeing the adapters");
        Assert.Equal([], violations);
    }

    [Fact]
    public void Explicit_credentials_are_required_and_passed_through_unchanged()
    {
        var synthetic = new BasicAWSCredentials("SYNTHETICKEYID", "synthetic-secret");

        Assert.Same(synthetic, ExplicitCredentials.Require(synthetic));
        Assert.Throws<InvalidOperationException>(() => ExplicitCredentials.Require(null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/credentials")]
    [InlineData("~/.aws/credentials")]
    [InlineData("HOME")]
    public void A_synthetic_profile_location_outside_the_temporary_directory_is_refused_before_anything_is_opened(string? path)
    {
        // Only a path string is built; nothing is opened, read or listed.
        var candidate = path == "HOME" ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aws", "credentials") : path;

        Assert.ThrowsAny<ArgumentException>(() => new SyntheticProfileStoreLocation(candidate!));
    }

    [Fact]
    public async Task With_the_credential_control_flag_removed_production_still_resolves_nothing_and_X01_blocks()
    {
        // TRIPWIRE FIRST: the production delegate is invoked below only if it is structurally proven to be the
        // blocked result. If a mutation reintroduced a resolver, this test fails HERE, before any invocation.
        var violations = ProductionDelegateViolations();
        if (violations.Count > 0)
        {
            Assert.Fail("production credential delegate not contained; not invoking it: " + string.Join("; ", violations));
        }

        var (env, files) = Synthetic.OptIn();
        var aws = new SyntheticControlPlane { Now = Synthetic.Now };
        var flagRemoved = AdapterEnvironment.Production with { Transport = aws.Transport, OperatorCredentialsControlled = true };

        var report = await RemoteHarness.RunPhase1Async(env, files, new FakeClock(Synthetic.Now), new StringWriter(), "abcdef0", new InMemoryRunStore(),
            TestContext.Current.CancellationToken, null, flagRemoved, statusOverride: null);

        var x01 = report.Preflight!.Gates.Single(g => g.Id == "X-01");
        Assert.Equal(GateResult.Blocked, x01.Result);
        Assert.Contains("production operator credential resolution is disabled", x01.Reason, StringComparison.Ordinal);
        Assert.Empty(aws.Requests);
    }

    /// <summary>The production delegate may only build the blocked <see cref="OperatorCredentialResult"/>: no
    /// captured state, no resolver, no profile location, no SDK type.</summary>
    private static List<string> ProductionDelegateViolations()
    {
        var credentials = AdapterEnvironment.Production.OperatorCredentials; // read only; never invoked here
        var violations = new List<string>();
        if (credentials.Target is not null)
        {
            violations.Add($"captures state ({credentials.Target.GetType().Name})");
        }

        foreach (var (op, member) in IlReferences.Of(credentials.Method))
        {
            if (member is not ConstructorInfo { DeclaringType: var t } || t != typeof(OperatorCredentialResult))
            {
                violations.Add($"{op.Name} {member?.DeclaringType?.Name}.{member?.Name}");
            }
        }

        return violations;
    }

    private static IEnumerable<(MethodBase Method, OpCode Op, MemberInfo? Member)> AllReferences()
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var type in Harness.GetTypes())
        {
            foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
            {
                foreach (var (op, member) in IlReferences.Of(method))
                {
                    yield return (method, op, member);
                }
            }
        }
    }

    private static string Name(MethodBase method) => $"{method.DeclaringType?.FullName}.{method.Name}";
}

/// <summary>Reads the member operands (method, field, type tokens) of a method body's IL, with reflection only.</summary>
internal static class IlReferences
{
    private static readonly Dictionary<ushort, OpCode> ByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => unchecked((ushort)o.Value));

    public static IEnumerable<(OpCode Op, MemberInfo? Member)> Of(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
        {
            yield break;
        }

        var typeArguments = method.DeclaringType is { IsGenericType: true } d ? d.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        for (var i = 0; i < il.Length;)
        {
            var op = il[i] == 0xFE ? ByValue[(ushort)(0xFE00 | il[i + 1])] : ByValue[il[i]];
            i += op.Size;
            var operand = op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, i)),
                _ => 4,
            };
            if (op.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok)
            {
                MemberInfo? member;
                try
                {
                    member = method.Module.ResolveMember(BitConverter.ToInt32(il, i), typeArguments, methodArguments);
                }
                catch (Exception e) when (e is ArgumentException or BadImageFormatException or TypeLoadException or MissingMemberException)
                {
                    member = null;
                }

                yield return (op, member);
            }

            i += operand;
        }
    }
}
