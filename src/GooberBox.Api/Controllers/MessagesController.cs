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
public class MessagesController(GooberBoxDbContext db, AiChatService ai) : ControllerBase
{
    private const string AiUser = "AI Assistant";

    public record AiInput(string? Message);

    // POST /messages/ai { message } — chat with the AI Assistant. Ports messages_ai.php + ai_agent.php:
    // find-or-create the AI conversation, store the user message, reply via OpenAI using the last 20
    // messages as context, store the reply (as the AI so the UI shows it left-aligned), return it.
    [HttpPost("ai")]
    public async Task<IActionResult> Ai([FromBody] AiInput input, CancellationToken ct)
    {
        var me = User.FindFirst("sub")?.Value ?? "";
        if (string.IsNullOrEmpty(me)) return Unauthorized();
        var message = input?.Message?.Trim() ?? "";
        if (message.Length == 0) return BadRequest(new { status = "failed", message = "Missing message" });

        // Find-or-create the 1:1 conversation with the AI.
        var conversationId = await db.Messages
            .Where(m => m.ConversationId != null &&
                ((m.SenderUser == me && m.ReceiverUser == AiUser) || (m.SenderUser == AiUser && m.ReceiverUser == me)))
            .Select(m => m.ConversationId)
            .FirstOrDefaultAsync(ct);
        if (conversationId is null)
        {
            var convo = new Conversation();
            db.Conversations.Add(convo);
            await db.SaveChangesAsync(ct);
            conversationId = convo.ConversationId;
        }

        db.Messages.Add(new Message { ConversationId = conversationId, SenderUser = me, ReceiverUser = AiUser, Content = message });
        await db.SaveChangesAsync(ct);

        var recent = await db.Messages
            .Where(m => m.ConversationId == conversationId)
            .OrderByDescending(m => m.Timestamp)
            .Take(20)
            .Select(m => new { m.SenderUser, m.Content })
            .ToListAsync(ct);
        recent.Reverse();
        var history = string.Join("\n", recent.Select(m => $"{m.SenderUser}: {m.Content}"));

        var aiResponse = await ai.GenerateAsync(history, message, AiUser, ct);

        db.Messages.Add(new Message { ConversationId = conversationId, SenderUser = AiUser, ReceiverUser = me, Content = aiResponse });
        await db.SaveChangesAsync(ct);

        return Ok(new { status = "success", conversationId, aiResponse });
    }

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
