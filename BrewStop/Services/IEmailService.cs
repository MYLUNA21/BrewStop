using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using System.Text.RegularExpressions;

namespace BrewStop.Services;

public interface IEmailService
{
    // true = handed to SMTP (or console mode when SMTP is not configured); false = SMTP failure
    Task<bool> SendAsync(string to, string subject, string htmlBody);
}

// Sends via Gmail SMTP when Smtp:Email + Smtp:AppPassword are set; otherwise logs the email to the console.
public class LoggingEmailService(IConfiguration config, ILogger<LoggingEmailService> logger) : IEmailService
{
    public async Task<bool> SendAsync(string to, string subject, string htmlBody)
    {
        var from = config["Smtp:Email"]?.Trim();
        var password = config["Smtp:AppPassword"]?.Replace(" ", "");

        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(password))
        {
            logger.LogWarning("Smtp:Email / Smtp:AppPassword not configured; email to {To} NOT sent (console mode)", to);
            LogToConsole(to, subject, htmlBody);
            return true;
        }

        try
        {
            using var client = new SmtpClient("smtp.gmail.com", 587)
            {
                EnableSsl = true,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                UseDefaultCredentials = false,
                Credentials = new NetworkCredential(from, password),
                Timeout = 15000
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

            await client.SendMailAsync(message);
            logger.LogInformation("Email accepted by smtp.gmail.com for {To}: {Subject}", to, subject);
            return true;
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
            logger.LogError(ex, "Unexpected email failure sending to {To}: {Subject}", to, subject);
        }

        LogToConsole(to, subject, htmlBody);
        return false;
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
        var match = Regex.Match(htmlBody, "href=\"([^\"]+)\"");
        var detail = match.Success
            ? "LINK: " + WebUtility.HtmlDecode(match.Groups[1].Value)
            : "BODY: " + WebUtility.HtmlDecode(Regex.Replace(htmlBody, "<[^>]+>", " ")).Trim();

        logger.LogWarning("\n===== EMAIL to {To} =====\nSubject: {Subject}\n{Detail}\n=========================",
            to, subject, detail);
    }
}