using Microsoft.EntityFrameworkCore;

namespace OneBiz.Platform.Data;

/// <summary>
/// Gives the application role a login and a password. Run by the migration service with owner rights.
/// The password travels as a bind parameter into a session-local function, so it never appears in SQL text
/// (and therefore not in EF Core or PostgreSQL statement logs).
/// </summary>
public static class AppRoleLogin
{
    public static async Task EnableAsync(PlatformDbContext db, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        // pg_temp functions live only in this session: both statements must share one connection. The whole
        // sequence is one unit for the retrying execution strategy, so a retry starts over on a fresh session
        // instead of calling the function on a connection that never created it.
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await db.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                await db.Database.ExecuteSqlRawAsync(
                    $"""
                    CREATE OR REPLACE FUNCTION pg_temp.onebiz_set_app_password(p text) RETURNS void
                    LANGUAGE plpgsql AS $$
                    BEGIN
                        EXECUTE format('ALTER ROLE {PlatformDbOptions.AppRole} WITH LOGIN PASSWORD %L', p);
                    END $$;
                    """,
                    cancellationToken);
                await db.Database.ExecuteSqlAsync($"SELECT pg_temp.onebiz_set_app_password({password})", cancellationToken);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        });
    }
}
