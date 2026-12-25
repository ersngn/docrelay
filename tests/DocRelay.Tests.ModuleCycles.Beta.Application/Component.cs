using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Tests.ModuleCycles.Alpha.Contracts;
using DocRelay.Tests.ModuleCycles.Beta.Contracts;

namespace DocRelay.Tests.ModuleCycles.Beta.Application;

/// <summary>The correct part: Beta implements its own ports.</summary>
internal sealed class Quota : IQuota
{
    public Task<QuotaState> ReserveAsync(int quantity, CancellationToken cancellationToken) => Task.FromResult(new QuotaState(quantity, QuotaLevel.Free, [new QuotaRule.Limit(1)]));

    public Task ReleaseAsync(int quantity, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task ReleaseAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class Membership : IMembership
{
    public Task<bool> RecheckAsync(CancellationToken cancellationToken) => Task.FromResult(true);

    public ValueTask<bool> RecheckNowAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);
}

internal sealed class Invitation : IInvitation
{
    public Task<bool> LockAsync(CancellationToken cancellationToken) => Task.FromResult(true);
}

public sealed record Peek(Guid Id) : IQuery<bool>;

/// <summary>Beta uses Alpha's port: together with Alpha's uses of Beta this closes the cycle.</summary>
internal sealed class PeekHandler(IAlphaAccess access) : IQueryHandler<Peek, bool>
{
    public async Task<Result<bool>> HandleAsync(Peek query, CancellationToken cancellationToken) => await access.FindAsync(query.Id, cancellationToken).ConfigureAwait(false) is { IsOpen: true };
}
