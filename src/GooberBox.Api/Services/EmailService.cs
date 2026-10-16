using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace GooberBox.Api.Services;

// Outbound mail via Gmail SMTP, authenticated as the GooberBox account. Config comes from the `Smtp`
// section (Host/Port/User/To in appsettings) plus the secret `Smtp__Password` (a Gmail app password),
// supplied as an env property on EB / the gitignored dev .env — never committed. A fresh SmtpClient
// per send (MailKit clients aren't reusable concurrently).
public class EmailService(IConfiguration config, ILogger<EmailService> logger)
{
    // Contact-form "Request"/"Feedback" → the GooberBox inbox. When the sender has an email on file we
    // add it to the body and set Reply-To, so a reply in Gmail goes straight back to them.
    public async Task SendFeedbackAsync(string fromUsername, string? fromEmail, string kind, string body, CancellationToken ct)
    {
        var user = User();
        var msg = NewMessage();
        msg.From.Add(MailboxAddress.Parse(user));
        msg.To.Add(MailboxAddress.Parse(config["Smtp:To"] ?? user));
        msg.Subject = $"[GooberBox {kind}] from {fromUsername}";
        if (!string.IsNullOrWhiteSpace(fromEmail))
            msg.ReplyTo.Add(MailboxAddress.Parse(fromEmail));
        var contact = string.IsNullOrWhiteSpace(fromEmail) ? "(no email on file)" : fromEmail;
        msg.Body = new TextPart("plain")
        {
            Text = $"Type: {kind}\nFrom user: {fromUsername}\nEmail: {contact}\n\n{body}\n",
        };
        await SendAsync(msg, ct);
        logger.LogInformation("Sent {Kind} email from user {User}", kind, fromUsername);
    }

    // Password-reset link → the user's own email address.
    public async Task SendPasswordResetAsync(string toEmail, string username, string link, CancellationToken ct)
    {
        var msg = NewMessage();
        msg.From.Add(MailboxAddress.Parse(User()));
        msg.To.Add(MailboxAddress.Parse(toEmail));
        msg.Subject = "Reset your GooberBox password";
        msg.Body = new TextPart("plain")
        {
            Text =
                $"Hi {username},\n\n" +
                "We received a request to reset your GooberBox password. Open this link to choose a new one " +
                "(it expires in 10 minutes):\n\n" +
                $"{link}\n\n" +
                "If you didn't request this, you can ignore this email — your password won't change.\n",
        };
        await SendAsync(msg, ct);
        logger.LogInformation("Sent password-reset email to user {User}", username);
    }

    private string User() => config["Smtp:User"] ?? throw new InvalidOperationException("Smtp:User is not configured");

    private static MimeMessage NewMessage() => new();

    private async Task SendAsync(MimeMessage msg, CancellationToken ct)
    {
        var host = config["Smtp:Host"] ?? "smtp.gmail.com";
        var port = int.TryParse(config["Smtp:Port"], out var p) ? p : 587;
        var user = User();
        var password = config["Smtp:Password"] ?? throw new InvalidOperationException("Smtp:Password is not configured");

        using var client = new SmtpClient();
        await client.ConnectAsync(host, port, SecureSocketOptions.StartTls, ct);
        await client.AuthenticateAsync(user, password, ct);
        await client.SendAsync(msg, ct);
        await client.DisconnectAsync(true, ct);
    }
}
