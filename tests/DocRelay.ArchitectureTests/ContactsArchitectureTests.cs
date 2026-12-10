using System.Reflection;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// C01 guardrails read from compiled IL (design §5.3, §6; adopted matrix ARCH-02 and ARCH-04). Module boundaries (ARCH-01),
/// the raw-SQL inventory (ARCH-03) and the <c>ForUser</c> allow-lists (ARCH-05) are covered by the solution-wide tests.
/// </summary>
public sealed class ContactsArchitectureTests
{
    private static readonly List<Assembly> Assemblies = IlCalls.DocRelayAssemblies();

    private static readonly List<IlCalls.CallSite> Calls = Assemblies.SelectMany(IlCalls.CallSites).ToList();

    private static Assembly Application => Assemblies.Single(static a => a.GetName().Name == "DocRelay.Contacts.Application");

    private static bool Calls_(string owner, string calleeType, string calleeName) =>
        Calls.Any(c => c.Owner == owner && c.Callee.DeclaringType?.FullName == calleeType && c.Callee.Name == calleeName);

    /// <summary>
    /// ARCH-02 (I-9, architect m-3): every Contacts command handler re-checks the membership inside its transaction before it
    /// does anything, and every idempotent replay does too. Any future Contacts command (C02, C03) is caught by this test.
    /// </summary>
    [Fact]
    public void ARCH_02_every_contacts_command_handler_and_replay_runs_the_membership_guard()
    {
        const string Writer = "DocRelay.Contacts.Application.Contacts.ContactWriter";
        var handlers = Application.GetTypes()
            .Where(static t => t.GetInterfaces().Any(static i => i.IsGenericType && i.GetGenericTypeDefinition().Name == "ICommandHandler`2"))
            .ToList();
        Assert.True(handlers.Count >= 4, $"expected at least the four C01 command handlers, found {handlers.Count}");
        foreach (var handler in handlers)
        {
            Assert.True(Calls_($"{handler.FullName}.HandleAsync", Writer, "GuardAsync"), $"{handler.Name}.HandleAsync does not run the guard");
            if (handler.GetInterfaces().Any(static i => i.IsGenericType && i.GetGenericTypeDefinition().Name == "IIdempotentHandler`2"))
            {
                Assert.True(Calls_($"{handler.FullName}.ReplayAsync", Writer, "ReplayAsync"), $"{handler.Name}.ReplayAsync does not run the guarded replay");
            }
        }

        Assert.True(Calls_($"{Writer}.ReplayAsync", Writer, "GuardAsync"));
        Assert.True(Calls_($"{Writer}.GuardAsync", "DocRelay.Workspaces.Contracts.IWorkspaceMembershipGuard", "RevalidateWriteAsync"));
    }

    /// <summary>ARCH-04 (I-7): only the store reads or writes <c>search_key</c>; the context only maps it.</summary>
    [Fact]
    public void ARCH_04_only_the_contact_store_touches_the_search_key()
    {
        var owners = Calls
            .Where(static c => c.Callee.DeclaringType?.FullName == "DocRelay.Contacts.Infrastructure.Persistence.ContactRow"
                && c.Callee.Name is "get_SearchKey" or "set_SearchKey")
            .Select(static c => c.OwnerType.FullName!)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(
        [
            "DocRelay.Contacts.Infrastructure.Persistence.ContactStore",
            "DocRelay.Contacts.Infrastructure.Persistence.ContactsDbContext",
        ], owners);
        Assert.Contains(Calls, static c => c.OwnerType.FullName == "DocRelay.Contacts.Infrastructure.Persistence.ContactStore"
            && c.Callee.Name == "set_SearchKey");
    }

    /// <summary>The search key never leaves the module through the representation a handler returns.</summary>
    [Fact]
    public void The_returned_representation_has_no_search_key()
    {
        var details = Application.GetType("DocRelay.Contacts.Application.Contacts.ContactDetails", throwOnError: true)!;
        Assert.DoesNotContain(details.GetProperties(), static p => p.Name.Contains("Search", StringComparison.OrdinalIgnoreCase));
    }
}
