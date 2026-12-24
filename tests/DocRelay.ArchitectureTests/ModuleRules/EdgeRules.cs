using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>ARCH-C3 and ARCH-C4: what one member of a component names of another one (ADR-019 §2.3).</summary>
internal static class EdgeRules
{
    /// <summary>ARCH-C3: exactly the allowed types of the target's Contracts, in any form the reader sees, and none that is not used.</summary>
    public static List<string> Types(CompiledSolution solution, ModuleEdge edge)
    {
        var allowed = edge.Types.Select(static t => t.FullName).ToHashSet(StringComparer.Ordinal);
        var used = Uses(solution, edge).ToList();
        return
        [
            .. used.Where(u => !(solution.IsContracts(u.Mention.Type.Assembly) && allowed.Contains(u.Mention.Type.FullName)))
                .Select(u => $"{u.Where} names {u.Mention.Type} ({u.Mention.Form}), which {edge.Source} -> {edge.Target} does not allow").Distinct().Order(StringComparer.Ordinal),
            .. allowed.Except(used.Select(static u => u.Mention.Type.FullName)).Order(StringComparer.Ordinal).Select(t => $"{edge.Source} -> {edge.Target} allows {t}, which nothing uses"),
        ];
    }

    /// <summary>
    /// ARCH-C4: an event of another member is named only by its one handler and at its one registration. The registration names this handler, and its
    /// event name is a literal equal to the constant <c>Name</c> of the event. The handler of one event may not name another one. A type of the public
    /// surface follows the events that it belongs to.
    /// </summary>
    public static List<string> Events(CompiledSolution solution, ModuleEdge edge)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var ofEvents = edge.Types.Where(static t => t.Kind == AllowedKind.Event).Select(static t => t.FullName).ToHashSet(StringComparer.Ordinal);
        var allowed = new HashSet<Mention>(ReferenceEqualityComparer.Instance);
        foreach (var @event in solution.TypesOf(edge.Target).Where(t => ofEvents.Contains(t.FullName) && NameOf(t) is not null))
        {
            var handlers = solution.TypesOf(edge.Source).Where(t => HandledEvents(t).Contains(@event.Id)).ToList();
            var registrations = Registrations(solution.TypesOf(edge.Source)).Where(r => r.Event == @event.Id).ToList();
            if (handlers.Count != 1)
            {
                found.Add($"{edge.Source} has {handlers.Count} handlers of {@event}{List(handlers.Select(static h => h.FullName))}; it needs exactly one");
            }

            if (registrations.Count != 1)
            {
                found.Add($"{edge.Source} registers {@event} {registrations.Count} times{List(registrations.Select(static r => r.Method.ToString()))}; it needs exactly one");
            }

            var places = solution.TypesOf(edge.Source).Where(t => handlers.Contains(t.Source)).SelectMany(static t => t.Mentions).ToList();
            foreach (var registration in registrations)
            {
                found.UnionWith(Violations(registration, @event, handlers));
                places.AddRange(registration.Method.Mentions.Where(m => m.Offset == registration.Offset));
            }

            var surface = RegistryRules.Surface(solution, @event).Select(static t => t.Id).ToHashSet();
            allowed.UnionWith(places.Where(p => surface.Contains(p.Type)));
        }

