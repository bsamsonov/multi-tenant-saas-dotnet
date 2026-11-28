using System.Data.Common;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace OneBiz.Platform.Notifications;

/// <summary>
/// Sends owner notifications over plain SMTP to the Aspire-provisioned MailPit endpoint (no authentication in dev).
/// </summary>
internal sealed class MailKitOwnerMailer(
    IOptions<NotificationOptions> options,
    IConfiguration configuration) : IOwnerMailer
{
    private const string ConnectionStringName = "mailpit";

    public async Task SendAsync(OwnerMail mail, CancellationToken cancellationToken)
    {
        var (host, port) = ResolveSmtpEndpoint(configuration.GetConnectionString(ConnectionStringName));
        using var message = BuildMimeMessage(mail, options.Value.From);
        using var client = new SmtpClient();

        // MailPit serves unauthenticated plain SMTP in dev; SecureSocketOptions.None avoids STARTTLS negotiation failures.
        await client.ConnectAsync(host, port, SecureSocketOptions.None, cancellationToken);
        await client.SendAsync(message, cancellationToken);
        await client.DisconnectAsync(quit: true, cancellationToken);
    }

    internal static MimeMessage BuildMimeMessage(OwnerMail mail, string from)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(from));
        message.To.Add(MailboxAddress.Parse(mail.To));
        message.Subject = mail.Subject;
        // MimeKit wraps MessageId in angle brackets when serializing the header, so strip outer brackets if supplied.
        message.MessageId = mail.MessageId.Trim('<', '>');
        message.Body = new TextPart("plain") { Text = mail.TextBody };
        return message;
    }

    internal static (string Host, int Port) ResolveSmtpEndpoint(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException($"Connection string '{ConnectionStringName}' is not configured.");
        }

        string? endpointValue = null;
        if (connectionString.Contains('=', StringComparison.Ordinal))
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            if (builder.TryGetValue("Endpoint", out var raw) && raw is string text)
            {
                endpointValue = text;
            }
        }
        else
        {
            endpointValue = connectionString;
        }

        if (!Uri.TryCreate(endpointValue, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "smtp", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new InvalidOperationException(
                $"Connection string '{ConnectionStringName}' must provide an smtp:// Endpoint.");
        }

        return (uri.Host, uri.Port > 0 ? uri.Port : 25);
    }
}
