namespace OneBiz.Platform.Provisioning;

/// <summary>
/// Organizations in the identity provider. One organization is one tenant: its alias is the tenant slug that
/// appears in the users' <c>organization</c> claim. Signup talks to this seam, so tests replace Keycloak with a fake.
/// </summary>
internal interface IOrganizationDirectory
{
    /// <summary>Creates an enabled organization and returns its id.</summary>
    /// <exception cref="OrganizationExistsException">An organization with this name or alias already exists.</exception>
    /// <exception cref="OrganizationDirectoryException">The identity provider rejected the request.</exception>
    Task<string> CreateAsync(string slug, string name, CancellationToken cancellationToken);

    /// <summary>
    /// Makes a user the admin of a new organization: adds the user as a member, creates the organization group
    /// <c>admins</c>, maps the realm role <c>tenant-admin</c> to it and puts the user into it. The role then reaches
    /// the user's token only inside this organization. Already being a member or a group member counts as success.
    /// </summary>
    /// <exception cref="OrganizationDirectoryException">The identity provider rejected a step; the organization is then unusable.</exception>
    Task AddAdminAsync(string organizationId, string userId, CancellationToken cancellationToken);

    /// <summary>Deletes an organization. A missing organization counts as success.</summary>
    Task DeleteAsync(string organizationId, CancellationToken cancellationToken);
}

/// <summary>The identity provider failed or answered unexpectedly. The message never contains its response body.</summary>
internal class OrganizationDirectoryException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>The organization name or alias is taken in the identity provider.</summary>
internal sealed class OrganizationExistsException(string slug)
    : OrganizationDirectoryException($"Organization '{slug}' already exists.");
