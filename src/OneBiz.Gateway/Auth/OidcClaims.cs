namespace OneBiz.Gateway.Auth;

/// <summary>Claim names used as-is from Keycloak tokens (inbound claim mapping is off).</summary>
internal static class OidcClaims
{
    public const string Subject = "sub";
    public const string SessionId = "sid";
    public const string Email = "email";
    public const string EmailVerified = "email_verified";
    public const string GivenName = "given_name";
    public const string FamilyName = "family_name";
}
