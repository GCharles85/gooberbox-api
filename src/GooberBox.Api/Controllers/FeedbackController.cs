using GooberBox.Api.Data;
using GooberBox.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Controllers;

// POST /feedback (via gateway: /api/feedback) — the profile "Contact GooberBox" form. Authenticated
// users send a Request or Feedback message, emailed to the GooberBox account (see EmailService). When
// the user has an email on file it's included and set as Reply-To.
[ApiController]
[Route("feedback")]
public class FeedbackController(GooberBoxDbContext db, EmailService email, TextModerationService moderation, ILogger<FeedbackController> logger) : ControllerBase
{
    public record FeedbackInput(string? Type, string? Message);

    [HttpPost]
    [Authorize]
    public async Task<IActionResult> Send([FromBody] FeedbackInput input, CancellationToken ct)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var type = (input?.Type ?? "").Trim().ToLowerInvariant();
        if (type != "request" && type != "feedback")
            return BadRequest(new { error = "Type must be 'request' or 'feedback'." });

        var message = (input?.Message ?? "").Trim();
        if (message.Length == 0) return BadRequest(new { error = "Message is required." });
        if (message.Length > 5000) message = message[..5000];
        if (moderation.Check(message).Flagged)
            return BadRequest(new { error = TextModerationService.Warning, reason = "language" });

        var fromEmail = await db.Users.Where(u => u.Username == me).Select(u => u.Email).FirstOrDefaultAsync(ct);
        var kind = type == "request" ? "Request" : "Feedback";
        try
        {
            await email.SendFeedbackAsync(me, fromEmail, kind, message, ct);
            return Ok(new { ok = true });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Feedback email send failed for {User}", me);
            return StatusCode(502, new { error = "Could not send your message right now. Please try again later." });
        }
    }
}
