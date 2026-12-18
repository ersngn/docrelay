using System.Reflection;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// T02 guardrails read from compiled IL: VBM-10 (design §22.14: every mutation of measured content bumps the version counter)
/// and ADR-021 decision 2 (every deferred-fingerprint command has exactly one filling validator, registered).
/// Independent code review M-3 (2026-12-14).
/// </summary>
public sealed class TemplateArchitectureTests
{
    private const string Store = "DocRelay.Templates.Infrastructure.Persistence.TemplateStore";
    private const string Context = "DocRelay.Templates.Infrastructure.Persistence.TemplatesDbContext";

    private static readonly List<Assembly> Assemblies = IlCalls.DocRelayAssemblies();

    private static readonly List<IlCalls.CallSite> Calls = Assemblies.SelectMany(IlCalls.CallSites).ToList();

    private static IEnumerable<IlCalls.CallSite> Of(string owner) => Calls.Where(c => c.Owner == owner);

    private static bool Uses(string owner, string calleeType, string calleeName) =>
        Of(owner).Any(c => c.Callee.DeclaringType?.FullName == calleeType && c.Callee.Name == calleeName);

    /// <summary>
    /// VBM-10: <c>template_fields</c> has no UPDATE grant (GRT-1), so field rows change only by INSERT and DELETE, and only
    /// through the Templates context's <c>Fields</c> set. The write sites are exactly the two store members below: one inserts
    /// the rows of a new version (a new id, so a new counter), the other replaces a draft's rows and bumps the counter in the
    /// same unit of work. No raw SQL statement writes <c>template_fields</c>.
    /// </summary>
    [Fact]
    public void VBM_10_every_template_fields_write_site_is_a_new_version_or_bumps_the_counter()
    {
        Assert.Empty(IlCalls.Unresolved);
        var owners = Calls.Where(static c => c.Callee.DeclaringType?.FullName == Context && c.Callee.Name == "get_Fields")
            .Select(static c => c.Owner).Distinct().Order(StringComparer.Ordinal).ToList();
        // T03: HasRequiredFieldAsync reads the set (publish's "at least one required item"); it is listed explicitly and must
        // call no write API.
        Assert.Equal([$"{Store}.HasRequiredFieldAsync", $"{Store}.InsertVersionAndFieldsAsync", $"{Store}.ReplaceFieldsAsync"], owners);
        Assert.DoesNotContain(Of($"{Store}.HasRequiredFieldAsync"), static c =>
            c.Callee.Name is "Add" or "AddRange" or "Remove" or "RemoveRange" or "ExecuteDeleteAsync" or "ExecuteUpdateAsync" or "SaveChangesAsync");

        // A new version: the version row is added in the same member, before its fields.
        Assert.True(Uses($"{Store}.InsertVersionAndFieldsAsync", Context, "get_Versions"), "the field insert is not tied to a new version row");

        // A replace: delete and insert the draft's rows, then the conditional counter bump (version + 1) on the version row.
        const string Replace = $"{Store}.ReplaceFieldsAsync";
        Assert.True(Uses(Replace, Context, "get_Versions"), "the replace does not touch the version row");
        Assert.True(Of(Replace).Any(static c => c.Callee.Name == "ExecuteUpdateAsync"), string.Join(", ", Of(Replace).Select(static c => c.Callee.DeclaringType?.Name + "." + c.Callee.Name)));
        Assert.Contains(Of(Replace), static c => c.Callee.Name == "get_Version" && c.Callee.DeclaringType?.Name == "TemplateVersionRow");

        var rawWrites = Assemblies.SelectMany(IlCalls.StringLiterals)
            .Where(static l => l.Text.Contains("template_fields", StringComparison.OrdinalIgnoreCase)
                && (l.Text.Contains("INSERT", StringComparison.OrdinalIgnoreCase) || l.Text.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                    || l.Text.Contains("DELETE", StringComparison.OrdinalIgnoreCase)))
            .Where(static l => !l.Owner.Contains(".Migrations.", StringComparison.Ordinal))
            .Select(static l => l.Owner).ToList();
        Assert.Empty(rawWrites);
    }

    /// <summary>
    /// ADR-021 decision 2: the opt-in is limited to <c>createTemplate</c>; each <c>IDeferredFingerprintCommand</c> has exactly
    /// one validator that fills its slot, and nothing else fills a slot.
    /// </summary>
    [Fact]
    public void ADR_021_every_deferred_fingerprint_command_has_exactly_one_filling_validator()
    {
        var marker = Assemblies.SelectMany(static a => a.GetTypes()).Single(static t => t.FullName == "DocRelay.BuildingBlocks.Application.Idempotency.IDeferredFingerprintCommand");
        var commands = Assemblies.SelectMany(static a => a.GetTypes()).Where(t => t is { IsClass: true, IsAbstract: false } && marker.IsAssignableFrom(t)).ToList();
        Assert.Equal(["DocRelay.Templates.Application.Templates.CreateTemplateCommand"], commands.Select(static t => t.FullName!).ToList());

        var fillers = Calls.Where(static c => c.Callee.Name == "TryFill" && c.Callee.DeclaringType?.Name == "FingerprintSlot")
            .Select(static c => c.OwnerType).Distinct().ToList();
        foreach (var command in commands)
        {
            var validators = fillers.Where(t => ValidatedTypes(t).Contains(command)).ToList();
            Assert.True(validators.Count == 1, $"{command.Name}: {validators.Count} filling validators");
        }

        Assert.All(fillers, f => Assert.True(ValidatedTypes(f).Any(commands.Contains), $"{f.FullName} fills a slot but validates no deferred command"));
    }

    private static List<Type> ValidatedTypes(Type type)
    {
        var validated = new List<Type>();
        for (var t = type; t is not null; t = t.BaseType)
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition().FullName == "FluentValidation.AbstractValidator`1")
            {
                validated.Add(t.GetGenericArguments()[0]);
            }
        }

        return validated;
    }
}
