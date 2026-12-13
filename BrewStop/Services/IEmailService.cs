using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using System.Text.RegularExpressions;

namespace BrewStop.Services;

public enum EmailDelivery
{
    Sent,          // accepted by the SMTP server
    ConsoleOnly,   // Development fallback: nothing was emailed, see the console
    Failed
}

public interface IEmailService
{
    bool CanDeliver { get; }

    // true = handed to SMTP, or logged to the console by the Development fallback; false = not delivered
    Task<bool> SendAsync(string to, string subject, string htmlBody);

    // Same as SendAsync, but also says whether the email really left the machine.
    Task<EmailDelivery> DeliverAsync(string to, string subject, string htmlBody);
}

// Sends via SMTP (Gmail by default) when Smtp:Email + Smtp:AppPassword are set.
// In Development, if credentials are missing OR sending fails, the email is logged to the console instead,
// unless Smtp:AllowConsoleFallback is explicitly false. Outside Development there is never a fallback.
public class LoggingEmailService(
    IConfiguration config,
    IHostEnvironment env,
    ILogger<LoggingEmailService> logger) : IEmailService
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);

    private bool HasSmtpCredentials =>
        !string.IsNullOrWhiteSpace(config["Smtp:Email"]) &&
        !string.IsNullOrWhiteSpace(config["Smtp:AppPassword"]);

    private bool ConsoleFallbackAllowed =>
        env.IsDevelopment() && config.GetValue("Smtp:AllowConsoleFallback", true);

    public bool CanDeliver => HasSmtpCredentials || ConsoleFallbackAllowed;

    public async Task<bool> SendAsync(string to, string subject, string htmlBody) =>
        await DeliverAsync(to, subject, htmlBody) != EmailDelivery.Failed;

    // "to" is always the recipient passed by the caller; Smtp:Email is only the sender.
    public async Task<EmailDelivery> DeliverAsync(string to, string subject, string htmlBody)
    {
        var from = config["Smtp:Email"]?.Trim();
        var password = config["Smtp:AppPassword"]?.Replace(" ", "");

        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(password))
        {
            if (ConsoleFallbackAllowed)
            {
                logger.LogWarning("Smtp:Email / Smtp:AppPassword not configured; logging email to {To} (Development console fallback)", to);
                LogToConsole(to, subject, htmlBody);
                return EmailDelivery.ConsoleOnly;
            }

            logger.LogWarning("Smtp:Email / Smtp:AppPassword not configured; refusing email delivery to {To}", to);
            return EmailDelivery.Failed;
        }

        // System.Net.Mail supports STARTTLS (port 587) only, not implicit SSL (port 465).
        var host = config["Smtp:Host"];
        if (string.IsNullOrWhiteSpace(host)) host = "smtp.gmail.com";
        var port = config.GetValue("Smtp:Port", 587);

        try
        {
            using var client = new SmtpClient(host.Trim(), port)
            {
                EnableSsl = true,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                UseDefaultCredentials = false,
                Credentials = new NetworkCredential(from, password)
            };

            using var message = new MailMessage
            {
                From = new MailAddress(from, "BrewStop"),
                Subject = subject,
                SubjectEncoding = Encoding.UTF8
            };
            message.To.Add(new MailAddress(to.Trim()));
            message.ReplyToList.Add(new MailAddress(from, "BrewStop"));
            message.Headers.Add("Auto-Submitted", "auto-generated");
            message.Headers.Add("X-Auto-Response-Suppress", "OOF, AutoReply");

            // multipart/alternative: plain text first, HTML last (HTML-only mail scores worse with Gmail filters)
            message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(
                ToPlainText(htmlBody), Encoding.UTF8, MediaTypeNames.Text.Plain));
            message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(
                htmlBody, Encoding.UTF8, MediaTypeNames.Text.Html));

            // SmtpClient.Timeout is ignored by async sends, so enforce the limit here.
            using var timeout = new CancellationTokenSource(SendTimeout);
            await client.SendMailAsync(message, timeout.Token).WaitAsync(timeout.Token);
            logger.LogInformation("Email accepted by {Host} for {To}: {Subject}", host, to, subject);
            return EmailDelivery.Sent;
        }
        catch (SmtpFailedRecipientException ex)
        {
            logger.LogError(ex,
                "SMTP recipient rejected. To={To} FailedRecipient={Failed} StatusCode={Status} Inner={Inner}",
                to, ex.FailedRecipient, ex.StatusCode, ex.InnerException?.Message);
        }
        catch (SmtpException ex)
        {
            logger.LogError(ex,
                "SMTP error. To={To} StatusCode={Status} Inner={Inner}",
                to, ex.StatusCode, ex.InnerException?.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Email failure or timeout sending to {To}: {Subject}", to, subject);
        }

        if (!ConsoleFallbackAllowed) return EmailDelivery.Failed;

        logger.LogWarning("SMTP send failed; logging email to {To} instead (Development console fallback)", to);
        LogToConsole(to, subject, htmlBody);
        return EmailDelivery.ConsoleOnly;
    }

    private static string ToPlainText(string html)
    {
        var text = Regex.Replace(html, "<a [^>]*href=\"([^\"]+)\"[^>]*>(.*?)</a>", "$2 ($1)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        text = Regex.Replace(text, "</p>|<br\\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", string.Empty);
        return WebUtility.HtmlDecode(text).Trim();
    }

    private void LogToConsole(string to, string subject, string htmlBody)
    {
        var code = Regex.Match(htmlBody, @">\s*(\d{6})\s*<");
        var match = Regex.Match(htmlBody, "href=\"([^\"]+)\"");
        var detail = match.Success
            ? "LINK: " + WebUtility.HtmlDecode(match.Groups[1].Value)
            : "BODY: " + WebUtility.HtmlDecode(Regex.Replace(htmlBody, "<[^>]+>", " ")).Trim();

        if (code.Success) detail = "CODE: " + code.Groups[1].Value + "\n" + detail;

        logger.LogWarning("\n===== EMAIL to {To} =====\nSubject: {Subject}\n{Detail}\n=========================",
            to, subject, detail);
    }
}