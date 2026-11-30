using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OneBiz.Contracts;
using OrchardCore.Abstractions.Setup;
using OrchardCore.Data;
using OrchardCore.Entities;
using OrchardCore.Environment.Shell;
using OrchardCore.Environment.Shell.Models;
using OrchardCore.Locking.Distributed;
using OrchardCore.Settings;
using OrchardCore.Setup.Services;
using OrchardCore.Users.Models;

namespace OneBiz.Website.Provisioning;

internal interface ITablePrefixGenerator
{
    string Next(string? avoid = null);
}

internal sealed class RandomTablePrefixGenerator : ITablePrefixGenerator
{
    public string Next(string? avoid = null) => SiteProvisioningService.GenerateTablePrefix(avoid);
}

internal sealed partial class SiteProvisioningService(
    IShellHost shellHost,
    IShellSettingsManager shellSettingsManager,
    ISetupService setupService,
    IDbConnectionValidator dbConnectionValidator,
    ITablePrefixGenerator tablePrefixGenerator,
    IDistributedLock distributedLock,
    IHttpContextAccessor httpContextAccessor,
    IServiceProvider serviceProvider,
    IConfiguration configuration,
    IDemoShopRunner demoShopRunner,
    ILogger<SiteProvisioningService> logger)
{
    public const string StorefrontRecipeName = "OneBizStorefront";
    public const string SsoFeatureId = "OneBiz.Website.Sso";
    public const string StorefrontFeatureId = "OneBiz.Website.Storefront";
    public const string DemoShopSitesConfigKey = "OneBiz:DemoShop:Sites";
    public const string ExternalAuthenticationFeatureId = "OrchardCore.Users.ExternalAuthentication";
    public const string SitesDomainConfigKey = "OneBiz:Sites:Domain";
    private const string SiteNameSettingKey = "OneBizSiteName";
    private const string AdminUsername = "site-admin";
    private const string SiteTimeZone = "UTC";
    private const int MaxPrefixAllocationAttempts = 3;
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LockExpiration = TimeSpan.FromMinutes(5);

    private readonly string _sitesDomain = SiteHosts.NormalizeDomain(
        configuration[SitesDomainConfigKey], SitesDomainConfigKey);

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

            var (createdSettings, prefixFailure) = await CreateShellSettingsAsync(slug, shellName, name);
            if (prefixFailure is { } allocationFailure)
            {
                return allocationFailure;
            }

            var setupFailure = await RunSetupAsync(slug, createdSettings!, name);
            if (setupFailure is { } failure)
            {
                return failure;
            }

            await EnsureSsoFeaturesEnabledAsync(shellName);
            await EnsureStorefrontFeatureEnabledAsync(shellName);
            await ApplySiteSettingsAsync(shellName, name, commerce);
            await TryApplyDemoShopAsync(slug, shellName);
            LogSiteCreated(logger, slug, shellName);
            return SitePutOutcome.Ok(new SiteProvisioningResponse(slug, name, "running", Created: true));
        }

        await EnsureHostBasedAsync(slug, shellSettings);

        if (shellSettings.IsUninitialized())
        {
            if (!enabled)
            {
                return SitePutOutcome.Ok(new SiteProvisioningResponse(slug, ReadFallbackName(shellSettings, name), "disabled", Created: false));
            }

            var prefixFailure = await RotatePrefixForRetryAsync(slug, shellSettings, name);
            if (prefixFailure is { } allocationFailure)
            {
                return allocationFailure;
            }

            var setupFailure = await RunSetupAsync(slug, shellSettings, name);
            if (setupFailure is { } failure)
            {
                return failure;
            }

            await EnsureSsoFeaturesEnabledAsync(shellName);
            await EnsureStorefrontFeatureEnabledAsync(shellName);
            await ApplySiteSettingsAsync(shellName, name, commerce);
            await TryApplyDemoShopAsync(slug, shellName);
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

        await EnsureSsoFeaturesEnabledAsync(shellName);
        await EnsureStorefrontFeatureEnabledAsync(shellName);
        await ApplySiteSettingsAsync(shellName, name, commerce);
        await TryApplyDemoShopAsync(slug, shellName);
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

    /// <summary>
    /// A site is served at the root of its own host <c>{slug}.{domain}</c> (its own browser origin), not under a URL prefix.
    /// The slug is stored explicitly because it can no longer be read back from the prefix.
    /// </summary>
    private void ApplySiteHost(ShellSettings settings, string slug)
    {
        settings.RequestUrlHost = SiteHosts.HostFor(slug, _sitesDomain);
        settings.RequestUrlPrefix = string.Empty;
        settings[SiteHosts.SlugSettingKey] = slug;
    }

    /// <summary>
    /// Moves a shell created with the slug as URL prefix to its own host and reloads it. Only the shell settings change;
    /// the site's database, content and tenant admin are untouched.
    /// </summary>
    private async Task EnsureHostBasedAsync(string slug, ShellSettings settings)
    {
        var host = SiteHosts.HostFor(slug, _sitesDomain);
        if (string.Equals(settings.RequestUrlHost, host, StringComparison.Ordinal)
            && string.IsNullOrEmpty(settings.RequestUrlPrefix)
            && string.Equals(settings[SiteHosts.SlugSettingKey], slug, StringComparison.Ordinal))
        {
            return;
        }

        var previousPrefix = settings.RequestUrlPrefix;
        ApplySiteHost(settings, slug);
        await shellHost.UpdateShellSettingsAsync(settings);
        LogSiteMovedToHost(logger, slug, settings.Name, host, previousPrefix ?? string.Empty);
    }

    private async Task<(ShellSettings? Settings, SitePutOutcome? Failure)> CreateShellSettingsAsync(
        string slug,
        string shellName,
        string siteName)
    {
        var (databaseProvider, connectionString, schema) = ResolveDatabaseSettings();
        var tablePrefix = await TryAllocateTablePrefixAsync(
            slug, shellName, databaseProvider, connectionString, schema);
        if (tablePrefix is null)
        {
            return (null, SitePutOutcome.Failure());
        }

        var settings = shellSettingsManager.CreateDefaultSettings();
        settings.Name = shellName;
        ApplySiteHost(settings, slug);
        settings.AsUninitialized();
        settings["Secret"] = GenerateShellSecret();
        settings["DatabaseProvider"] = databaseProvider;
        settings["ConnectionString"] = connectionString;
        settings["TablePrefix"] = tablePrefix;
        if (!string.IsNullOrEmpty(schema))
        {
            settings["Schema"] = schema;
        }

        settings[SiteNameSettingKey] = siteName;
        await shellHost.UpdateShellSettingsAsync(settings);
        return (settings, null);
    }

    private async Task<SitePutOutcome?> RotatePrefixForRetryAsync(string slug, ShellSettings shellSettings, string siteName)
    {
        var (databaseProvider, connectionString, schema) = ResolveDatabaseSettings();
        var previousPrefix = shellSettings["TablePrefix"];
        var freshPrefix = await TryAllocateTablePrefixAsync(
            slug, shellSettings.Name, databaseProvider, connectionString, schema, avoid: previousPrefix);
        if (freshPrefix is null)
        {
            return SitePutOutcome.Failure();
        }

        if (!string.IsNullOrEmpty(previousPrefix))
        {
            LogRetryingSetupWithFreshPrefix(logger, slug, shellSettings.Name, previousPrefix, freshPrefix);
        }

        shellSettings["TablePrefix"] = freshPrefix;
        if (string.IsNullOrEmpty(shellSettings["Secret"]))
        {
            shellSettings["Secret"] = GenerateShellSecret();
        }

        shellSettings[SiteNameSettingKey] = siteName;
        await shellHost.UpdateShellSettingsAsync(shellSettings);
        return null;
    }

    private async Task<string?> TryAllocateTablePrefixAsync(
        string slug,
        string shellName,
        string databaseProvider,
        string connectionString,
        string? schema,
        string? avoid = null)
    {
        var lastRejected = avoid;
        for (var attempt = 1; attempt <= MaxPrefixAllocationAttempts; attempt++)
        {
            var candidate = tablePrefixGenerator.Next(avoid: lastRejected);
            using var probeSettings = shellSettingsManager.CreateDefaultSettings();
            probeSettings.Name = shellName;
            probeSettings["DatabaseProvider"] = databaseProvider;
            probeSettings["ConnectionString"] = connectionString;
            probeSettings["TablePrefix"] = candidate;
            if (!string.IsNullOrEmpty(schema))
            {
                probeSettings["Schema"] = schema;
            }

            var validationResult = await dbConnectionValidator.ValidateAsync(
                new DbConnectionValidatorContext(probeSettings));
            if (validationResult == DbConnectionValidatorResult.DocumentTableNotFound)
            {
                return candidate;
            }

            if (validationResult == DbConnectionValidatorResult.DocumentTableFound)
            {
                LogTablePrefixCollision(logger, slug, shellName, candidate, attempt, MaxPrefixAllocationAttempts);
                lastRejected = candidate;
                continue;
            }

            LogTablePrefixValidationFailed(logger, slug, shellName, candidate, validationResult);
            return null;
        }

        LogTablePrefixAttemptsExhausted(logger, slug, shellName, MaxPrefixAllocationAttempts);
        return null;
    }

    private async Task<SitePutOutcome?> RunSetupAsync(
        string slug,
        ShellSettings shellSettings,
        string siteName)
    {
        var (databaseProvider, connectionString, schema) = ResolveDatabaseSettings();
        var tablePrefix = shellSettings["TablePrefix"]
            ?? throw new InvalidOperationException($"Shell '{shellSettings.Name}' has no TablePrefix configured.");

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

    internal static string GenerateTablePrefix(string? avoid = null)
    {
        string candidate;
        do
        {
            candidate = "t_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(5));
        }
        while (string.Equals(candidate, avoid, StringComparison.Ordinal));

        return candidate;
    }

    private static string GenerateShellSecret() =>
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private async Task EnsureSsoFeaturesEnabledAsync(string shellName)
    {
        var shellScope = await shellHost.GetScopeAsync(shellName);
        await shellScope.UsingAsync(async scope =>
        {
            var featuresManager = scope.ServiceProvider.GetRequiredService<IShellFeaturesManager>();
            var enabledFeatures = await featuresManager.GetEnabledFeaturesAsync();
            var enabledIds = enabledFeatures.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
            if (enabledIds.Contains(SsoFeatureId) && enabledIds.Contains(ExternalAuthenticationFeatureId))
            {
                return;
            }

            var availableFeatures = await featuresManager.GetAvailableFeaturesAsync();
            var ssoFeatures = availableFeatures
                .Where(f => string.Equals(f.Id, SsoFeatureId, StringComparison.Ordinal))
                .ToArray();
            if (ssoFeatures.Length == 0)
            {
                throw new InvalidOperationException($"Feature '{SsoFeatureId}' is not available for shell '{shellName}'.");
            }

            // Enabling with force: true pulls in OrchardCore.Users.ExternalAuthentication and reloads the shell;
            // site settings are written in a separate scope afterwards.
            await featuresManager.EnableFeaturesAsync(ssoFeatures, force: true);
        });
    }

    /// <summary>
    /// For a slug listed in <c>OneBiz:DemoShop:Sites</c> (slug to demo shop name): enables the shop theme and has the storefront module write the demo shop,
    /// exactly once (the seeder stores a marker in the site settings as its last step). A failure is logged and does not fail the
    /// PUT; the next PUT tries again because no marker was written.
    /// </summary>
    private async Task TryApplyDemoShopAsync(string slug, string shellName)
    {
        var demoShop = DemoShopOf(slug);
        if (demoShop is null)
        {
            return;
        }

        try
        {
            await demoShopRunner.ApplyAsync(shellName, demoShop);
        }
#pragma warning disable CA1031 // A demo shop failure must never fail the provisioning call.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogDemoShopFailed(logger, ex, slug, shellName, demoShop);
        }
    }

    /// <summary>The demo shop name configured for the slug, or null when the slug is not listed. The name is not checked here.</summary>
    private string? DemoShopOf(string slug) =>
        configuration.GetSection(DemoShopSitesConfigKey).GetChildren()
            .Where(entry => string.Equals(entry.Key, slug, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Value?.Trim() ?? string.Empty)
            .FirstOrDefault();

    private async Task EnsureStorefrontFeatureEnabledAsync(string shellName) =>
        await EnsureFeatureEnabledAsync(shellName, StorefrontFeatureId);

    private async Task EnsureFeatureEnabledAsync(string shellName, string featureId)
    {
        var shellScope = await shellHost.GetScopeAsync(shellName);
        await shellScope.UsingAsync(async scope =>
        {
            var featuresManager = scope.ServiceProvider.GetRequiredService<IShellFeaturesManager>();
            var enabledFeatures = await featuresManager.GetEnabledFeaturesAsync();
            if (enabledFeatures.Any(f => string.Equals(f.Id, featureId, StringComparison.Ordinal)))
            {
                return;
            }

            var availableFeatures = await featuresManager.GetAvailableFeaturesAsync();
            var wanted = availableFeatures
                .Where(f => string.Equals(f.Id, featureId, StringComparison.Ordinal))
                .ToArray();
            if (wanted.Length == 0)
            {
                throw new InvalidOperationException($"Feature '{featureId}' is not available for shell '{shellName}'.");
            }

            // Sites created before the storefront module existed get the widget type through the feature migration.
            await featuresManager.EnableFeaturesAsync(wanted, force: true);
        });
    }

    private async Task ApplySiteSettingsAsync(string shellName, string siteName, ValidatedCommerce? commerce)
    {
        var shellScope = await shellHost.GetScopeAsync(shellName);
        await shellScope.UsingAsync(async scope =>
        {
            var siteService = scope.ServiceProvider.GetRequiredService<ISiteService>();
            var site = await siteService.LoadSiteSettingsAsync();

            var changed = false;
            var releaseShell = false;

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

            var hasLoginSettings = site.TryGet<LoginSettings>(out var loginSettings);
            loginSettings ??= new LoginSettings();
            if (!hasLoginSettings || !loginSettings.DisableLocalLogin)
            {
                loginSettings.DisableLocalLogin = true;
                site.Put(loginSettings);
                changed = true;
            }

            var hasExternalLoginSettings = site.TryGet<ExternalLoginSettings>(out var externalLoginSettings);
            externalLoginSettings ??= new ExternalLoginSettings();
            if (!hasExternalLoginSettings || !externalLoginSettings.UseExternalProviderIfOnlyOneDefined)
            {
                externalLoginSettings.UseExternalProviderIfOnlyOneDefined = true;
                site.Put(externalLoginSettings);
                changed = true;
                // ExternalLoginFormEvents consumes singleton IOptions<ExternalLoginOptions>, so release the shell
                // once when this setting changes (matching Orchard's ExternalLoginSettingsDisplayDriver).
                releaseShell = true;
            }

            var hasExternalRegistrationSettings = site.TryGet<ExternalRegistrationSettings>(out var externalRegistrationSettings);
            externalRegistrationSettings ??= new ExternalRegistrationSettings();
            if (!hasExternalRegistrationSettings
                || externalRegistrationSettings.DisableNewRegistrations
                || !externalRegistrationSettings.NoPassword
                || !externalRegistrationSettings.NoUsername
                || !externalRegistrationSettings.NoEmail)
            {
                externalRegistrationSettings.DisableNewRegistrations = false;
                externalRegistrationSettings.NoPassword = true;
                externalRegistrationSettings.NoUsername = true;
                externalRegistrationSettings.NoEmail = true;
                site.Put(externalRegistrationSettings);
                changed = true;
            }

            if (changed)
            {
                await siteService.UpdateSiteSettingsAsync(site);
            }

            if (releaseShell)
            {
                scope.ServiceProvider.GetRequiredService<IShellReleaseManager>().RequestRelease();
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
    /// The local <c>site-admin</c> account remains as a break-glass account for operators, unusable while local login is disabled.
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Moved website tenant {Slug} (shell {ShellName}) to host {Host} (previous URL prefix '{PreviousPrefix}').")]
    private static partial void LogSiteMovedToHost(ILogger logger, string slug, string shellName, string host, string previousPrefix);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not acquire provisioning lock for tenant {Slug}.")]
    private static partial void LogLockNotAcquired(ILogger logger, string slug);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retrying setup for uninitialized website tenant {Slug} (shell {ShellName}) with fresh table prefix {NewTablePrefix}; abandoned partial tables with prefix {OldTablePrefix} may remain in the database.")]
    private static partial void LogRetryingSetupWithFreshPrefix(ILogger logger, string slug, string shellName, string oldTablePrefix, string newTablePrefix);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Table prefix {TablePrefix} is already in use for website tenant {Slug} (shell {ShellName}); regenerating (attempt {Attempt}/{MaxAttempts}).")]
    private static partial void LogTablePrefixCollision(ILogger logger, string slug, string shellName, string tablePrefix, int attempt, int maxAttempts);

    [LoggerMessage(Level = LogLevel.Error, Message = "Database validation for table prefix {TablePrefix} on website tenant {Slug} (shell {ShellName}) returned unexpected result {ValidationResult}.")]
    private static partial void LogTablePrefixValidationFailed(ILogger logger, string slug, string shellName, string tablePrefix, DbConnectionValidatorResult validationResult);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to allocate an unused table prefix for website tenant {Slug} (shell {ShellName}) after {MaxAttempts} attempts.")]
    private static partial void LogTablePrefixAttemptsExhausted(ILogger logger, string slug, string shellName, int maxAttempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The demo shop of site {Slug} (shell {ShellName}, demo shop '{DemoShop}') could not be applied; the next provisioning call tries again.")]
    private static partial void LogDemoShopFailed(ILogger logger, Exception exception, string slug, string shellName, string demoShop);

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
