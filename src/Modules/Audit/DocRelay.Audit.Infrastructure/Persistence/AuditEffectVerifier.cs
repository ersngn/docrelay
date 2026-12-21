using DocRelay.Audit.Application;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Audit.Infrastructure.Persistence;

/// <summary>
/// The Audit side of the backfill effect check (U01 design §5.4.8 condition 2; ADR-016 Amendment A1): the source event ids of
/// the entered workspace's audit rows. Every audit row comes from <c>audit.recorder</c>. Ids only, in a tenant read transaction.
/// </summary>
internal sealed class AuditEffectVerifier(AuditDbContext db) : IConsumerEffectVerifier
{
    public string Consumer => AuditRecorder.Consumer;

    public async Task<IReadOnlySet<Guid>> ReadSourceEventIdsAsync(CancellationToken cancellationToken) =>
        await db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var ids = await db.Events.AsNoTracking().Select(static e => e.SourceEventId).ToListAsync(ct).ConfigureAwait(false);
            return (IReadOnlySet<Guid>)ids.ToHashSet();
        }, cancellationToken).ConfigureAwait(false);
}
