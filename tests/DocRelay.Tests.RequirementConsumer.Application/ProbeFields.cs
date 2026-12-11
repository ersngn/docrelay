using System.Collections.Immutable;
using System.Runtime.InteropServices;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Workspaces.Contracts;

namespace DocRelay.Tests.RequirementConsumer.Application;

/// <summary>
/// The representative consumer command (T01 design §5.3–§5.4): the exact bytes of the envelope's <c>fields</c> array as a
/// slice of the request's own non-pooled body buffer, held for the request's lifetime. Persists nothing.
/// </summary>
public sealed record ProbeFieldsCommand(Guid WorkspaceId, ReadOnlyMemory<byte> FieldsJson) : ICommand<ProbeFieldsResult>
{
    public override string ToString() => $"ProbeFieldsCommand {{ WorkspaceId = {WorkspaceId:D}, FieldsJson = {FieldsJson.Length} bytes }}";
}

/// <summary>The canonical field strings of a successful outcome (written by the endpoint as raw JSON values).</summary>
public sealed record ProbeFieldsResult(ImmutableArray<string> CanonicalFields)
{
    public override string ToString() => $"ProbeFieldsResult {{ Fields = {CanonicalFields.Length} }}";
}

/// <summary>The C-5 cap shared by the validator and the handler (T02/K01 obligation O-T02-3: at most 10 per response).</summary>
public static class ProbeLimits
{
    public const int MaxProblems = 10;
    public const string PathPrefix = "fields";
}

/// <summary>An active member of an active workspace with a write-capable role (else 404 / 403); like the ENT-00 probe.</summary>
public sealed class ProbeFieldsAuthorizer(IWorkspaceAccessQuery access) : IRequestAuthorizer<ProbeFieldsCommand>
{
    public async Task<AuthorizationDecision> AuthorizeAsync(ProbeFieldsCommand request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var membership = await access.FindForCurrentUserAsync(request.WorkspaceId, cancellationToken);
        if (membership is not { IsActiveMemberOfActiveWorkspace: true })
        {
            return AuthorizationDecision.Deny(Error.NotFound);
        }

        return membership.MayWrite ? AuthorizationDecision.AllowWorkspace(request.WorkspaceId) : AuthorizationDecision.Deny(Error.Forbidden);
    }
}

/// <summary>
/// The handler: parses the same bytes again with the same arguments; a value problem (InvalidRequest, for example with
/// the validator missing) is 400, a rule violation 422 (the tenant transaction rolls back); success returns the canonical
/// strings. It writes nothing (the rollback test with real tables is T02's, O-T02-8).
/// </summary>
public sealed class ProbeFieldsHandler(IRequirementFieldCodec codec, ProbeObservations observations) : ICommandHandler<ProbeFieldsCommand, ProbeFieldsResult>
{
    public Task<Result<ProbeFieldsResult>> HandleAsync(ProbeFieldsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        observations.Record("handler", command.FieldsJson);
        if (observations.CheckRetention)
        {
            observations.CheckValidatorOutcomeAtHandler();
        }

        var outcome = codec.ParseList(command.FieldsJson, ProbeLimits.PathPrefix, ProbeLimits.MaxProblems);
        if (outcome.Succeeded)
        {
            return Task.FromResult<Result<ProbeFieldsResult>>(new ProbeFieldsResult([.. outcome.Fields.Select(static f => f.CanonicalFieldJson)]));
        }

        var invalid = outcome.Problems.Where(static p => p.Class == RequirementFieldProblemClass.InvalidRequest).ToList();
        Error error = invalid.Count > 0
            ? Error.Validation([.. invalid.Select(static p => new FieldError(p.Path, p.Code))])
            : new Error(ErrorCodes.DomainValidationFailed, [.. outcome.Problems.Select(static p => new FieldError(p.Path, p.Code))]);
        return Task.FromResult<Result<ProbeFieldsResult>>(error);
    }
}

/// <summary>TM-53: a consumer-side component that receives the codec from the container (it must be the production one).</summary>
public sealed class ProbeCodecWitness(IRequirementFieldCodec codec)
{
    public IRequirementFieldCodec Codec { get; } = codec;
}

/// <summary>
/// TM-69 evidence: which buffer, offset and length the validator and the handler parsed (identity only, never content).
/// </summary>
public sealed class ProbeObservations
{
    private readonly Lock _gate = new();
    private readonly List<ProbeObservation> _seen = [];

    public void Record(string stage, ReadOnlyMemory<byte> memory)
    {
        if (!MemoryMarshal.TryGetArray(memory, out var segment) || segment.Array is null)
        {
            throw new InvalidOperationException("The fields JSON must be a slice of the request's own (array-backed) body buffer.");
        }

        lock (_gate)
        {
            _seen.Add(new ProbeObservation(stage, segment.Array, segment.Offset, segment.Count));
        }
    }

    private WeakReference? _validatorOutcome;
    private bool? _validatorOutcomeAliveAtHandler;

    /// <summary>TM-81R: the validator's outcome, held weakly (identity only).</summary>
    public void ValidatorOutcome(object outcome) => _validatorOutcome = new WeakReference(outcome);

    /// <summary>TM-81R: at the handler's checkpoint, after a full blocking collection, is the validator's outcome still reachable?</summary>
    public void CheckValidatorOutcomeAtHandler()
    {
        if (_validatorOutcome is null)
        {
            return;
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        _validatorOutcomeAliveAtHandler = _validatorOutcome.IsAlive;
    }

    public bool? ValidatorOutcomeAliveAtHandler => _validatorOutcomeAliveAtHandler;

    /// <summary>Retention checks run only when a test enables them (a full GC per request).</summary>
    public bool CheckRetention { get; set; }

    public void Clear()
    {
        _validatorOutcome = null;
        _validatorOutcomeAliveAtHandler = null;
        lock (_gate)
        {
            _seen.Clear();
        }
    }

    public IReadOnlyList<ProbeObservation> Snapshot()
    {
        lock (_gate)
        {
            return [.. _seen];
        }
    }
}

public sealed record ProbeObservation(string Stage, byte[] Array, int Offset, int Length)
{
    public override string ToString() => $"ProbeObservation {{ Stage = {Stage}, Offset = {Offset}, Length = {Length} }}";
}
