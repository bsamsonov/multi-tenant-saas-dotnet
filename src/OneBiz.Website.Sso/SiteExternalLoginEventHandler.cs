using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using OrchardCore.Users;
using OrchardCore.Users.Handlers;
using OrchardCore.Users.Models;

namespace OneBiz.Website.Sso;

internal sealed class SiteExternalLoginEventHandler(
    UserManager<IUser> userManager,
    IOptions<IdentityOptions> identityOptions) : IExternalLoginEventHandler
{
    public const string AdministratorRole = "Administrator";
    public const string ReservedLocalAdminUserName = "site-admin";

    public async Task<string> GenerateUserName(string provider, IEnumerable<SerializableClaim> claims)
    {
        if (!string.Equals(provider, SiteSsoOptions.Scheme, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var claimList = claims as IReadOnlyCollection<SerializableClaim> ?? claims.ToArray();
        var preferredUsername = FindClaimValue(claimList, "preferred_username");
        var subject = FindClaimValue(claimList, "sub") ?? FindClaimValue(claimList, ClaimTypes.NameIdentifier);
        var allowedCharacters = identityOptions.Value.User.AllowedUserNameCharacters;

        return await GenerateUserNameAsync(
            preferredUsername,
            subject,
            allowedCharacters,
            async name => await userManager.FindByNameAsync(name) is not null);
    }

    public async Task UpdateUserAsync(UpdateUserContext context)
    {
        if (!string.Equals(context.LoginProvider, SiteSsoOptions.Scheme, StringComparison.Ordinal))
        {
            return;
        }

        if (!context.UserRoles.Contains(AdministratorRole, StringComparer.OrdinalIgnoreCase)
            && !context.RolesToAdd.Contains(AdministratorRole, StringComparer.OrdinalIgnoreCase))
        {
            context.RolesToAdd.Add(AdministratorRole);
        }

        if (context.User is User orchardUser && string.IsNullOrWhiteSpace(orchardUser.Email))
        {
            var email = FindClaimValue(context.ExternalClaims, "email")
                ?? FindClaimValue(context.ExternalClaims, ClaimTypes.Email);
            if (!string.IsNullOrWhiteSpace(email))
            {
                await userManager.SetEmailAsync(orchardUser, email);
            }
        }
    }

    internal static async Task<string> GenerateUserNameAsync(
        string? preferredUsername,
        string? subject,
        string? allowedCharacters,
        Func<string, Task<bool>> isTakenAsync)
    {
        var effectiveAllowed = string.IsNullOrEmpty(allowedCharacters)
            ? IdentityUserSettings.DefaultAllowedUserNameCharacters
            : allowedCharacters;

        var sanitized = FilterAllowedCharacters(preferredUsername, effectiveAllowed);
        if (sanitized.Length == 0)
        {
            sanitized = FilterAllowedCharacters("user", effectiveAllowed);
            if (sanitized.Length == 0)
            {
                sanitized = "u";
            }
        }

        var collidesWithLocalAdmin = string.Equals(
            sanitized,
            ReservedLocalAdminUserName,
            StringComparison.OrdinalIgnoreCase);

        if (!collidesWithLocalAdmin && !await isTakenAsync(sanitized))
        {
            return sanitized;
        }

        var separator = effectiveAllowed.Contains('-', StringComparison.Ordinal) ? "-" : string.Empty;
        var hashSuffix = ShortSubjectHash(subject);
        var suffixed = $"{sanitized}{separator}{hashSuffix}";
        if (!await isTakenAsync(suffixed))
        {
            return suffixed;
        }

        for (var attempt = 2; attempt < 100; attempt++)
        {
            var candidate = $"{suffixed}{separator}{attempt}";
            if (!await isTakenAsync(candidate))
            {
                return candidate;
            }
        }

        return suffixed;
    }

    internal static string ShortSubjectHash(string? subject)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(subject ?? string.Empty));
        return Convert.ToHexStringLower(hash)[..6];
    }

    private static string FilterAllowedCharacters(string? value, string allowedCharacters)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (allowedCharacters.Contains(ch, StringComparison.Ordinal))
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static string? FindClaimValue(IEnumerable<SerializableClaim> claims, string type) =>
        claims.FirstOrDefault(claim => string.Equals(claim.Type, type, StringComparison.Ordinal))?.Value;
}
