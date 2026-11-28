using OneBiz.Platform.Provisioning;

namespace OneBiz.Platform.Tests;

/// <summary>
/// Thread-safe stand-in for Keycloak's organization API. Records every call and lets tests inject failures.
/// </summary>
internal sealed class FakeOrganizationDirectory : IOrganizationDirectory
{
    private readonly Lock _gate = new();
    private readonly List<CreatedOrganization> _created = [];
    private readonly List<AddedMember> _addedMembers = [];
    private readonly List<string> _deleted = [];

    private Exception? _createThrows;
    private Exception? _addMemberThrows;
    private Exception? _deleteThrows;

    public Exception? CreateThrows
    {
        get { lock (_gate) return _createThrows; }
        set { lock (_gate) _createThrows = value; }
    }

    public Exception? AddMemberThrows
    {
        get { lock (_gate) return _addMemberThrows; }
        set { lock (_gate) _addMemberThrows = value; }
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

    public IReadOnlyList<AddedMember> AddedMembers
    {
        get { lock (_gate) return [.. _addedMembers]; }
    }

    public IReadOnlyList<string> Deleted
    {
        get { lock (_gate) return [.. _deleted]; }
    }

    public Task<string> CreateAsync(string slug, string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_createThrows is not null)
            {
                return Task.FromException<string>(_createThrows);
            }

            var id = Guid.NewGuid().ToString();
            _created.Add(new CreatedOrganization(id, slug, name));
            return Task.FromResult(id);
        }
    }

    public Task AddMemberAsync(string organizationId, string userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_addMemberThrows is not null)
            {
                return Task.FromException(_addMemberThrows);
            }

            _addedMembers.Add(new AddedMember(organizationId, userId));
            return Task.CompletedTask;
        }
    }

    public Task DeleteAsync(string organizationId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _deleted.Add(organizationId);
            if (_deleteThrows is not null)
            {
                return Task.FromException(_deleteThrows);
            }

            return Task.CompletedTask;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _created.Clear();
            _addedMembers.Clear();
            _deleted.Clear();
            _createThrows = null;
            _addMemberThrows = null;
            _deleteThrows = null;
        }
    }

    internal sealed record CreatedOrganization(string Id, string Slug, string Name);

    internal sealed record AddedMember(string OrganizationId, string UserId);
}
