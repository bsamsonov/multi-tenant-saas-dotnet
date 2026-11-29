using System.Globalization;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace OneBiz.Gateway.Shell;

/// <summary>
/// Serves the React shell's production build on the app origin, next to the BFF: static files, the SPA fallback for
/// client routes, and the security headers that only shell responses carry.
/// </summary>
internal static class ShellEndpoints
{
    public const string IndexFile = "index.html";

    /// <summary>One policy for every shell response. The admins are opened in their own tabs, never framed (step 6.6), so it needs no frame-src.</summary>
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; "
        + "connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    public const string ImmutableCacheControl = "public, max-age=31536000, immutable";
    public const string RevalidateCacheControl = "no-cache";
    public const string HtmlContentType = "text/html; charset=utf-8";

    public static IServiceCollection AddShell(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ShellOptions>()
            .Bind(configuration.GetSection("Shell"))
            .Validate(ShellOptions.IsValid, "Shell:Root must be an absolute path.")
            .ValidateOnStart();
        services.AddSingleton(sp => new ShellSite(sp.GetRequiredService<IOptions<ShellOptions>>().Value.Root));
        return services;
    }

    /// <summary>
    /// Static files from <c>Shell:Root</c>, GET and HEAD only. Nothing under a reserved prefix is served (except the
    /// build's own <c>/assets</c>), and an unknown file is not answered here: it ends in the pipeline's 404.
    /// </summary>
    public static IApplicationBuilder UseShellFiles(this WebApplication app)
    {
        var files = app.Services.GetRequiredService<ShellSite>().Files;
        if (files is null)
        {
            return app;
        }

        var contentTypes = new FileExtensionContentTypeProvider();
        contentTypes.Mappings[".html"] = HtmlContentType;
        var options = new StaticFileOptions
        {
            FileProvider = files,
            ContentTypeProvider = contentTypes,
            ServeUnknownFileTypes = false,
            OnPrepareResponse = context =>
            {
                var headers = context.Context.Response.Headers;
                AddSecurityHeaders(headers);
                headers.CacheControl = ShellPaths.IsAssets(context.Context.Request.Path)
                    ? ImmutableCacheControl
                    : RevalidateCacheControl;
            },
        };

        return app.UseWhen(
            context => (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                && ShellPaths.CanServeFile(context.Request.Path),
            shell =>
            {
                shell.UseDefaultFiles(new DefaultFilesOptions
                {
                    FileProvider = files,
                    DefaultFileNames = [IndexFile],
                });
                shell.UseStaticFiles(options);
            });
    }

    /// <summary>
    /// Client routes (a browser navigation to a path that is no file and not reserved) get <c>index.html</c>.
    /// The index is not an endpoint: this runs after routing and answers only when routing matched nothing, so every
    /// matched endpoint wins (even with 401, 403 or 404) and routing's own 405 with its Allow header stays untouched.
    /// </summary>
    public static IApplicationBuilder UseShellIndex(this WebApplication app)
    {
        var files = app.Services.GetRequiredService<ShellSite>().Files;
        if (files is null)
        {
            return app;
        }

        return app.Use(async (context, next) =>
        {
            if (context.GetEndpoint() is null && IsIndexRequest(context.Request))
            {
                await ServeIndexAsync(context, files);
                return;
            }

            await next(context);
        });
    }

    private static bool IsIndexRequest(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        && ShellPaths.IsClientRoute(request.Path)
        && AcceptsHtml(request);

    private static async Task ServeIndexAsync(HttpContext context, IFileProvider files)
    {
        var isHead = HttpMethods.IsHead(context.Request.Method);
        var index = files.GetFileInfo(IndexFile);
        var response = context.Response;
        if (!index.Exists)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            response.Headers.RetryAfter = "2";
            response.ContentType = "text/plain; charset=utf-8";
            if (!isHead)
            {
                await response.WriteAsync("Shell is not built yet.", context.RequestAborted);
            }

            return;
        }

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = HtmlContentType;
        response.Headers.CacheControl = RevalidateCacheControl;
        AddSecurityHeaders(response.Headers);
        response.ContentLength = index.Length;
        if (!isHead)
        {
            await response.SendFileAsync(index, context.RequestAborted);
        }
    }

    /// <summary>
    /// True when Accept is a well-formed list that names text/html with every quality parameter above zero (none means 1);
    /// <c>*/*</c> alone does not count. One bad entry makes the whole header "not a browser navigation".
    /// </summary>
    private static bool AcceptsHtml(HttpRequest request)
    {
        var values = request.Headers.Accept;
        if (values.Count == 0 || !MediaTypeHeaderValue.TryParseStrictList(values, out var accept))
        {
            return false;
        }

        return accept.Any(a => a.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) && HasUsableQuality(a));
    }

    private static bool HasUsableQuality(MediaTypeHeaderValue mediaType)
    {
        foreach (var parameter in mediaType.Parameters)
        {
            if (!parameter.Name.Equals("q", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!double.TryParse(parameter.Value.Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var quality)
                || quality is <= 0 or > 1)
            {
                return false;
            }
        }

        return true;
    }

    private static void AddSecurityHeaders(IHeaderDictionary headers)
    {
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "same-origin";
        headers[HeaderNames.XFrameOptions] = "DENY";
    }
}
