using OneBiz.MigrationService;
using OneBiz.Platform.Data;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddDbContext<PlatformDbContext>(options =>
    options.UsePlatformDb(builder.Configuration.GetConnectionString("platformdb")
        ?? throw new InvalidOperationException("Connection string 'platformdb' is not configured.")));
// Aspire adds retries on transient errors, a health check and OpenTelemetry for this DbContext.
builder.EnrichNpgsqlDbContext<PlatformDbContext>();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHostedService<MigrationWorker>();
builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddSource(MigrationWorker.ActivitySourceName));

builder.Build().Run();
