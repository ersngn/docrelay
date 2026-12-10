using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Contacts.Application.Contacts;
using DocRelay.Contacts.Domain.Contacts;
using FluentValidation;
using FluentValidation.Results;

namespace DocRelay.Contacts.Infrastructure.Validation;

/// <summary>
/// The C01 field rules (criterion 1; D01, D14; design §5.10). The rules are domain policy (<see cref="ContactRules"/>,
/// <see cref="ContactSearch"/>); these adapters only map them to stable field codes. Every failure here is 400
/// <c>VALIDATION_FAILED</c>; C01 has no 422 rule (the published 422 stays reserved).
/// </summary>
internal static class ContactFieldCodes
{
    public static string? For(ContactFieldProblem problem) => problem switch
    {
        ContactFieldProblem.None => null,
        ContactFieldProblem.Required => FieldErrorCodes.Required,
        ContactFieldProblem.TooLong => FieldErrorCodes.TooLong,
        _ => FieldErrorCodes.Invalid,
    };

    public static void Add<T>(ValidationContext<T> context, string field, string? code)
    {
        if (code is not null)
        {
            context.AddFailure(new ValidationFailure(field, code) { ErrorCode = code });
        }
    }

    public static void Type<T>(ValidationContext<T> context, string? type, bool required)
    {
        if (type is null)
        {
            Add(context, "type", required ? FieldErrorCodes.Required : null);
        }
        else if (!ContactRules.IsType(type))
        {
            Add(context, "type", FieldErrorCodes.Invalid);
        }
    }

    public static void Locale<T>(ValidationContext<T> context, string? locale, bool required)
    {
        if (locale is null)
        {
            Add(context, "locale", required ? FieldErrorCodes.Required : null);
        }
        else if (!ContactRules.IsLocale(locale))
        {
            Add(context, "locale", FieldErrorCodes.Invalid);
        }
    }
}

public sealed class CreateContactCommandValidator : AbstractValidator<CreateContactCommand>
{
    public CreateContactCommandValidator()
    {
        RuleFor(static c => c.Input).Custom(static (input, context) =>
        {
            ContactFieldCodes.Type(context, input.Type, required: true);
            ContactFieldCodes.Add(context, "displayName", ContactFieldCodes.For(ContactRules.CheckDisplayName(input.DisplayName, out _)));
            ContactFieldCodes.Add(context, "email", ContactFieldCodes.For(ContactRules.CheckEmail(input.Email, out _)));
            ContactFieldCodes.Locale(context, input.Locale, required: true);
            if (input.ExternalRef is not null)
            {
                ContactFieldCodes.Add(context, "externalRef", ContactFieldCodes.For(ContactRules.CheckExternalRef(input.ExternalRef, out _)));
            }
        });
    }
}

public sealed class UpdateContactCommandValidator : AbstractValidator<UpdateContactCommand>
{
    public UpdateContactCommandValidator()
    {
        RuleFor(static c => c.Input).Custom(static (input, context) =>
        {
            if (input.IsEmpty)
            {
                ContactFieldCodes.Add(context, "body", FieldErrorCodes.Required); // minProperties: 1
                return;
            }

            ContactFieldCodes.Type(context, input.Type, required: false);
            if (input.DisplayName is not null)
            {
                ContactFieldCodes.Add(context, "displayName", ContactFieldCodes.For(ContactRules.CheckDisplayName(input.DisplayName, out _)));
            }

            if (input.Email is not null)
            {
                ContactFieldCodes.Add(context, "email", ContactFieldCodes.For(ContactRules.CheckEmail(input.Email, out _)));
            }

            ContactFieldCodes.Locale(context, input.Locale, required: false);
            if (input.ExternalRefPresent && input.ExternalRef is { } value)
            {
                ContactFieldCodes.Add(context, "externalRef", ContactFieldCodes.For(ContactRules.CheckExternalRef(value, out _)));
            }
        });
    }
}

public sealed class ListContactsQueryValidator : AbstractValidator<ListContactsQuery>
{
    public ListContactsQueryValidator()
    {
        RuleFor(static q => q).Custom(static (query, context) =>
        {
            if (query.Search is not null)
            {
                ContactFieldCodes.Add(context, "search", ContactSearch.Check(query.Search) switch
                {
                    ContactSearch.SearchProblem.None => null,
                    ContactSearch.SearchProblem.Required => FieldErrorCodes.Required,
                    ContactSearch.SearchProblem.TooLong => FieldErrorCodes.TooLong,
                    ContactSearch.SearchProblem.Invalid => FieldErrorCodes.Invalid,
                    _ => FieldErrorCodes.Invalid,
                });
            }

            if (!ContactSearch.TryArchived(query.Archived, out _))
            {
                ContactFieldCodes.Add(context, "archived", FieldErrorCodes.InvalidFormat);
            }

            if (!ContactSearch.TryGroupId(query.GroupId, out _))
            {
                ContactFieldCodes.Add(context, "groupId", FieldErrorCodes.InvalidFormat);
            }
        });
    }
}
