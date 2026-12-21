namespace DocRelay.BuildingBlocks.Application.Messaging;

/// <summary>
/// A consumer's durable effects in the entered workspace scope (ADR-016 Amendment A1; U01 design §5.4.8 condition 2): the source
/// event ids of every effect row the consumer wrote there. Implemented by the module that owns the consumer's table (Audit for
/// <c>audit.recorder</c>), read in its own tenant read transaction; ids only, never effect content.
/// </summary>
public interface IConsumerEffectVerifier
{
    /// <summary>The consumer name whose effects this verifier reads.</summary>
    string Consumer { get; }

    Task<IReadOnlySet<Guid>> ReadSourceEventIdsAsync(CancellationToken cancellationToken);
}
