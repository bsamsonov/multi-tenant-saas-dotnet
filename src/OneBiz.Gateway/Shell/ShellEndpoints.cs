using Microsoft.AspNetCore.Routing.Matching;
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

    /// <summary>One policy for every shell response. Step 6.6 revisits frame-src/frame-ancestors for embedded admins.</summary>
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
        services.Configure<RouteOptions>(options => options.ConstraintMap[ShellRouteConstraint.Name] = typeof(ShellRouteConstraint));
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
    /// A fallback endpoint has the lowest order, so every matched endpoint wins, even when it answers 401, 403 or 404.
    /// </summary>
    public static IEndpointRouteBuilder MapShellFallback(this IEndpointRouteBuilder routes)
    {
        var files = routes.ServiceProvider.GetRequiredService<ShellSite>().Files;
        if (files is null)
        {
            return routes;
        }

        // Only a candidate for GET/HEAD on a client route: any other request (POST /bff/user, a reserved path) is matched
        // exactly as before the shell existed, so a 405 with its Allow header is not turned into a 404.
        routes.MapFallback($"{{*path:{ShellRouteConstraint.Name}}}", context => ServeIndexAsync(context, files))
            .WithMetadata(new HttpMethodMetadata(["GET", "HEAD"]));
        return routes;
    }

    private static async Task ServeIndexAsync(HttpContext context, IFileProvider files)
    {
        var request = context.Request;
        var isHead = HttpMethods.IsHead(request.Method);
        if ((!HttpMethods.IsGet(request.Method) && !isHead)
            || !ShellPaths.IsClientRoute(request.Path)
            || !AcceptsHtml(request))
        {
            // Not ours: the same answer the pipeline gave before the shell existed.
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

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

    /// <summary>True when Accept lists text/html with a quality that is absent or above zero; <c>*/*</c> alone does not count.</summary>
    private static bool AcceptsHtml(HttpRequest request)
    {
        IList<MediaTypeHeaderValue> accept;
        try
        {
            accept = request.GetTypedHeaders().Accept;
        }
        catch (Exception)
        {
            // A malformed header is not a browser navigation.
            return false;
        }

        return accept.Any(a => a.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) && HasUsableQuality(a));
    }

    private static bool HasUsableQuality(MediaTypeHeaderValue mediaType)
    {
        if (mediaType.Quality is { } quality)
        {
            return quality > 0;
        }

        // No quality means 1; a "q" parameter that did not parse is a broken header, not an invitation.
        return !mediaType.Parameters.Any(p => p.Name.Equals("q", StringComparison.OrdinalIgnoreCase));
    }

    private static void AddSecurityHeaders(IHeaderDictionary headers)
    {
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "same-origin";
        headers[HeaderNames.XFrameOptions] = "DENY";
    }
}
