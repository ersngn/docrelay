using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;

namespace DocRelay.BuildingBlocks.Endpoints.Security;

/// <summary>
/// SEC-CSRF-01 startup invariant (A1v): the API must not start with antiforgery form-body token extraction enabled. The
/// options factory runs this on the effective options, after every <c>Configure</c> and <c>PostConfigure</c>, and
/// <c>ValidateOnStart</c> makes the host refuse to start. Otherwise a request without the header token and with a form
/// content type would make CSRF validation read and parse the whole form before any rejection.
/// </summary>
internal sealed class AntiforgeryHeaderOnlyOptionsValidator : IValidateOptions<AntiforgeryOptions>
{
    public ValidateOptionsResult Validate(string? name, AntiforgeryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.SuppressReadingTokenFromFormBody
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"{nameof(AntiforgeryOptions)}.{nameof(AntiforgeryOptions.SuppressReadingTokenFromFormBody)} must be true: the CSRF token is accepted from the {CsrfOptions.HeaderName} header only.");
    }
}
