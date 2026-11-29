using System.Collections.Concurrent;
using OneBiz.Platform.Websites;

namespace OneBiz.Platform.Tests;

internal sealed class FakeWebsiteSites : IWebsiteSites
{
    private readonly ConcurrentQueue<SiteDesiredState> _puts = new();

    public IReadOnlyList<SiteDesiredState> Puts => [.. _puts];

    public Func<SiteDesiredState, Exception?>? FailureFor { get; set; }

    public Func<SiteDesiredState, CancellationToken, Task>? OnPutAsync { get; set; }

    public async Task PutAsync(SiteDesiredState state, CancellationToken cancellationToken)
    {
        if (OnPutAsync is { } hook)
        {
            await hook(state, cancellationToken);
        }

        _puts.Enqueue(state);
        if (FailureFor?.Invoke(state) is { } exception)
        {
            throw exception;
        }
    }

    public void Reset()
    {
        FailureFor = null;
        OnPutAsync = null;
        while (_puts.TryDequeue(out _))
        {
        }
    }
}
