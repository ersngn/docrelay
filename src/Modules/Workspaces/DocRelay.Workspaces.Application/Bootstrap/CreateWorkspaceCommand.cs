using System.Text.Json;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.Workspaces.Domain.Workspaces;

namespace DocRelay.Workspaces.Application.Bootstrap;

/// <summary>
/// CreateWorkspace (FR-002, AUTH-04; ADR-015 §5). The body fields as received plus the request's <c>Idempotency-Key</c>. It
/// is the workspace bootstrap request: the authorizer reserves the workspace in the control plane (phase A) and the handler
/// owns phases B and C. It is deliberately not an <c>IIdempotentCommand</c>: no workspace exists for the generic store.
/// </summary>
public sealed record CreateWorkspaceCommand(string? Name, string? BillingCountry, string? Locale, string? TimeZone, string IdempotencyKey)
    : ICommand<CreatedWorkspace>, IWorkspaceBootstrapRequest
{
    public const string Operation = "CreateWorkspace";

    public const string Resource = "workspaces";

    /// <summary>The normalized name (NFC, trimmed); only valid after validation.</summary>
    public string NormalizedName => WorkspaceRules.CheckName(Name, out var normalized) == WorkspaceFieldProblem.None
        ? normalized
        : throw new InvalidOperationException("The command was not validated.");

    /// <summary>
    /// The request fingerprint of ADR-015 §5 step 2 over the canonical normalized body (fixed member order), so a retry that
    /// differs only in insignificant whitespace around the name is the same logical request.
    /// </summary>
    public byte[] Fingerprint()
    {
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new { name = NormalizedName, billingCountry = BillingCountry, locale = Locale, timeZone = TimeZone });
        return IdempotencyFingerprint.Compute(Operation, Resource, canonical, ifMatch: null);
    }

    public override string ToString() => $"{nameof(CreateWorkspaceCommand)} {{ redacted }}";
}

/// <summary>The created (or replayed) workspace as the caller may see it.</summary>
public sealed record CreatedWorkspace(WorkspaceDetails Workspace);