        found.UnionWith(Uses(solution, edge).Where(u => ofEvents.Contains(u.Mention.Type.FullName) && !allowed.Contains(u.Mention))
            .Select(static u => $"{u.Where} names {u.Mention.Type} ({u.Mention.Form}), which only its handler and its registration may"));
        return [.. found];
    }

    /// <summary>One call of <c>AddIntegrationEventHandler</c>. <paramref name="EventName"/> is null if the argument is no single literal.</summary>
    public sealed record Registration(MethodModel Method, int Offset, TypeId Event, TypeId Handler, string? EventName);

    public static IEnumerable<Registration> Registrations(IEnumerable<TypeModel> types) =>
        from method in types.SelectMany(static t => t.Methods)
        from index in Enumerable.Range(0, method.Body.Count)
        let member = method.Body[index].Member
        where member is { Name: nameof(IntegrationEventServiceCollectionExtensions.AddIntegrationEventHandler), TypeArguments: [_, _] }
            && member.DeclaringType.Id == TypeId.Of(typeof(IntegrationEventServiceCollectionExtensions))
        select new Registration(method, method.Body[index].Offset, member.TypeArguments[0].Id, member.TypeArguments[1].Id, LiteralArgument(method, index, EventNameArgument));

    /// <summary>What is wrong with one registration itself.</summary>
    public static IEnumerable<string> Violations(Registration registration, TypeModel @event, IReadOnlyCollection<TypeModel> handlers)
    {
        if (handlers.All(h => h.Id != registration.Handler))
        {
            yield return $"{registration.Method} registers {registration.Handler} for {@event}, which is not its handler";
        }

        if (registration.EventName is null)
        {
            yield return $"{registration.Method} registers {@event} under a name that is no literal";
        }
        else if (registration.EventName != NameOf(@event))
        {
            yield return $"{registration.Method} registers {@event} as \"{registration.EventName}\" instead of \"{NameOf(@event)}\"";
        }
    }

    /// <summary>The value of the constant <c>Name</c>.</summary>
    public static string? NameOf(TypeModel type) => type.Fields.FirstOrDefault(static f => f is { Name: "Name", IsLiteral: true })?.Constant as string;

    /// <summary>The position of the argument <c>eventName</c>; a test compares it with the method.</summary>
    public const int EventNameArgument = 1;

    private static IEnumerable<(string Where, Mention Mention)> Uses(CompiledSolution solution, ModuleEdge edge)
    {
        foreach (var assembly in solution.Assemblies.Where(a => solution.ModuleOf(a.Name) == edge.Source))
        {
            var ofTypes = assembly.Types.SelectMany(static t => t.OwnMentions.Select(m => (t.FullName, m)));
            var ofMethods = assembly.Types.SelectMany(static t => t.Methods).SelectMany(static x => x.Mentions.Select(m => (x.ToString(), m)));
            foreach (var use in assembly.OwnMentions.Select(m => (assembly.Name, m)).Concat(ofTypes).Concat(ofMethods).Where(u => solution.ModuleOf(u.m.Type.Assembly) == edge.Target))
            {
                yield return use;
            }
        }
    }

    private static IEnumerable<TypeId> HandledEvents(TypeModel type) =>
        type.Interfaces.Where(static i => i.Id == TypeId.Of(typeof(IIntegrationEventHandler<>))).Select(static i => i.Parts[0].Id);

    /// <summary>
    /// The literal that a call gets as one of its arguments. It goes back over the instructions before the call and counts what each leaves on the
    /// evaluation stack. A jump, or a value that is computed, gives none.
    /// </summary>
    private static string? LiteralArgument(MethodModel method, int call, int argument)
    {
        var targets = method.Body.SelectMany(static i => i.Targets).ToHashSet();
        var above = method.Body[call].Member!.Signature!.Value.ParameterTypes.Length - 1 - argument;
        for (var n = call - 1; n >= 0 && !targets.Contains(method.Body[n + 1].Offset); n--)
        {
            var i = method.Body[n];
            if (i.Name == "nop")
            {
                continue;
            }

            var (pops, pushes) = i.Member?.Signature is { } called && i.Name is "call" or "callvirt" or "newobj"
                ? (called.ParameterTypes.Length + (called.Header.IsInstance && i.Name != "newobj" ? 1 : 0), i.Name == "newobj" || called.ReturnType.ToString() != "System.Void" ? 1 : 0)
                : MethodFlow.StackEffect(i.Code);
            if (pops < 0 || i.Targets.Length > 0 || pushes > 1)
            {
                return null;
            }

            if (above == 0 && pushes == 1)
            {
                return i.Name == "ldstr" ? i.Text : null;
            }

            above += pops - pushes;
        }

        return null;
    }

    private static string List(IEnumerable<string> names) => string.Join(", ", names.Order(StringComparer.Ordinal)) is { Length: > 0 } list ? $" ({list})" : "";
}
