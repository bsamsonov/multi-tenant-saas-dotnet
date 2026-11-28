using System.Collections.Concurrent;
using OneBiz.Platform.Notifications;

namespace OneBiz.Platform.Tests;

/// <summary>
/// In-memory stand-in for <see cref="IOwnerMailer"/> that records every mail handed to SMTP delivery.
/// </summary>
internal sealed class FakeOwnerMailer : IOwnerMailer
{
    private readonly ConcurrentQueue<OwnerMail> _sent = new();

    public IReadOnlyList<OwnerMail> Sent => [.. _sent];

    public Task SendAsync(OwnerMail mail, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _sent.Enqueue(mail);
        return Task.CompletedTask;
    }

    public void Reset() => _sent.Clear();
}
