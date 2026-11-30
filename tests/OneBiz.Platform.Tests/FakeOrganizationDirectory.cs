using OneBiz.Platform.Provisioning;

namespace OneBiz.Platform.Tests;

/// <summary>
/// Thread-safe stand-in for Keycloak's organization API. Records every call and lets tests inject failures.
/// With a <see cref="Backend"/> it records the same calls and forwards them, so a test can run the real
/// <see cref="KeycloakOrganizations"/> client against <see cref="FakeKeycloak"/> behind the signup endpoint.
/// </summary>
internal sealed class FakeOrganizationDirectory : IOrganizationDirectory
{
    private readonly Lock _gate = new();
    private readonly List<CreatedOrganization> _created = [];
    private readonly List<AddedAdmin> _addedAdmins = [];
    private readonly List<string> _deleted = [];

    private IOrganizationDirectory? _backend;
    private Exception? _createThrows;
    private Exception? _addAdminThrows;
    private Exception? _deleteThrows;

    public IOrganizationDirectory? Backend
    {
        get { lock (_gate) return _backend; }
        set { lock (_gate) _backend = value; }
    }

    public Exception? CreateThrows
    {
        get { lock (_gate) return _createThrows; }
        set { lock (_gate) _createThrows = value; }
    }

    public Exception? AddAdminThrows
    {
        get { lock (_gate) return _addAdminThrows; }
        set { lock (_gate) _addAdminThrows = value; }
    }

    public Exception? DeleteThrows
    {
        get { lock (_gate) return _deleteThrows; }
        set { lock (_gate) _deleteThrows = value; }
    }

    public IReadOnlyList<CreatedOrganization> Created
    {
        get { lock (_gate) return [.. _created]; }
    }

    public IReadOnlyList<AddedAdmin> AddedAdmins
    {
        get { lock (_gate) return [.. _addedAdmins]; }
    }

    public IReadOnlyList<string> Deleted
    {
        get { lock (_gate) return [.. _deleted]; }
    }

    public async Task<string> CreateAsync(string slug, string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IOrganizationDirectory? backend;
        lock (_gate)
        {
            if (_createThrows is not null)
            {
                throw _createThrows;
            }

            backend = _backend;
        }

        var id = backend is null ? Guid.NewGuid().ToString() : await backend.CreateAsync(slug, name, cancellationToken);
        lock (_gate)
        {
            _created.Add(new CreatedOrganization(id, slug, name));
        }

        return id;
    }

    public async Task AddAdminAsync(string organizationId, string userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IOrganizationDirectory? backend;
        lock (_gate)
        {
            if (_addAdminThrows is not null)
            {
                throw _addAdminThrows;
            }

            backend = _backend;
        }

        if (backend is not null)
        {
            await backend.AddAdminAsync(organizationId, userId, cancellationToken);
        }

        lock (_gate)
        {
            _addedAdmins.Add(new AddedAdmin(organizationId, userId));
        }
    }

    public async Task DeleteAsync(string organizationId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IOrganizationDirectory? backend;
        lock (_gate)
        {
            _deleted.Add(organizationId);
            if (_deleteThrows is not null)
            {
                throw _deleteThrows;
            }

            backend = _backend;
        }

        if (backend is not null)
        {
            await backend.DeleteAsync(organizationId, cancellationToken);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _created.Clear();
            _addedAdmins.Clear();
            _deleted.Clear();
            _backend = null;
            _createThrows = null;
            _addAdminThrows = null;
            _deleteThrows = null;
        }
    }

    internal sealed record CreatedOrganization(string Id, string Slug, string Name);

    internal sealed record AddedAdmin(string OrganizationId, string UserId);
}
