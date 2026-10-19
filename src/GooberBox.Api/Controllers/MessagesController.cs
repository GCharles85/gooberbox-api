using GooberBox.Api.Data;
using GooberBox.Api.Models;
using GooberBox.Api.Services;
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
    // sender_user). Replaces send_message.php; returns the created message + its conversationId.
    // If ConversationId <= 0 this is the first message of a new chat: the conversation is found-or-created
    // together with the message in one transaction, so no empty conversation row is ever left behind.
    [HttpPost]
    public async Task<IActionResult> Send([FromBody] SendInput input)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();

        var receiver = input?.ReceiverUser?.Trim() ?? "";
        var content = input?.Content ?? "";
        if (input is null || receiver.Length == 0 || content.Trim().Length == 0)
            return BadRequest(new { status = "failed", message = "Missing required data" });

        if (await db.IsBlockedEitherWayAsync(me, receiver))
            return StatusCode(403, new { status = "failed", message = "You can't message this user." });

        var conversationId = input.ConversationId;
        await using var tx = await db.Database.BeginTransactionAsync();

        if (conversationId <= 0)
        {
            if (!await db.Users.AnyAsync(u => u.Username == receiver))
                return NotFound(new { status = "failed", message = "User not found" });

            // Reuse an existing 1:1 conversation if one exists; otherwise create it now (with the message).
            conversationId = await db.Messages
                .Where(m => m.ConversationId != null &&
                    ((m.SenderUser == me && m.ReceiverUser == receiver) || (m.SenderUser == receiver && m.ReceiverUser == me)))
                .Select(m => m.ConversationId!.Value)
                .FirstOrDefaultAsync();
            if (conversationId == 0)
            {
                var convo = new Conversation();
                db.Conversations.Add(convo);
                await db.SaveChangesAsync();
                conversationId = convo.ConversationId;
            }
        }

        var msg = new Message { ConversationId = conversationId, SenderUser = me, ReceiverUser = receiver, Content = content };
        db.Messages.Add(msg);
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        var saved = await db.Database.SqlQuery<MessageRow>($@"
            SELECT message_id AS MessageId, content AS Content, sender_user AS Sender,
                   UNIX_TIMESTAMP(timestamp) AS UnixSeconds
            FROM messages WHERE message_id = {msg.MessageId}").FirstAsync();

        return StatusCode(201, new { saved.MessageId, saved.Content, saved.Sender, saved.UnixSeconds, conversationId });
    }
}
