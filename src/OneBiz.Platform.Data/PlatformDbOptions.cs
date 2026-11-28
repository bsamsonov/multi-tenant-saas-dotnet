using Microsoft.EntityFrameworkCore;

namespace OneBiz.Platform.Data;

public static class PlatformDbOptions
{
    /// <summary>The one place that decides provider settings, so the API, the migration service,
    /// the design-time factory and the tests build the same model.</summary>
    public static DbContextOptionsBuilder UsePlatformDb(this DbContextOptionsBuilder options, string connectionString) =>
        options
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention();
}
