using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Workspaces.Application.Bootstrap;
using DocRelay.Workspaces.Domain.Workspaces;
using FluentValidation;

namespace DocRelay.Workspaces.Infrastructure.Validation;

/// <summary>
/// The CreateWorkspace request rules (FR-002; owner decision D-5). The rules themselves are domain policy
/// (<see cref="WorkspaceRules"/>); this adapter only maps them to stable field codes. The bootstrap authorizer runs it
/// before any reservation is written (ADR-015 A9 R2); the pipeline's validation stage runs it again (no-op).
/// </summary>
public sealed class CreateWorkspaceCommandValidator : AbstractValidator<CreateWorkspaceCommand>
{
    public CreateWorkspaceCommandValidator()
    {
        RuleFor(static c => c.Name).Custom(static (name, context) =>
        {
            var code = WorkspaceRules.CheckName(name, out _) switch
            {
                WorkspaceFieldProblem.None => null,
                WorkspaceFieldProblem.Required => FieldErrorCodes.Required,
                WorkspaceFieldProblem.TooLong => FieldErrorCodes.TooLong,
                _ => FieldErrorCodes.Invalid,
            };
            if (code is not null)
            {
                context.AddFailure(new FluentValidation.Results.ValidationFailure(nameof(CreateWorkspaceCommand.Name), code) { ErrorCode = code });
            }
        });
        RuleFor(static c => c.BillingCountry).Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .Must(WorkspaceRules.IsCountry).WithErrorCode(FieldErrorCodes.Invalid);
        RuleFor(static c => c.Locale).Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .Must(WorkspaceRules.IsLocale).WithErrorCode(FieldErrorCodes.Invalid);
        RuleFor(static c => c.TimeZone).Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .Must(WorkspaceRules.IsTimeZone).WithErrorCode(FieldErrorCodes.Invalid);
    }
}
