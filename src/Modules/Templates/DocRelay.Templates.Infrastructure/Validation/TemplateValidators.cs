using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Templates.Application.Templates;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Domain.RequirementFields;
using DocRelay.Templates.Domain.Templates;
using FluentValidation;
using FluentValidation.Results;

namespace DocRelay.Templates.Infrastructure.Validation;

/// <summary>Maps a C-6 violation to its stable field code.</summary>
internal static class Violations
{
    public static string Code(FieldViolation violation) => violation switch
    {
        FieldViolation.Required => FieldErrorCodes.Required,
        FieldViolation.TooShort => FieldErrorCodes.TooShort,
        FieldViolation.TooLong => FieldErrorCodes.TooLong,
        FieldViolation.OutOfRange => FieldErrorCodes.OutOfRange,
        FieldViolation.InvalidFormat => FieldErrorCodes.InvalidFormat,
        _ => FieldErrorCodes.Invalid,
    };
}

/// <summary>
/// CreateTemplate's validator (T01 §5.3 step 3; OD-T02-14; ADR-021, accepted). Runs after workspace authorization and
/// before the tenant unit of work (no connection). Order: <c>name</c>, <c>description</c>, then the codec's 400 problems at
/// most <c>10 − envelope problems</c> (O-T02-3). On success it fills the deferred fingerprint slot from its own outcome
/// (decision 4): canonical-v1 when the codec succeeded, raw-v1 when only relation (422) problems exist. Any validator
/// failure fills nothing and never reserves (decision 5). The outcome is dropped when the validator returns (O-T02-8).
/// </summary>
public sealed class CreateTemplateCommandValidator : AbstractValidator<CreateTemplateCommand>
{
    public CreateTemplateCommandValidator(IRequirementFieldCodec codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        RuleFor(static c => c).Custom((command, context) =>
        {
            var failures = 0;
            string canonicalName = "";
            string canonicalDescription = "";
            if (command.Envelope.Name is null)
            {
                Add(context, "name", FieldErrorCodes.Required, ref failures);
            }
            else if (TemplateMetadataPolicy.CheckName(command.Envelope.Name, out canonicalName) is var nameViolation && nameViolation != FieldViolation.None)
            {
                Add(context, "name", Violations.Code(nameViolation), ref failures);
            }

            if (command.Envelope.DescriptionPresent && command.Envelope.Description is { } description
                && TemplateMetadataPolicy.CheckDescription(description, out canonicalDescription) is var descriptionViolation
                && descriptionViolation != FieldViolation.None)
            {
                Add(context, "description", Violations.Code(descriptionViolation), ref failures);
            }

            var outcome = codec.ParseList(command.FieldsJson, "fields", TemplateWriter.MaxProblems - failures);
            foreach (var problem in outcome.Problems.Where(static p => p.Class == RequirementFieldProblemClass.InvalidRequest))
            {
                Add(context, problem.Path, problem.Code, ref failures);
            }

            if (failures == 0 && !command.FingerprintSlot.TryFill(Fingerprint(command, canonicalName, canonicalDescription, outcome)))
            {
                throw new InvalidOperationException("The deferred fingerprint slot was already filled (ADR-021 decision 3)."); // → 500
            }
        });
    }

    private static void Add(ValidationContext<CreateTemplateCommand> context, string path, string code, ref int failures)
    {
        context.AddFailure(new ValidationFailure(path, code) { ErrorCode = code });
        failures++;
    }

    /// <summary>ADR-021 decision 4: the exact length-prefixed inputs of both paths.</summary>
    private static byte[] Fingerprint(CreateTemplateCommand command, string name, string description, RequirementFieldListOutcome outcome)
    {
        var tag = outcome.Succeeded ? DeferredFingerprintWriter.CanonicalV1 : DeferredFingerprintWriter.RawV1;
        using var writer = new DeferredFingerprintWriter(tag);
        writer.AppendText(command.Idempotency.Operation);
        writer.AppendText(command.WorkspaceId.ToString("D"));
        writer.AppendText(command.FingerprintIfMatch);
        writer.AppendText(name);
        writer.AppendText(command.Envelope.DescriptionPresent ? description : ""); // absent and "" are the same request
        if (outcome.Succeeded)
        {
            writer.AppendInt32(outcome.Fields.Length);
            foreach (var field in outcome.Fields)
            {
                writer.AppendText(field.CanonicalFieldJson); // array order
            }
        }
        else
        {
            writer.AppendBytes(command.FieldsJson.Span); // the exact received bytes of the fields value
        }

        return writer.Finish();
    }
}

/// <summary>ReplaceTemplateFields' validator: the codec's 400 problems only (T01 §5.3 step 3).</summary>
public sealed class ReplaceTemplateFieldsCommandValidator : AbstractValidator<ReplaceTemplateFieldsCommand>
{
    public ReplaceTemplateFieldsCommandValidator(IRequirementFieldCodec codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        RuleFor(static c => c).Custom((command, context) =>
        {
            var outcome = codec.ParseList(command.FieldsJson, "fields", TemplateWriter.MaxProblems);
            foreach (var problem in outcome.Problems.Where(static p => p.Class == RequirementFieldProblemClass.InvalidRequest))
            {
                context.AddFailure(new ValidationFailure(problem.Path, problem.Code) { ErrorCode = problem.Code });
            }
        });
    }
}

/// <summary>
/// UpdateTemplateMetadata's member rules (OD-T02-14), after workspace authorization (ADR-014 A1, design §20.7): the endpoint
/// parse already checked shape, JSON types, presence and <c>minProperties: 1</c>.
/// </summary>
public sealed class UpdateTemplateMetadataCommandValidator : AbstractValidator<UpdateTemplateMetadataCommand>
{
    public UpdateTemplateMetadataCommandValidator()
    {
        RuleFor(static c => c).Custom(static (command, context) =>
        {
            if (command.NamePresent && command.Name is { } name && TemplateMetadataPolicy.CheckName(name, out _) is var n && n != FieldViolation.None)
            {
                context.AddFailure(new ValidationFailure("name", Violations.Code(n)) { ErrorCode = Violations.Code(n) });
            }

            if (command.DescriptionPresent && command.Description is { } d && TemplateMetadataPolicy.CheckDescription(d, out _) is var v && v != FieldViolation.None)
            {
                context.AddFailure(new ValidationFailure("description", Violations.Code(v)) { ErrorCode = Violations.Code(v) });
            }
        });
    }
}

/// <summary>ListTemplates' filters: <c>status</c> one of the three states; <c>search</c> 1–160 code points.</summary>
public sealed class ListTemplatesQueryValidator : AbstractValidator<ListTemplatesQuery>
{
    public ListTemplatesQueryValidator()
    {
        RuleFor(static q => q.Status).Must(static s => s is null || TemplateStatus.IsKnown(s)).WithErrorCode(FieldErrorCodes.InvalidFormat);
        RuleFor(static q => q.Search).Must(static s => s is null || s.Length > 0).WithErrorCode(FieldErrorCodes.TooShort)
            .Must(static s => s is null || RequirementFieldRules.CodePoints(s) <= TemplateMetadataPolicy.NameMaxCodePoints).WithErrorCode(FieldErrorCodes.TooLong);
    }
}
