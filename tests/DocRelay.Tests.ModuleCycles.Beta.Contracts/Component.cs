using System.Collections.Immutable;

namespace DocRelay.Tests.ModuleCycles.Beta.Contracts;

/// <summary>The correct part: the port of Beta that Alpha's handlers may call only after a re-check.</summary>
public interface IQuota
{
    Task<QuotaState> ReserveAsync(int quantity, CancellationToken cancellationToken);

    Task ReleaseAsync(int quantity, CancellationToken cancellationToken);

    Task ReleaseAsync(string key, CancellationToken cancellationToken);
}

public sealed record QuotaState(int Used, QuotaLevel Level, ImmutableArray<QuotaRule> Rules);

public enum QuotaLevel
{
    Free,
    Full,
}

/// <summary>A closed hierarchy: abstract, and every subtype is sealed and stands here.</summary>
public abstract record QuotaRule
{
    public sealed record Limit(int Count) : QuotaRule;

    public sealed record Unlimited : QuotaRule;
}

/// <summary>The re-check that every command handler may use, like the membership guard of Workspaces.</summary>
public interface IMembership
{
    Task<bool> RecheckAsync(CancellationToken cancellationToken);

    ValueTask<bool> RecheckNowAsync(CancellationToken cancellationToken);
}

/// <summary>A re-check that is not about the membership: it is approved for single handler methods only.</summary>
public interface IInvitation
{
    Task<bool> LockAsync(CancellationToken cancellationToken);
}

public sealed record BetaOpened(Guid Id, QuotaLevel Level)
{
    public const string Name = "beta.opened";

    public const int SchemaVersion = 1;
}
