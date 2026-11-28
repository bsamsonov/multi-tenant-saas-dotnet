using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace OneBiz.Platform.Data.Tenancy;

/// <summary>
/// Sets the PostgreSQL session variable <c>app.tenant_id</c> every time EF Core opens a connection.
/// Row-level security policies read it, so the database itself filters every query to the current tenant.
/// Without a tenant the variable is cleared: policies then match no rows (fail closed), also on a pooled
/// connection that served another tenant before.
/// </summary>
public sealed class TenantConnectionInterceptor(ICurrentTenant currentTenant) : DbConnectionInterceptor
{
    public const string SettingName = "app.tenant_id";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = CreateCommand(connection);
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var command = CreateCommand(connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private DbCommand CreateCommand(DbConnection connection)
    {
        var command = connection.CreateCommand();
        // set_config(name, value, is_local=false): for the whole session, until the connection is reset.
        command.CommandText = $"SELECT set_config('{SettingName}', @tenant_id, false)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "tenant_id";
        parameter.Value = currentTenant.TenantId?.ToString() ?? string.Empty;
        command.Parameters.Add(parameter);
        return command;
    }
}
