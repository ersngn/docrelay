using System.Text.RegularExpressions;

namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary>
/// A module's declaration of one of its job types (ADR-016 Amendment A2, ADR-019 Amendment A1): name, lane, policy for
/// ambiguous provider outcomes, attempts and backoff. The declaring module keeps its instance <c>internal</c>, registers
/// exactly that instance and passes it to <see cref="IJobScheduler"/>, so another module cannot name it (an architecture test
/// checks this; the scheduler does not know its caller).
/// </summary>
public sealed partial class ModuleJobType
{
    private const int NameMaxLength = 100;
    private const int MaxAttemptsLimit = 20; // ck_dispatch_queue_attempts

    /// <param name="name"><c>module.action</c>, lower case; also the prefix of the job's idempotency key.</param>
    /// <param name="lane">The queue lane. A type with an external step never uses <see cref="JobLane.Default"/>.</param>
    /// <param name="externalOutcomePolicy"><see cref="Jobs.ExternalOutcomePolicy.None"/> for a database-only type.</param>
    /// <param name="maxAttempts">Claims before the job is dead (1–20).</param>
    /// <param name="retryBase">Backoff base; the runtime's default when null.</param>
    /// <param name="retryCap">Backoff cap; the runtime's default when null.</param>
    /// <param name="executionBudget">The time limit of one provider call; required with an external step, otherwise null.</param>
    public ModuleJobType(string name, JobLane lane, ExternalOutcomePolicy externalOutcomePolicy, int maxAttempts = 8,
        TimeSpan? retryBase = null, TimeSpan? retryCap = null, TimeSpan? executionBudget = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length > NameMaxLength || !NamePattern().IsMatch(name))
        {
            throw new ArgumentException("A job type name has the form module.action (lower case, at most 100 characters).", nameof(name));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxAttempts, MaxAttemptsLimit);
        if (retryBase is null != retryCap is null || retryBase < TimeSpan.Zero || retryCap < retryBase)
        {
            throw new ArgumentException("A backoff needs a base and a cap that is not below it.", nameof(retryBase));
        }

        var external = externalOutcomePolicy != ExternalOutcomePolicy.None;
        if (external && lane == JobLane.Default)
        {
            throw new ArgumentException("An external step never runs in the default lane.", nameof(lane));
        }

        if (external ? executionBudget is not { } budget || budget <= TimeSpan.Zero : executionBudget is not null)
        {
            throw new ArgumentException("An external step needs a time limit; a database-only type has none.", nameof(executionBudget));
        }

        Name = name;
        Lane = lane;
        ExternalOutcomePolicy = externalOutcomePolicy;
        MaxAttempts = maxAttempts;
        RetryBase = retryBase;
        RetryCap = retryCap;
        ExecutionBudget = executionBudget;
    }

    public string Name { get; }

    public JobLane Lane { get; }

    public ExternalOutcomePolicy ExternalOutcomePolicy { get; }

    public int MaxAttempts { get; }

    public TimeSpan? RetryBase { get; }

    public TimeSpan? RetryCap { get; }

    public TimeSpan? ExecutionBudget { get; }

    public bool HasExternalStep => ExternalOutcomePolicy != ExternalOutcomePolicy.None;

    public override string ToString() => Name;

    [GeneratedRegex(@"\A[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+\z")]
    private static partial Regex NamePattern();
}
