using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>A module's declaration, wrapped so that no module can resolve another module's from the container (ADR-019 Amendment A1).</summary>
internal sealed record ModuleJobTypeRegistration(ModuleJobType Type);

/// <summary>The Worker's handler of a declared type; the executor only for a type with an external step.</summary>
internal sealed record ModuleJobHandlerRegistration(ModuleJobType Type, Type HandlerType, Type? ExecutorType);

internal sealed record JobLaneGateRegistration(JobLane Lane);

/// <summary>
/// The job types of this host, built from module registrations (no scanning). The API uses the declarations to schedule; the Worker
/// also has the handlers, executors and lane gates, and checks them once at start-up (<see cref="EnsureWorkerReady"/>).
/// </summary>
public sealed class JobTypeRegistry
{
    private static readonly string[] BuiltIn = [MessagingJobTypes.OutboxPublish, MessagingJobTypes.EventDeliver];

    private readonly Dictionary<string, ModuleJobType> _types;
    private readonly IReadOnlyList<ModuleJobHandlerRegistration> _handlers;
    private readonly IReadOnlyList<JobLane> _gates;

    internal JobTypeRegistry(IEnumerable<ModuleJobTypeRegistration> types, IEnumerable<ModuleJobHandlerRegistration> handlers, IEnumerable<JobLaneGateRegistration> gates)
    {
        _types = new Dictionary<string, ModuleJobType>(StringComparer.Ordinal);
        foreach (var (type, name) in types.Select(static r => (r.Type, r.Type.Name)))
        {
            if (BuiltIn.Contains(name, StringComparer.Ordinal) || !_types.TryAdd(name, type))
            {
                throw new InvalidOperationException($"The job type {name} is declared more than once.");
            }
        }

        _handlers = handlers.ToList();
        _gates = gates.Select(static g => g.Lane).ToList();
    }

    /// <summary>The lanes with a gate; the Worker runs one loop for each.</summary>
    public IReadOnlyList<JobLane> GatedLanes => _gates;

    /// <summary>
    /// The Worker's start-up check (ADR-016 §8, Amendment A2): every declared type has exactly one handler; a type with an external
    /// step has a supported policy, an executor and a gate for its lane; a database-only type has no executor. A violation stops the
    /// Worker: a job must never wait for a handler that does not exist, and an ambiguous outcome must never meet an undeclared policy.
    /// </summary>
    public void EnsureWorkerReady()
    {
        var problems = new List<string>();
        foreach (var handler in _handlers.Where(h => !IsDeclared(h.Type)))
        {
            problems.Add($"{handler.Type.Name}: handled but not declared");
        }

        foreach (var type in _types.Values.OrderBy(static t => t.Name, StringComparer.Ordinal))
        {
            var handlers = _handlers.Where(h => ReferenceEquals(h.Type, type)).ToList();
            if (handlers.Count != 1)
            {
                problems.Add($"{type.Name}: {handlers.Count} handlers");
                continue;
            }

            if (type.HasExternalStep != handlers[0].ExecutorType is not null)
            {
                problems.Add(type.HasExternalStep ? $"{type.Name}: no executor" : $"{type.Name}: an executor without an outcome policy");
            }

            if (type.HasExternalStep && type.ExternalOutcomePolicy != ExternalOutcomePolicy.DeadLetterOnAmbiguous)
            {
                problems.Add($"{type.Name}: the policy {type.ExternalOutcomePolicy} is not supported");
            }

            if (type.Lane != JobLane.Default && _gates.Count(lane => lane == type.Lane) != 1)
            {
                problems.Add($"{type.Name}: its lane needs exactly one gate");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException("The job runtime is not valid: " + string.Join("; ", problems) + ".");
        }
    }

    /// <summary>Only the registered instance counts, not another one with the same name.</summary>
    internal bool IsDeclared(ModuleJobType type) => _types.TryGetValue(type.Name, out var declared) && ReferenceEquals(declared, type);

    internal ModuleJobType? Find(string jobType) => _types.GetValueOrDefault(jobType);

    /// <summary>The lane a job of this type belongs to; null for a type this host does not know.</summary>
    internal JobLane? LaneOf(string jobType) =>
        BuiltIn.Contains(jobType, StringComparer.Ordinal) ? JobLane.Default : Find(jobType)?.Lane;

    /// <summary>The handler and executor of a type with an external step; null for any other type.</summary>
    internal ModuleJobHandlerRegistration? ExternalHandlerOf(string jobType) =>
        Find(jobType) is { HasExternalStep: true } type ? _handlers.SingleOrDefault(h => ReferenceEquals(h.Type, type)) : null;

    /// <summary>The handler of a module's database-only type; null for any other type.</summary>
    internal ModuleJobHandlerRegistration? DatabaseHandlerOf(string jobType) =>
        Find(jobType) is { HasExternalStep: false } type ? _handlers.SingleOrDefault(h => ReferenceEquals(h.Type, type)) : null;
}
