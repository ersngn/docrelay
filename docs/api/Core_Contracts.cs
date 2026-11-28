// DocRelay API v0.1 -- illustrative contract-first starter, NOT a compiled project.
// Requires ASP.NET Core .NET 10, FluentValidation and application interfaces implemented by host.
using System.Text.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using FluentValidation;

namespace DocRelay.Modules.Collections.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<ReviewDecision>))]
public enum ReviewDecision { [JsonStringEnumMemberName("accepted")] Accepted, [JsonStringEnumMemberName("rejected")] Rejected }
public sealed record ReviewRequest(Guid SubmissionId, ReviewDecision Decision, string? Reason);
public sealed record ReviewSubmissionCommand(Guid WorkspaceId, Guid CollectionId, Guid RequirementId,
    string IfMatch, string IdempotencyKey, ReviewRequest Request);

public sealed class ReviewSubmissionCommandValidator : AbstractValidator<ReviewSubmissionCommand>
{
    public ReviewSubmissionCommandValidator()
    {
        RuleFor(x => x.WorkspaceId).NotEmpty().WithErrorCode("VALIDATION_FAILED");
        RuleFor(x => x.CollectionId).NotEmpty().WithErrorCode("VALIDATION_FAILED");
        RuleFor(x => x.RequirementId).NotEmpty().WithErrorCode("VALIDATION_FAILED");
        RuleFor(x => x.IfMatch).NotEmpty().Must(x => x != "*").WithErrorCode("PRECONDITION_REQUIRED");
        RuleFor(x => x.IdempotencyKey).Length(16, 120).WithErrorCode("VALIDATION_FAILED");
        RuleFor(x => x.Request.SubmissionId).NotEmpty().WithErrorCode("VALIDATION_FAILED");
        RuleFor(x => x.Request.Decision).IsInEnum().WithErrorCode("VALIDATION_FAILED");
        RuleFor(x => x.Request.Reason).MaximumLength(1000).WithErrorCode("VALIDATION_FAILED");
        RuleFor(x => x.Request.Reason).Must(x => !string.IsNullOrWhiteSpace(x))
            .When(x => x.Request.Decision == ReviewDecision.Rejected)
            .WithErrorCode("REJECTION_REASON_REQUIRED");
    }
}
public sealed record GetCollectionQuery(Guid WorkspaceId, Guid CollectionId);
public sealed record ListCollectionsQuery(Guid WorkspaceId, string? Cursor, int Limit = 25,
    string? Search = null, string? Status = null, Guid? ContactId = null,
    Guid? AssigneeMembershipId = null, Guid? BatchId = null, bool? Overdue = null,
    DateTimeOffset? DueFrom = null, DateTimeOffset? DueTo = null);
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);
public sealed record FieldError(string Field, string Code, string Message);

// JSON discriminated field starter: parse into concrete field variants in production.
// JsonElement is transport only, never persist without typed schema validation.
public sealed record FieldInput(string FieldKey, string Label, string? HelpText,
    bool IsRequired, int Position, string Type, JsonElement Config);
public sealed record RequirementsReplace(IReadOnlyList<FieldInput> Fields);
public sealed class RequirementsReplaceValidator : AbstractValidator<RequirementsReplace>
{
    public RequirementsReplaceValidator()
    {
        RuleFor(x => x.Fields).NotNull().Must(x => x.Count <= 100).WithErrorCode("VALIDATION_FAILED");
        RuleFor(x => x.Fields).Must(x => x.Select(f => f.FieldKey).Distinct(StringComparer.Ordinal).Count() == x.Count)
            .WithErrorCode("DOMAIN_VALIDATION_FAILED");
        RuleFor(x => x.Fields).Must(x => x.Select(f => f.Position).Order().SequenceEqual(Enumerable.Range(0, x.Count)))
            .WithErrorCode("DOMAIN_VALIDATION_FAILED");
        RuleForEach(x => x.Fields).ChildRules(f => {
            f.RuleFor(x => x.FieldKey).Matches("^[a-z][a-z0-9_]*$").MaximumLength(80);
            f.RuleFor(x => x.Label).NotEmpty().MaximumLength(160);
            f.RuleFor(x => x.HelpText).MaximumLength(2000);
            f.RuleFor(x => x.Type).Must(x => new[]{"file","short_text","long_text","number","date","single_choice"}.Contains(x));
        });
    }
}
// Handler requirements (not implemented): current actor and scoped transaction; reauthorize
// idempotency replay before checking current ETag; lock collection then requirement; ensure
// current attempt and every file clean; write review + aggregate/slot changes + outbox atomically.
// Transport maps syntax 400, rule violations 422, state 409, stale 412, missing If-Match 428.
// Use localized error resource lookup and domain validation; do not rely solely on these examples.
