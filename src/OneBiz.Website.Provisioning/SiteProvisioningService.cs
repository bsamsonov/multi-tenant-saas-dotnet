using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OrchardCore.Abstractions.Setup;
using OrchardCore.Entities;
using OrchardCore.Environment.Shell;
using OrchardCore.Environment.Shell.Models;
using OrchardCore.Locking.Distributed;
using OrchardCore.Settings;
using OrchardCore.Setup.Services;

namespace OneBiz.Website.Provisioning;

internal sealed partial class SiteProvisioningService(
    IShellHost shellHost,
    IShellSettingsManager shellSettingsManager,
    ISetupService setupService,
    IDistributedLock distributedLock,
    IHttpContextAccessor httpContextAccessor,
    IServiceProvider serviceProvider,
    IConfiguration configuration,
    ILogger<SiteProvisioningService> logger)
{
    public const string StorefrontRecipeName = "OneBizStorefront";
    private const string SiteNameSettingKey = "OneBizSiteName";
    private const string AdminUsername = "site-admin";
    private const string SiteTimeZone = "UTC";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LockExpiration = TimeSpan.FromMinutes(5);

    public async Task<SitePutOutcome> ApplyAsync(
        string slug,
        string name,
        bool enabled,
        ValidatedCommerce? commerce)
    {
        var (locker, isLocked) = await distributedLock.TryAcquireLockAsync(
            "onebiz-site:" + slug, LockTimeout, LockExpiration);
        if (!isLocked)
        {
            LogLockNotAcquired(logger, slug);
            return SitePutOutcome.Busy();
        }

        await using var _ = locker;

        await shellHost.InitializeAsync();
        var shellName = SiteValidation.ShellNameForSlug(slug);
        var exists = shellHost.TryGetSettings(shellName, out var shellSettings);

        if (!exists || shellSettings is null)
        {
            if (!enabled)
            {
                return SitePutOutcome.Ok(new SiteProvisioningResponse(slug, name, "absent", Created: false));
            }

            var createdSettings = await CreateShellSettingsAsync(slug, shellName, name);
            var setupFailure = await RunSetupAsync(slug, createdSettings, name);
            if (setupFailure is { } failure)
            {
                return failure;
            }

            await ApplySiteSettingsAsync(shellName, name, commerce);
            LogSiteCreated(logger, slug, shellName);
            return SitePutOutcome.Ok(new SiteProvisioningResponse(slug, name, "running", Created: true));
        }

        if (shellSettings.IsUninitialized())
        {
            if (!enabled)
            {
                return SitePutOutcome.Ok(new SiteProvisioningResponse(slug, ReadFallbackName(shellSettings, name), "disabled", Created: false));
            }

            var setupFailure = await RunSetupAsync(slug, shellSettings, name);
            if (setupFailure is { } failure)
            {
                return failure;
            }

            await ApplySiteSettingsAsync(shellName, name, commerce);
            LogSiteCreated(logger, slug, shellName);
            return SitePutOutcome.Ok(new SiteProvisioningResponse(slug, name, "running", Created: true));
        }

        if (!enabled)
        {
            if (shellSettings.IsRunning())
            {
                var current = await ReadRunningSiteAsync(shellName);
                var preservedName = current?.Name ?? ReadFallbackName(shellSettings, name);
                shellSettings[SiteNameSettingKey] = preservedName;
                await shellHost.UpdateShellSettingsAsync(shellSettings.AsDisabled());
                LogSiteDisabled(logger, slug, shellName);
                return SitePutOutcome.Ok(new SiteProvisioningResponse(slug, preservedName, "disabled", Created: false));
            }

            var lastKnownName = ReadFallbackName(shellSettings, name);
            return SitePutOutcome.Ok(new SiteProvisioningResponse(slug, lastKnownName, "disabled", Created: false));
        }

        if (shellSettings.IsDisabled())
        {
            await shellHost.UpdateShellSettingsAsync(shellSettings.AsRunning());
            LogSiteEnabled(logger, slug, shellName);
        }

        await ApplySiteSettingsAsync(shellName, name, commerce);
        return SitePutOutcome.Ok(new SiteProvisioningResponse(slug, name, "running", Created: false));
    }

    public async Task<SiteStatusResponse?> GetAsync(string slug)
    {
        if (!SiteValidation.IsValidSlug(slug))
        {
            return null;
        }

        await shellHost.InitializeAsync();
        var shellName = SiteValidation.ShellNameForSlug(slug);
        if (!shellHost.TryGetSettings(shellName, out var shellSettings) || shellSettings is null)
        {
            return null;
        }

        var state = MapState(shellSettings.State);
        if (shellSettings.IsRunning())
        {
            var running = await ReadRunningSiteAsync(shellName);
            if (running is not null)
            {
                return new SiteStatusResponse(slug, running.Name, state, running.Commerce);
            }
        }

        // Disabled (or uninitialized) Orchard shells do not activate tenant database/settings services,
        // so return the last recorded site name from shell settings and commerce: null.
        return new SiteStatusResponse(slug, ReadFallbackName(shellSettings, slug), state, Commerce: null);
    }

    private async Task<ShellSettings> CreateShellSettingsAsync(string slug, string shellName, string siteName)
    {
        var (databaseProvider, connectionString, schema) = ResolveDatabaseSettings();
        var tablePrefix = SiteValidation.TablePrefixForSlug(slug);

        var settings = shellSettingsManager.CreateDefaultSettings();
        settings.Name = shellName;
        settings.RequestUrlPrefix = slug;
        settings.AsUninitialized();
        settings["DatabaseProvider"] = databaseProvider;
        settings["ConnectionString"] = connectionString;
        settings["TablePrefix"] = tablePrefix;
        if (!string.IsNullOrEmpty(schema))
        {
            settings["Schema"] = schema;
        }

        settings[SiteNameSettingKey] = siteName;
        await shellHost.UpdateShellSettingsAsync(settings);
        return settings;
    }

    private async Task<SitePutOutcome?> RunSetupAsync(string slug, ShellSettings shellSettings, string siteName)
    {
        var (databaseProvider, connectionString, schema) = ResolveDatabaseSettings();
        var tablePrefix = shellSettings["TablePrefix"] ?? SiteValidation.TablePrefixForSlug(slug);

        var recipes = await setupService.GetSetupRecipesAsync();
        var recipe = recipes.FirstOrDefault(r =>
            string.Equals(r.Name, StorefrontRecipeName, StringComparison.OrdinalIgnoreCase));
        if (recipe is null)
        {
            LogRecipeMissing(logger, StorefrontRecipeName, slug);
            return SitePutOutcome.Failure();
        }

        var setupContext = new SetupContext
        {
            ShellSettings = shellSettings,
            Recipe = recipe,
            Errors = new Dictionary<string, string>(StringComparer.Ordinal),
        };
        setupContext.Properties[SetupConstants.SiteName] = siteName;
        setupContext.Properties[SetupConstants.AdminUsername] = AdminUsername;
        setupContext.Properties[SetupConstants.AdminEmail] = $"{AdminUsername}@{slug}.sites.onebiz.test";
        setupContext.Properties[SetupConstants.AdminPassword] = GenerateAdminPassword();
        setupContext.Properties[SetupConstants.SiteTimeZone] = SiteTimeZone;
        setupContext.Properties[SetupConstants.DatabaseProvider] = databaseProvider;
        setupContext.Properties[SetupConstants.DatabaseConnectionString] = connectionString;
        setupContext.Properties[SetupConstants.DatabaseTablePrefix] = tablePrefix;
        if (!string.IsNullOrEmpty(schema))
        {
            setupContext.Properties[SetupConstants.DatabaseSchema] = schema;
        }

        // Isolate SetupService from the calling PUT request's HttpContext so setup does not depend on
        // or mutate any HttpContext feature of the incoming provisioning call.
        var previousHttpContext = httpContextAccessor.HttpContext;
        httpContextAccessor.HttpContext = new DefaultHttpContext
        {
            RequestServices = serviceProvider,
        };
        try
        {
            await setupService.SetupAsync(setupContext);
        }
        catch (Exception exception)
        {
            LogSetupException(logger, exception, slug, shellSettings.Name);
            return SitePutOutcome.Failure();
        }
        finally
        {
            httpContextAccessor.HttpContext = previousHttpContext;
        }

        if (setupContext.Errors.Count > 0)
        {
            var summary = string.Join("; ", setupContext.Errors.Select(e => $"{e.Key}: {e.Value}"));
            LogSetupFailed(logger, slug, shellSettings.Name, summary);
            return SitePutOutcome.Failure();
        }

        return null;
    }

    private async Task ApplySiteSettingsAsync(string shellName, string siteName, ValidatedCommerce? commerce)
    {
        var shellScope = await shellHost.GetScopeAsync(shellName);
        await shellScope.UsingAsync(async scope =>
        {
            var siteService = scope.ServiceProvider.GetRequiredService<ISiteService>();
            var site = await siteService.LoadSiteSettingsAsync();

            var changed = false;
            if (!string.Equals(site.SiteName, siteName, StringComparison.Ordinal))
            {
                site.SiteName = siteName;
                changed = true;
            }

            var hasExistingCommerce = site.TryGet<OneBizCommerceSettings>(out var existingCommerce);

            if (commerce is null)
            {
                if (hasExistingCommerce)
                {
                    site.Properties.Remove(nameof(OneBizCommerceSettings));
                    changed = true;
                }
            }
            else if (!hasExistingCommerce
                || existingCommerce is null
                || !string.Equals(existingCommerce.StoreUrl, commerce.StoreUrl, StringComparison.Ordinal)
                || !string.Equals(existingCommerce.PublishableKey, commerce.PublishableKey, StringComparison.Ordinal))
            {
                site.Put(new OneBizCommerceSettings
                {
                    StoreUrl = commerce.StoreUrl,
                    PublishableKey = commerce.PublishableKey,
                });
                changed = true;
            }

            if (changed)
            {
                await siteService.UpdateSiteSettingsAsync(site);
            }
        });
    }

    private async Task<RunningSiteSnapshot?> ReadRunningSiteAsync(string shellName)
    {
        RunningSiteSnapshot? snapshot = null;
        var shellScope = await shellHost.GetScopeAsync(shellName);
        await shellScope.UsingAsync(async scope =>
        {
            var siteService = scope.ServiceProvider.GetService<ISiteService>();
            if (siteService is null)
            {
                return;
            }

            var site = await siteService.GetSiteSettingsAsync();
            SiteCommerceDto? commerce = null;
            if (site.TryGet<OneBizCommerceSettings>(out var stored)
                && stored is not null
                && (!string.IsNullOrEmpty(stored.StoreUrl) || !string.IsNullOrEmpty(stored.PublishableKey)))
            {
                commerce = new SiteCommerceDto(stored.StoreUrl, stored.PublishableKey);
            }

            snapshot = new RunningSiteSnapshot(site.SiteName ?? string.Empty, commerce);
        });
        return snapshot;
    }

    private (string DatabaseProvider, string ConnectionString, string? Schema) ResolveDatabaseSettings()
    {
        var defaultSettings = shellHost.GetSettings(ShellSettings.DefaultShellName);
        var provider = defaultSettings["DatabaseProvider"]
            ?? configuration["OrchardCore:DatabaseProvider"]
            ?? throw new InvalidOperationException("Default tenant DatabaseProvider is not configured.");
        var connectionString = defaultSettings["ConnectionString"]
            ?? configuration["OrchardCore:ConnectionString"]
            ?? configuration.GetConnectionString("websitedb")
            ?? throw new InvalidOperationException("Default tenant ConnectionString is not configured.");
        var schema = defaultSettings["Schema"];
        return (provider, connectionString, schema);
    }

    private static string ReadFallbackName(ShellSettings settings, string fallback)
    {
        var stored = settings[SiteNameSettingKey];
        return string.IsNullOrWhiteSpace(stored) ? fallback : stored;
    }

    private static string MapState(TenantState state) => state switch
    {
        TenantState.Running => "running",
        TenantState.Disabled => "disabled",
        _ => "disabled",
    };

    /// <summary>
    /// Random password meeting ASP.NET Identity's default complexity policy (length, upper, lower, digit, symbol).
    /// Never stored or logged; local admin login is replaced by SSO in the next step.
    /// </summary>
    private static string GenerateAdminPassword()
    {
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string digits = "23456789";
        const string specials = "!@#$%^&*()-_=+";
        const string all = lower + upper + digits + specials;

        Span<char> chars = stackalloc char[32];
        chars[0] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        chars[1] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        chars[3] = specials[RandomNumberGenerator.GetInt32(specials.Length)];
        for (var i = 4; i < chars.Length; i++)
        {
            chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        }

        for (var i = chars.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Provisioned website tenant {Slug} (shell {ShellName}).")]
    private static partial void LogSiteCreated(ILogger logger, string slug, string shellName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Disabled website tenant {Slug} (shell {ShellName}).")]
    private static partial void LogSiteDisabled(ILogger logger, string slug, string shellName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Re-enabled website tenant {Slug} (shell {ShellName}).")]
    private static partial void LogSiteEnabled(ILogger logger, string slug, string shellName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not acquire provisioning lock for tenant {Slug}.")]
    private static partial void LogLockNotAcquired(ILogger logger, string slug);

    [LoggerMessage(Level = LogLevel.Error, Message = "Setup recipe {RecipeName} was not found while provisioning tenant {Slug}.")]
    private static partial void LogRecipeMissing(ILogger logger, string recipeName, string slug);

    [LoggerMessage(Level = LogLevel.Error, Message = "Orchard setup failed for tenant {Slug} (shell {ShellName}): {Errors}")]
    private static partial void LogSetupFailed(ILogger logger, string slug, string shellName, string errors);

    [LoggerMessage(Level = LogLevel.Error, Message = "Orchard setup threw an unexpected exception for tenant {Slug} (shell {ShellName}).")]
    private static partial void LogSetupException(ILogger logger, Exception exception, string slug, string shellName);

    private sealed record RunningSiteSnapshot(string Name, SiteCommerceDto? Commerce);
}

internal readonly record struct SitePutOutcome(
    SiteProvisioningResponse? Response,
    bool IsBusy,
    bool IsFailure)
{
    public static SitePutOutcome Ok(SiteProvisioningResponse response) => new(response, IsBusy: false, IsFailure: false);

    public static SitePutOutcome Busy() => new(null, IsBusy: true, IsFailure: false);

    public static SitePutOutcome Failure() => new(null, IsBusy: false, IsFailure: true);
}
