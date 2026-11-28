using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Messaging;

namespace OneBiz.MigrationService;

/// <summary>
/// Applies pending migrations, seeds development data, then stops the host.
/// One process owns schema changes, so API instances never race each other migrating on startup.
/// </summary>
internal sealed partial class MigrationWorker(
    IServiceProvider services,
    IHostEnvironment environment,
    IConfiguration configuration,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<MigrationWorker> logger) : BackgroundService
{
    public const string ActivitySourceName = "OneBiz.MigrationService";
    private static readonly ActivitySource Activity = new(ActivitySourceName);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var activity = Activity.StartActivity("Migrating platform database", ActivityKind.Client);
        try
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();

            await db.Database.MigrateAsync(stoppingToken);
            LogMigrated(logger);

            // The API connects as this role. In production the login is usually managed by IaC or a DBA instead.
            if (configuration["PlatformDb:AppRolePassword"] is { Length: > 0 } appRolePassword)
            {
                await AppRoleLogin.EnableAsync(db, appRolePassword, stoppingToken);
                LogAppRole(logger, PlatformDbOptions.AppRole);
            }

            await WolverineStorage.ProvisionAsync(db, stoppingToken);

            if (environment.IsDevelopment())
            {
                await DevDataSeeder.SeedAsync(db, time, stoppingToken);
                LogSeeded(logger);
            }

            var registrar = scope.ServiceProvider.GetRequiredService<CommerceStoreRegistrar>();
            await registrar.RegisterAsync(db, stoppingToken);
        }
        catch (Exception ex)
        {
            activity?.AddException(ex);
            LogFailed(logger, ex);
            // A non-zero exit code makes Aspire mark the resource as failed, so dependants do not start.
            Environment.ExitCode = 1;
            throw;
        }
        finally
        {
            lifetime.StopApplication();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Platform database migrated")]
    private static partial void LogMigrated(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Login enabled for application role {Role}")]
    private static partial void LogAppRole(ILogger logger, string role);

    [LoggerMessage(Level = LogLevel.Information, Message = "Development data seeded")]
    private static partial void LogSeeded(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Platform database migration failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
