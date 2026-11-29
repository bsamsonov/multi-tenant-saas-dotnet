using System.Net;

namespace OneBiz.Website.Storefront;

/// <summary>
/// Tenant-local retry for idempotent GETs. The host's standard resilience handler cannot run inside a tenant container,
/// so this small handler retries transient failures (network error, per-attempt timeout, 408, 429, 5xx) a bounded number
/// of times with a short backoff. The overall budget is the <see cref="HttpClient.Timeout"/> of the client it is added to.
/// </summary>
public sealed class TransientRetryHandler(IReadOnlyList<TimeSpan> retryDelays, TimeSpan attemptTimeout) : DelegatingHandler
{
    public static readonly IReadOnlyList<TimeSpan> DefaultRetryDelays = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300)];

    public static readonly TimeSpan DefaultAttemptTimeout = TimeSpan.FromSeconds(2);

    public TransientRetryHandler()
        : this(DefaultRetryDelays, DefaultAttemptTimeout)
    {
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        for (var attempt = 0; ; attempt++)
        {
            var isLast = attempt >= retryDelays.Count;
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (attemptTimeout > TimeSpan.Zero)
            {
                attemptCts.CancelAfter(attemptTimeout);
            }

            // The first attempt uses the original message; a retry needs a fresh one (a sent message cannot be reused).
            var message = attempt == 0 ? request : Clone(request);
            try
            {
                var response = await base.SendAsync(message, attemptCts.Token);
                if (isLast || !IsTransient(response.StatusCode))
                {
                    if (response.IsSuccessStatusCode)
                    {
                        // HttpClient buffers the body after the handler returns, outside the attempt timeout and the retry loop.
                        // Buffer it here so a stalled or broken body is one more transient attempt failure.
                        try
                        {
                            await response.Content.LoadIntoBufferAsync(attemptCts.Token);
                        }
                        catch
                        {
                            response.Dispose();
                            throw;
                        }
                    }

                    return response;
                }

                response.Dispose();
            }
            catch (Exception ex) when (!isLast && ex is HttpRequestException or IOException)
            {
            }
            catch (OperationCanceledException) when (!isLast && !cancellationToken.IsCancellationRequested)
            {
                // Only this attempt timed out.
            }
            finally
            {
                if (!ReferenceEquals(message, request))
                {
                    message.Dispose();
                }
            }

            await Task.Delay(retryDelays[attempt], cancellationToken);
        }
    }

    internal static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    private static HttpRequestMessage Clone(HttpRequestMessage request)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri) { Version = request.Version, VersionPolicy = request.VersionPolicy };
        foreach (var header in request.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }
}
