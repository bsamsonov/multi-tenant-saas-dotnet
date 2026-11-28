using JasperFx;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;

namespace OneBiz.Platform.Data.Messaging;

/// <summary>Provisions message storage with owner credentials before the DDL-free API starts.</summary>
public static class WolverineStorage
{
    public const string Schema = "wolverine";

    public static async Task ProvisionAsync(PlatformDbContext db, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var dataSource = NpgsqlDataSource.Create(db.Database.GetConnectionString()!);
        // Build only the container. Resolving the store through DI avoids starting any listeners or agents.
        var builder = new HostBuilder().UseWolverine(options => options
            .PersistMessagesWithPostgresql(dataSource, Schema));
        using var host = builder.Build();
        var store = host.Services.GetRequiredService<IMessageStore>();
        await store.Admin.MigrateAsync(AutoCreate.CreateOrUpdate);

        await db.Database.ExecuteSqlRawAsync(
            $"""
            GRANT USAGE ON SCHEMA {Schema} TO {PlatformDbOptions.AppRole};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {Schema} TO {PlatformDbOptions.AppRole};
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA {Schema} TO {PlatformDbOptions.AppRole};
            """,
            cancellationToken);
    }
}
