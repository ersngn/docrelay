namespace DocRelay.Tests.ModuleCycles.Alpha.Application;

public sealed record Reserve(int Quantity) : ICommand<bool>;

public sealed record Accept(string Key) : ICommand<bool>;

public sealed record Look(int Id) : IQuery<bool>;

/// <summary>The correct part. A command handler: each of its two methods re-checks, reads the answer and then calls Beta's port.</summary>
internal sealed class ReserveHandler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>, IIdempotentHandler<Reserve, bool>
{
    public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken cancellationToken)
    {
        if (!await membership.RecheckAsync(cancellationToken).ConfigureAwait(false))
        {
            return Error.Forbidden;
        }

        var state = await quota.ReserveAsync(command.Quantity, cancellationToken).ConfigureAwait(false);
        return state.Level != QuotaLevel.Full && state.Rules.Any(static r => r is QuotaRule.Limit);
    }

    public IdempotencyReceipt CreateReceipt(bool result) => new(null, 200);

    public async Task<Result<bool>> ReplayAsync(Reserve command, IdempotencyReceipt receipt, CancellationToken cancellationToken)
    {
        if (!await membership.RecheckAsync(cancellationToken).ConfigureAwait(false))
        {
            return Error.Forbidden;
        }

        await quota.ReleaseAsync(command.Quantity, cancellationToken).ConfigureAwait(false);
        return true;
    }
}

/// <summary>ADR-019 §2.6 does not bind a query.</summary>
internal sealed class LookHandler(IQuota quota) : IQueryHandler<Look, bool>
{
    public async Task<Result<bool>> HandleAsync(Look query, CancellationToken cancellationToken) => (await quota.ReserveAsync(0, cancellationToken).ConfigureAwait(false)).Used > 0;
}

/// <summary>A job has no caller whose membership could be re-checked: it needs an exception with a reason.</summary>
internal sealed class ReleaseJob(IQuota quota) : IDatabaseJobHandler
{
    public async Task<Result<bool>> ApplyAsync(JobRow job, CancellationToken cancellationToken)
    {
        await quota.ReleaseAsync("job", cancellationToken).ConfigureAwait(false);
        return true;
    }
}

/// <summary>The one declaration of a job type, as Amendment A1 wants it.</summary>
internal static class AlphaJobs
{
    internal static readonly ModuleJobType Release = new("alpha.release", JobLane.Default, ExternalOutcomePolicy.None);
}

internal sealed class BetaOpenedHandler : IIntegrationEventHandler<BetaOpened>
{
    public const string Consumer = "alpha.beta_opened";

    public Task<Result<bool>> HandleAsync(IntegrationEventContext context, BetaOpened payload, CancellationToken cancellationToken) => Task.FromResult<Result<bool>>(payload.Level == QuotaLevel.Free);
}

/// <summary>What every implementation of Alpha's port in the cases has in common.</summary>
internal abstract class AccessBase : IAlphaAccess
{
    public Task<AlphaState?> FindAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<AlphaState?>(new AlphaState(id, AlphaKind.All[0]));
}

internal sealed class AlphaAccess(AlphaStore store) : AccessBase
{
    public Task<int> CountAsync(CancellationToken cancellationToken) => store.CountAsync([1, 2, 3], cancellationToken);
}

/// <summary>An EF Core query, <c>object.GetType</c> and a generated list: all of that is allowed in the closure of a port implementation.</summary>
internal sealed class AlphaStore(AlphaDbContext db)
{
    private static readonly IReadOnlySet<string> Names = new HashSet<string> { "a" };

    public async Task<int> CountAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken) =>
        await db.Rows.Where(r => ids.Contains(r.Id) && Names.Contains(r.Name)).OrderBy(static r => r.Id).CountAsync(cancellationToken).ConfigureAwait(false) + db.GetType().Name.Length;
}

internal sealed class AlphaRow
{
    public int Id { get; init; }

    public string Name { get; init; } = "";
}

internal sealed class AlphaDbContext(DbContextOptions<AlphaDbContext> options) : ModuleDbContext(options)
{
    public override string Schema => "alpha";

    public DbSet<AlphaRow> Rows => Set<AlphaRow>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) => optionsBuilder.EnableDetailedErrors();
}

/// <summary>Everything is registered by its type, without a factory.</summary>
public static class AlphaRegistration
{
    public static IServiceCollection AddAlpha(this IServiceCollection services)
    {
        services.AddScoped<IAlphaAccess, AlphaAccess>();
        services.AddScoped<AlphaStore>();
        services.AddScoped<ICommandHandler<Reserve, bool>, ReserveHandler>();
        return services.AddIntegrationEventHandler<BetaOpened, BetaOpenedHandler>(BetaOpened.Name, BetaOpenedHandler.Consumer);
    }
}
