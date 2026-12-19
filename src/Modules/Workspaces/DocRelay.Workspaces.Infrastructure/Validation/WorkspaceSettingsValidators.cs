using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Workspaces.Application.Workspaces;
using DocRelay.Workspaces.Domain.Workspaces;
using FluentValidation;

namespace DocRelay.Workspaces.Infrastructure.Validation;

/// <summary>
/// The UpdateWorkspace value rules (design W02 §5.5), after authorization: the same domain rules as CreateWorkspace
/// (<see cref="WorkspaceRules"/>: the name check with NFC normalization, the two locales, the pinned IANA time-zone list,
/// exact spelling). A failure is 400 <c>VALIDATION_FAILED</c> with the field's code, as for CreateWorkspace. Omitted members
/// are not checked; the HTTP edge has already rejected an explicit null, unknown members and an empty object.
/// </summary>
public sealed class UpdateWorkspaceCommandValidator : AbstractValidator<UpdateWorkspaceCommand>
{
    public UpdateWorkspaceCommandValidator()
    {
        RuleFor(static c => c.Input.Name).Custom(static (name, context) =>
        {
            if (name is null)
            {
                return;
            }

            var code = WorkspaceRules.CheckName(name, out _) switch
            {
                WorkspaceFieldProblem.None => null,
                WorkspaceFieldProblem.Required => FieldErrorCodes.Required,
                WorkspaceFieldProblem.TooLong => FieldErrorCodes.TooLong,
                _ => FieldErrorCodes.Invalid,
            };
            if (code is not null)
            {
                context.AddFailure(new FluentValidation.Results.ValidationFailure("name", code) { ErrorCode = code });
            }
        });
        RuleFor(static c => c.Input.Locale)
            .Must(static v => v is null || WorkspaceRules.IsLocale(v)).WithErrorCode(FieldErrorCodes.Invalid).OverridePropertyName("locale");
        RuleFor(static c => c.Input.TimeZone)
            .Must(static v => v is null || WorkspaceRules.IsTimeZone(v)).WithErrorCode(FieldErrorCodes.Invalid).OverridePropertyName("timeZone");
    }
}

/// <summary>
/// The UpdateWorkspaceSettings value rule: <c>defaultAccessPolicy</c> is one of the two <c>AccessPolicy</c> values (400
/// <c>VALIDATION_FAILED</c>). The reminder default's rule (only null before N02) is relational and answered by the handler
/// with 422 (OD-W02-2).
/// </summary>
public sealed class UpdateWorkspaceSettingsCommandValidator : AbstractValidator<UpdateWorkspaceSettingsCommand>
{
    public static IReadOnlySet<string> AccessPolicies { get; } = new HashSet<string>(StringComparer.Ordinal) { "link_only", "email_otp" };

    public UpdateWorkspaceSettingsCommandValidator() =>
        RuleFor(static c => c.Input.DefaultAccessPolicy)
            .Must(static v => v is null || AccessPolicies.Contains(v)).WithErrorCode(FieldErrorCodes.Invalid).OverridePropertyName("defaultAccessPolicy");
}
