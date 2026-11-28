using Microsoft.Extensions.Options;
using MimeKit;

namespace OneBiz.Platform.Notifications;

/// <summary>
/// Sender identity and gateway base URL for operational emails sent to tenant owners.
/// </summary>
internal sealed class NotificationOptions
{
    public const string Section = "Notifications";

    public string From { get; set; } = "OneBiz <no-reply@onebiz.test>";

    /// <summary>Public gateway origin used to build links back into the commerce admin UI.</summary>
    public string AppBaseUrl { get; set; } = "https://localhost:7008";
}

/// <summary>
/// Validates <see cref="NotificationOptions"/> at startup so a malformed sender address or gateway URL
/// fails fast instead of dead-lettering every order email.
/// </summary>
internal sealed class NotificationOptionsValidator : IValidateOptions<NotificationOptions>
{
    public ValidateOptionsResult Validate(string? name, NotificationOptions options)
    {
        List<string>? errors = null;

        if (string.IsNullOrWhiteSpace(options.From) || !MailboxAddress.TryParse(options.From, out _))
        {
            (errors ??= []).Add($"{NotificationOptions.Section}:From must be a valid email address.");
        }

        if (!Uri.TryCreate(options.AppBaseUrl, UriKind.Absolute, out var baseUrl)
            || (baseUrl.Scheme != Uri.UriSchemeHttp && baseUrl.Scheme != Uri.UriSchemeHttps))
        {
            (errors ??= []).Add($"{NotificationOptions.Section}:AppBaseUrl must be an absolute HTTP or HTTPS URI.");
        }

        return errors is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
