using Microsoft.Extensions.Options;

namespace OneBiz.MigrationService;

/// <summary>
/// Static commerce store definitions configured on the migration service (one Medusa silo per seeded tenant).
/// An empty dictionary is valid and means no stores are registered on this run.
/// </summary>
internal sealed class CommerceRegistrationOptions
{
    public const string Section = "Commerce:Stores";

    public Dictionary<string, CommerceStoreOptions> Stores { get; } = new(StringComparer.Ordinal);
}

internal sealed class CommerceStoreOptions
{
    public string Url { get; set; } = string.Empty;

    public string AdminEmail { get; set; } = string.Empty;

    public string AdminPassword { get; set; } = string.Empty;

    public bool TryGetValidUri(out Uri? uri)
    {
        if (Uri.TryCreate(Url, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            uri = parsed;
            return true;
        }

        uri = null;
        return false;
    }

    public bool IsValid =>
        TryGetValidUri(out _)
        && !string.IsNullOrWhiteSpace(AdminEmail)
        && !string.IsNullOrWhiteSpace(AdminPassword);
}

internal sealed class CommerceRegistrationOptionsValidator : IValidateOptions<CommerceRegistrationOptions>
{
    public ValidateOptionsResult Validate(string? name, CommerceRegistrationOptions options)
    {
        List<string>? errors = null;
        foreach (var (slug, store) in options.Stores)
        {
            if (string.IsNullOrWhiteSpace(slug))
            {
                (errors ??= []).Add($"{CommerceRegistrationOptions.Section} contains an empty tenant slug.");
                continue;
            }

            if (store is null || !store.IsValid)
            {
                (errors ??= []).Add(
                    $"{CommerceRegistrationOptions.Section}:{slug} requires an absolute http/https Url, AdminEmail and AdminPassword.");
            }
        }

        return errors is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
