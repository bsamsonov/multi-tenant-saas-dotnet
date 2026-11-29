using System.Collections.Concurrent;
using OneBiz.Platform.Websites;

namespace OneBiz.Platform.Tests;

internal sealed class FakeWebsiteSites : IWebsiteSites
{
    private readonly ConcurrentQueue<SiteDesiredState> _puts = new();

    public IReadOnlyList<SiteDesiredState> Puts => [.. _puts];

    public Func<SiteDesiredState, Exception?>? FailureFor { get; set; }

    public Task PutAsync(SiteDesiredState state, CancellationToken cancellationToken)
    {
        _puts.Enqueue(state);
        if (FailureFor?.Invoke(state) is { } exception)
        {
            return Task.FromException(exception);
        }

        return Task.CompletedTask;
    }

    public void Reset()
    {
        FailureFor = null;
        while (_puts.TryDequeue(out _))
        {
        }
    }
}
