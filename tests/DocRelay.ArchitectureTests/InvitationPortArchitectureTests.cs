using System.Linq.Expressions;
using System.Reflection;
using DocRelay.Automation.Contracts;
using DocRelay.BuildingBlocks.Application.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// N01 guardrails (design §4.2, §4.4, §4.5, §4.8; INV-10, matrix T26): the invitation port obeys the port and Contracts rules of ADR-019, each host registers its own side only, the two sides of the
/// payload share no type that could turn one into the other, and one place builds recipient links.
/// </summary>
public sealed class InvitationPortArchitectureTests
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly List<Assembly> Assemblies = IlCalls.DocRelayAssemblies();

    private static Type Automation(string name) => Assemblies.Where(static a => a.GetName().Name!.StartsWith("DocRelay.Automation.", StringComparison.Ordinal)).SelectMany(static a => a.GetTypes())
        .Single(t => t.FullName!.StartsWith("DocRelay.Automation.", StringComparison.Ordinal) && t.Name == name);

    private static bool InAutomation(Type type) => type.Assembly.GetName().Name!.StartsWith("DocRelay.Automation.", StringComparison.Ordinal);

    // ---------- T26: the closure of the port implementation ----------

    [Fact]
    public void T26_the_port_implementation_reaches_nothing_that_could_call_back_or_locate_a_service()
    {
        var port = Automation("InvitationNotifications");
        var closure = PortClosure.Of(port, InAutomation).Select(static t => t.Name).ToHashSet(StringComparer.Ordinal);

        // The closure is the real one: the encryption, the store and the context are in it; the Worker's side is not.
        Assert.Superset(new HashSet<string>(StringComparer.Ordinal) { "InvitationNotifications", "InvitationPayloadProtector", "NotificationQueueStore", "AutomationDbContext", "NotificationJobs", "InvitationRules" }, closure);
        foreach (var other in new[] { "InvitationPayloadReader", "NotificationDeliveryStore", "InvitationEmailExecutor", "InvitationSendJob", "InvitationPreparation" })
        {
            Assert.DoesNotContain(other, closure);
        }

        Assert.Empty(PortClosure.Violations(port, InAutomation));
        Assert.Empty(PortClosure.Violations(Automation("UnavailableInvitationNotifications"), InAutomation));
    }

    /// <summary>The negative controls: each forbidden way out is found, also inside a lambda, behind an interface and in a static field.</summary>
    [Theory]
    [InlineData(typeof(LocatesAService), "LocatesAService locates services (IServiceProvider)")]
    [InlineData(typeof(LocatesInALambda), "locates services (IServiceProvider)")]
    [InlineData(typeof(LocatesBehindAPort), "HiddenLocator locates services (IServiceScopeFactory)")]
    [InlineData(typeof(PublishesAnEvent), "PublishesAnEvent references DocRelay.BuildingBlocks.Application.Messaging.IOutbox")]
    [InlineData(typeof(HoldsACallback), "HoldsACallback.OnQueued is a static holder of Action")]
    [InlineData(typeof(ActivatesByName), "ActivatesByName invokes through Activator.CreateInstance")]
    [InlineData(typeof(CompilesAnExpression), "CompilesAnExpression invokes through Expression`1.Compile")]
    [InlineData(typeof(EmitsCode), "EmitsCode binds or builds code at run time (DynamicMethod)")]
    [InlineData(typeof(BindsAtRunTime), "binds or builds code at run time (Binder)")]
    [InlineData(typeof(UsesAnOpenClass), "LocatesInAnOverride locates services (IServiceProvider)")]
    [InlineData(typeof(UsesAnOpenClass), "LocatesInAnInterceptor locates services (IServiceProvider)")] // no type names it; EF runs it around every statement
    [InlineData(typeof(UsesAnOpenClass), "LocatesInAnOptionsCheck locates services (IServiceProvider)")]
    public void T26_a_forbidden_way_out_is_reported(Type fixture, string expected) =>
        Assert.Contains(PortClosure.Violations(fixture, static t => t.Assembly == typeof(LocatesAService).Assembly && t.Namespace == typeof(LocatesAService).Namespace),
            v => v.Contains(expected, StringComparison.Ordinal));

    // ---------- ADR-019 §2.4: the Contracts assembly ----------

    [Fact]
    public void The_contracts_hold_no_behaviour_that_could_forward_a_call()
    {
        var contracts = typeof(IInvitationNotifications).Assembly;
        Assert.DoesNotContain(contracts.GetReferencedAssemblies(), static a => a.Name!.StartsWith("DocRelay.", StringComparison.Ordinal));
        var types = contracts.GetTypes().Where(static t => t.Namespace?.StartsWith("DocRelay.", StringComparison.Ordinal) == true).ToList();
        Assert.Equal(["AssemblyReference", nameof(IInvitationNotifications), nameof(InvitationQueueResult), nameof(InvitationQueueStatus), nameof(InvitationRequest), nameof(InvitationSecret)],
            types.Select(static t => t.Name).Order(StringComparer.Ordinal)); // no <>c: a lambda would add a static delegate cache
        Assert.All(types, static t => Assert.True(t.IsSealed || t.IsInterface, t.Name));
        Assert.All(types.SelectMany(static t => t.GetFields(All)).Where(static f => f.IsStatic), static f => Assert.True(f.IsLiteral || f.DeclaringType!.Name == "AssemblyReference", $"{f.DeclaringType}.{f.Name}"));
        Assert.All(types.Where(static t => t.Name != "AssemblyReference").SelectMany(static t => t.GetMethods(All)).Where(static m => m.IsStatic), static m => Assert.StartsWith("op_", m.Name, StringComparison.Ordinal));
        Assert.All(types.SelectMany(static t => t.GetMethods(All).Cast<MethodBase>().Concat(t.GetConstructors(All))).SelectMany(static m => m.GetParameters()),
            static p => Assert.False(p.ParameterType.IsInterface || typeof(Delegate).IsAssignableFrom(p.ParameterType), $"{p.Member.DeclaringType}.{p.Member.Name}({p.Name})"));
    }

    // ---------- who implements and who registers ----------

    [Fact]
    public void Only_automation_implements_the_port_and_each_host_registers_its_own_side()
    {
        Assert.Equal(["DocRelay.Automation.Application:InvitationNotifications", "DocRelay.Automation.Application:UnavailableInvitationNotifications"],
            Assemblies.SelectMany(static a => a.GetTypes()).Where(static t => t.IsClass && typeof(IInvitationNotifications).IsAssignableFrom(t))
                .Select(static t => $"{t.Assembly.GetName().Name}:{t.Name}").Order(StringComparer.Ordinal));

        string[] Callers(string method) => [.. Assemblies.SelectMany(IlCalls.CallSites).Where(c => c.Callee.Name == method).Select(static c => c.OwnerType.Assembly.GetName().Name!).Distinct()];
        Assert.Equal(["DocRelay.Api"], Callers("AddInvitationNotifications"));
        Assert.Equal(["DocRelay.Worker"], Callers("AddInvitationDelivery"));

        // Registered by type: no factory of the module's API side ever sees the service provider (§2.5.2).
        Assert.DoesNotContain(PortClosure.Violations(Automation("InvitationNotificationsServiceCollectionExtensions"), InAutomation), static v => v.Contains("locates services", StringComparison.Ordinal));
        Assert.Empty(IlCalls.Unresolved);
    }

    /// <summary>§4.4: the class that can create a key and the class that can only read share no interface and no base, so neither host can be given the other's by mistake.</summary>
    [Fact]
    public void The_producer_and_the_reader_of_payloads_are_unrelated()
    {
        var (producer, reader) = (Automation("InvitationPayloadProtector"), Automation("InvitationPayloadReader"));

        Assert.Equal((typeof(object), typeof(object)), (producer.BaseType, reader.BaseType));
        Assert.Empty(producer.GetInterfaces().Intersect(reader.GetInterfaces()));
    }

    /// <summary>§4.8 and OD-N01-6: one member builds the path of a recipient link, so the form can be decided again in one place.</summary>
    [Fact]
    public void One_member_builds_recipient_links()
    {
        var builders = Assemblies.SelectMany(IlCalls.StringLiterals).Where(static l => l.Text.Contains("/r/", StringComparison.Ordinal)).Select(static l => l.Owner).Distinct().ToList();
        Assert.Equal(["DocRelay.Automation.Infrastructure.Delivery.RecipientLinks.For"], builders);
    }

    /// <summary>ADR-019 §2.5.5: an executor that saves every module's context must not run module code.</summary>
    [Fact]
    public void The_context_overrides_no_save() =>
        Assert.DoesNotContain(Automation("AutomationDbContext").GetMethods(All), static m => m.Name.StartsWith("SaveChanges", StringComparison.Ordinal));

    // ---------- fixtures ----------

    private sealed class LocatesAService(IServiceProvider services)
    {
        public object? Queue() => services.GetService(typeof(string));
    }

    private sealed class LocatesInALambda
    {
        public static Func<object?> Queue(string name)
        {
            IServiceProvider? services = name.Length > 0 ? null : new ServiceCollection().BuildServiceProvider();
            return () => services?.GetService(typeof(string));
        }
    }

    private interface IHiddenPort
    {
        void Queue();
    }

    private sealed class LocatesBehindAPort(IHiddenPort port)
    {
        public void Queue() => port.Queue();
    }

    private sealed class HiddenLocator(IServiceScopeFactory scopes) : IHiddenPort
    {
        public void Queue() => scopes.CreateScope().Dispose();
    }

    private sealed class PublishesAnEvent(IOutbox outbox)
    {
        public Task QueueAsync() => outbox.EnqueueAsync("event", new IntegrationEventMetadata(Guid.Empty, 1, Guid.Empty), CancellationToken.None);
    }

    private static class HoldsACallback
    {
#pragma warning disable CS0649 // the field itself is the finding
        public static Action? OnQueued;
#pragma warning restore CS0649

        public static void Queue() => OnQueued?.Invoke();
    }

    private static class ActivatesByName
    {
        public static object? Queue(Type type) => Activator.CreateInstance(type);
    }

    private static class CompilesAnExpression
    {
        public static int Queue(Expression<Func<int>> work) => work.Compile()();
    }

    private static class EmitsCode
    {
        public static object Queue() => new System.Reflection.Emit.DynamicMethod("queue", typeof(void), null);
    }

    private static class BindsAtRunTime
    {
        public static object Queue(dynamic port) => port.Queue();
    }

    private class OpenClass
    {
        public virtual void Queue()
        {
        }
    }

    private sealed class LocatesInAnOverride(IServiceProvider services) : OpenClass
    {
        public override void Queue() => services.GetService(typeof(string));
    }

    private static class UsesAnOpenClass
    {
        public static void Queue(OpenClass work) => work.Queue();
    }

    private sealed class LocatesInAnInterceptor(IServiceProvider services) : Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor
    {
        public object? Queue() => services.GetService(typeof(string));
    }

    private sealed class LocatesInAnOptionsCheck(IServiceProvider services) : Microsoft.Extensions.Options.IValidateOptions<object>
    {
        public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, object options) =>
            services.GetService(typeof(string)) is null ? Microsoft.Extensions.Options.ValidateOptionsResult.Skip : Microsoft.Extensions.Options.ValidateOptionsResult.Success;
    }
}
