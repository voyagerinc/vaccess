using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Options;

namespace Voyager.ControlApi.Services;

/// <summary>Sends transactional email (password resets) over SMTP. Disabled when Voyager:Smtp:Host is empty.</summary>
public class EmailService(IOptions<VoyagerOptions> options, ILogger<EmailService> logger)
{
    private readonly SmtpOptions _smtp = options.Value.Smtp;

    public virtual bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_smtp.Host) && !string.IsNullOrWhiteSpace(_smtp.From);

    /// <summary>Returns false (and logs) when email is not configured or sending failed.</summary>
    public virtual async Task<bool> SendAsync(string to, string subject, string textBody, string htmlBody, CancellationToken ct)
    {
        if (!IsConfigured)
        {
            logger.LogWarning("Email not sent ({Subject}): SMTP is not configured (Voyager:Smtp:Host / From).", subject);
            return false;
        }

        try
        {
            using var message = new MailMessage
            {
                From = new MailAddress(_smtp.From!, _smtp.FromName),
                Subject = subject,
                Body = textBody,
                IsBodyHtml = false
            };
            message.To.Add(new MailAddress(to));
            message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(htmlBody, null, "text/html"));

            using var client = new SmtpClient(_smtp.Host!, _smtp.Port)
            {
                EnableSsl = _smtp.EnableSsl,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 30000
            };
            if (!string.IsNullOrWhiteSpace(_smtp.Username))
                client.Credentials = new NetworkCredential(_smtp.Username, _smtp.Password);

            await client.SendMailAsync(message, ct);
            return true;
        }
        catch (Exception ex) when (ex is SmtpException or InvalidOperationException or FormatException)
        {
            logger.LogError(ex, "Sending email ({Subject}) failed.", subject);
            return false;
        }
    }
}
