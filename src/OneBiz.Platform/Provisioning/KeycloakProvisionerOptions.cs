namespace OneBiz.Platform.Provisioning;

/// <summary>
/// Credentials of the confidential client <c>onebiz-provisioner</c>, whose service account may manage organizations
/// through the Keycloak Admin REST API. Separate from the platform's JWT settings: validating tokens needs no secret,
/// provisioning does.
/// </summary>
internal sealed class KeycloakProvisionerOptions
{
    public const string Section = "Keycloak:Provisioner";

    /// <summary>Keycloak base URL, without <c>/realms/...</c> (the admin API lives under <c>/admin/realms/...</c>).</summary>
    public Uri? AdminUrl { get; set; }

    public string Realm { get; set; } = string.Empty;

    public string ClientId { get; set; } = "onebiz-provisioner";

    public string ClientSecret { get; set; } = string.Empty;

    public bool IsValid =>
        AdminUrl is { IsAbsoluteUri: true } url && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)
        && !string.IsNullOrWhiteSpace(Realm)
        && !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret);
}
