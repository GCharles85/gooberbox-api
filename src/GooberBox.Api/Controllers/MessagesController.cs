using GooberBox.Api.Data;
using GooberBox.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("messages")]
[Authorize]
public class MessagesController(GooberBoxDbContext db) : ControllerBase
{

    // Shape matches legacy get_messages (unix_seconds), used for both full load and polling.
    public class MessageRow
    {
        public int MessageId { get; set; }
        public string? Content { get; set; }
        public string Sender { get; set; } = "";
        public long UnixSeconds { get; set; }
    }

    // GET /messages?conversationId=&afterId=
    // Collapses get_messages (full history) and get_new_messages (afterId poll) into one endpoint
    // with a consistent shape. Scoped to the caller (sender or receiver) — authorizes + filters.
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] int conversationId, [FromQuery] int afterId = 0)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();
        if (conversationId <= 0) return BadRequest(new { error = "conversationId required" });

        var rows = await db.Database.SqlQuery<MessageRow>($@"
            SELECT message_id AS MessageId, content AS Content, sender_user AS Sender,
                   UNIX_TIMESTAMP(timestamp) AS UnixSeconds
            FROM messages
            WHERE conversation_id = {conversationId}
              AND (sender_user = {me} OR receiver_user = {me})
              AND message_id > {afterId}
            ORDER BY timestamp ASC").ToListAsync();

        return Ok(rows);
    }

    public record SendInput(int ConversationId, string? ReceiverUser, string? Content);

    // POST /messages — send a message. Sender is the JWT user (legacy trusted a client-supplied
    // sender_user). Replaces send_message.php; returns the created message.
    [HttpPost]
    public async Task<IActionResult> Send([FromBody] SendInput input)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var receiver = input?.ReceiverUser?.Trim() ?? "";
        var content = input?.Content ?? "";
        if (input is null || input.ConversationId <= 0 || receiver.Length == 0 || content.Trim().Length == 0)
            return BadRequest(new { status = "failed", message = "Missing required data" });

        var msg = new Message
        {
            ConversationId = input.ConversationId,
            SenderUser = me,
            ReceiverUser = receiver,
            Content = content,
        };
        db.Messages.Add(msg);
        await db.SaveChangesAsync();

        // Return the saved row with the same unixSeconds formula as GET.
        var saved = await db.Database.SqlQuery<MessageRow>($@"
            SELECT message_id AS MessageId, content AS Content, sender_user AS Sender,
                   UNIX_TIMESTAMP(timestamp) AS UnixSeconds
            FROM messages WHERE message_id = {msg.MessageId}").FirstAsync();

        return StatusCode(201, saved);
    }
}
