using System.Net;
using System.Net.Mail;
using Direct2dCad.Server.Configuration;
using Microsoft.Extensions.Options;

namespace Direct2dCad.Server.Services;

/// <summary>
/// Transactional email sender for password resets and workspace invitations.
/// Uses configured SMTP credentials when <c>CadCloud:SmtpHost</c> is set, and falls back cleanly
/// to structured server logging in local/development deployments.
/// </summary>
public sealed class CloudEmailSender(
    IOptions<CloudServerOptions> options,
    ILogger<CloudEmailSender> logger)
{
    public bool IsSmtpConfigured => !string.IsNullOrWhiteSpace(options.Value.SmtpHost);

    public async Task<bool> SendAsync(string toEmail, string subject, string bodyText, CancellationToken ct = default)
    {
        var opts = options.Value;
        if (string.IsNullOrWhiteSpace(opts.SmtpHost))
        {
            logger.LogInformation("[CloudEmailSender:Outbox] To={To} Subject={Subject} Body={Body}", toEmail, subject, bodyText);
            return false;
        }

        using var client = new SmtpClient(opts.SmtpHost.Trim(), opts.SmtpPort)
        {
            EnableSsl = opts.SmtpUseSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };
        if (!string.IsNullOrWhiteSpace(opts.SmtpUsername))
        {
            client.Credentials = new NetworkCredential(opts.SmtpUsername, opts.SmtpPassword ?? string.Empty);
        }

        using var message = new MailMessage(opts.SmtpFromAddress, toEmail, subject, bodyText);
        await client.SendMailAsync(message, ct);
        logger.LogInformation("[CloudEmailSender:SMTP] Sent '{Subject}' to {To}", subject, toEmail);
        return true;
    }
}
