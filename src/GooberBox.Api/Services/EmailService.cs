using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace GooberBox.Api.Services;

// Sends the profile "Contact GooberBox" request/feedback emails via Gmail SMTP, authenticated as the
// GooberBox account. Config comes from the `Smtp` section (Host/Port/User/To in appsettings) plus the
// secret `Smtp__Password` (a Gmail app password), supplied as an env property on EB / the gitignored
// dev .env — never committed. A fresh SmtpClient per send (MailKit clients aren't reusable concurrently).
public class EmailService(IConfiguration config, ILogger<EmailService> logger)
{
    public async Task SendFeedbackAsync(string fromUsername, string kind, string body, CancellationToken ct)
    {
        var host = config["Smtp:Host"] ?? "smtp.gmail.com";
        var port = int.TryParse(config["Smtp:Port"], out var p) ? p : 587;
        var user = config["Smtp:User"] ?? throw new InvalidOperationException("Smtp:User is not configured");
        var password = config["Smtp:Password"] ?? throw new InvalidOperationException("Smtp:Password is not configured");
        var to = config["Smtp:To"] ?? user;

        var msg = new MimeMessage();
        msg.From.Add(MailboxAddress.Parse(user));
        msg.To.Add(MailboxAddress.Parse(to));
        msg.Subject = $"[GooberBox {kind}] from {fromUsername}";
        msg.Body = new TextPart("plain")
        {
            Text = $"Type: {kind}\nFrom user: {fromUsername}\n\n{body}\n",
        };

        using var client = new SmtpClient();
        await client.ConnectAsync(host, port, SecureSocketOptions.StartTls, ct);
        await client.AuthenticateAsync(user, password, ct);
        await client.SendAsync(msg, ct);
        await client.DisconnectAsync(true, ct);
        logger.LogInformation("Sent {Kind} email from user {User}", kind, fromUsername);
    }
}
