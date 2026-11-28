namespace OneBiz.Platform.Notifications;

/// <summary>
/// Plain-text email ready for SMTP delivery.
/// </summary>
/// <param name="To">Recipient address (the tenant's notification email).</param>
/// <param name="Subject">Human-readable subject line.</param>
/// <param name="TextBody">Plain-text message body.</param>
/// <param name="MessageId">
/// Deterministic RFC 5322 <c>Message-Id</c> (including angle brackets). Delivery is at-least-once: if the process
/// crashes after SMTP accepts the message but before the local durable queue acknowledges it, Wolverine replays the
/// handler and the stable id lets mail clients collapse duplicates.
/// </param>
public sealed record OwnerMail(string To, string Subject, string TextBody, string MessageId);

/// <summary>Delivers operational emails to tenant store owners.</summary>
public interface IOwnerMailer
{
    Task SendAsync(OwnerMail mail, CancellationToken cancellationToken);
}
