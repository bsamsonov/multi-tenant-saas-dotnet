using OneBiz.Platform.Data;

namespace OneBiz.MigrationService;

internal static class Program
{
    public static void Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);

        builder.AddServiceDefaults();

        builder.Services.AddDbContext<PlatformDbContext>(options =>
            options.UsePlatformDb(builder.Configuration.GetConnectionString("platformdb")
                ?? throw new InvalidOperationException("Connection string 'platformdb' is not configured.")));
        // Aspire adds retries on transient errors, a health check and OpenTelemetry for this DbContext.
        builder.EnrichNpgsqlDbContext<PlatformDbContext>();

        builder.Services.AddCommerceStoreRegistration(builder.Configuration);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHostedService<MigrationWorker>();
        builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddSource(MigrationWorker.ActivitySourceName));

        builder.Build().Run();
    }
}
